using Newtonsoft.Json.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace Omnipotent.Services.OmniDefence
{
    internal enum ReadSnapshotState { Ready, Pending, Busy }
    internal readonly record struct ReadSnapshotReply(ReadSnapshotState State, string? Json);

    /// <summary>
    /// Bounded, query-keyed read materialization. HTTP only looks up an immutable body or
    /// enqueues a key; fixed background workers own every SQLite read and serialization.
    /// Held in memory only. The default request list used to be saved after every refresh, thousands of
    /// times a day, for a copy that counted for 45 s after a start that takes minutes.
    /// </summary>
    internal sealed class OmniDefenceReadSnapshotCache
    {
        private const int MaxEntries = 128;
        private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);
        /// <summary>An entry nobody has asked for in this long is refreshed for nobody in particular.</summary>
        private static readonly TimeSpan InUseFor = TimeSpan.FromMinutes(2);
        private readonly string directory;
        private readonly Action<Exception>? reportError;
        private readonly Action<string>? log;
        private readonly object gate = new();
        private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
        private readonly Channel<Entry> requestQueue = NewQueue();
        private readonly Channel<Entry> ipQueue = NewQueue();
        private CancellationToken lifetimeToken;
        private bool started;

        private sealed class Entry
        {
            public required string Key { get; init; }
            public required bool IsIp { get; init; }
            public required Func<CancellationToken, Task<string>> Build { get; set; }
            public bool Pinned { get; set; }
            public bool Queued { get; set; }
            public string? Json { get; set; }
            public DateTimeOffset AsOfUtc { get; set; }
            public DateTimeOffset LastAccessUtc { get; set; }
            public DateTimeOffset LastFailureUtc { get; set; }
            public TimeSpan RetryAfter { get; set; } = RetryDelay;
            public long Version { get; set; }
        }

        // Entries whose last read found every read slot busy, and the refusals since the first of them.
        private readonly HashSet<Entry> waitingForASlot = new();
        private int slotRefusals;

        public OmniDefenceReadSnapshotCache(string directory, Action<Exception>? reportError = null, Action<string>? log = null)
        {
            this.directory = directory;
            this.reportError = reportError;
            this.log = log;
        }

        public static string KeyFor(string kind, string value)
        {
            // One record, and so one detail, per IPv6 /64, whichever of its addresses is asked for or changed.
            if (kind == "ip") value = IpThreatTracker.NetworkKey(value);
            byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            return kind + ":" + Convert.ToHexString(bytes);
        }

        internal void RemoveLegacyAuditSnapshots()
        {
            if (!Directory.Exists(directory)) return;
            // Files of builds that still saved these lists: copies of audit rows that nothing reads.
            string root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (string candidate in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
            {
                string path = Path.GetFullPath(candidate);
                string name = Path.GetFileName(path);
                if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                if (!(name.StartsWith("requests-", StringComparison.Ordinal) || name.StartsWith("ip-", StringComparison.Ordinal))) continue;
                if (!(name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))) continue;
                // One that cannot be deleted now is tried again at the next start; it must not fail this one.
                try { File.Delete(path); }
                catch (Exception ex) { reportError?.Invoke(ex); }
            }
        }

        public void Start(CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (started) return;
                lifetimeToken = cancellationToken;
                started = true;
            }
            _ = Task.Run(() => RunWorkerAsync(requestQueue.Reader, cancellationToken));
            _ = Task.Run(() => RunWorkerAsync(ipQueue.Reader, cancellationToken));
            _ = Task.Run(() => RunRefreshLoopAsync(cancellationToken));
        }

        public ReadSnapshotReply GetOrQueue(string key, bool isIp,
            Func<CancellationToken, Task<string>> build, bool pinned = false)
        {
            lock (gate)
            {
                if (!started || lifetimeToken.IsCancellationRequested) return new(ReadSnapshotState.Busy, null);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                if (!entries.TryGetValue(key, out Entry? entry))
                {
                    if (entries.Count >= MaxEntries && !EvictOne())
                        return new(ReadSnapshotState.Busy, null);
                    entry = new Entry { Key = key, IsIp = isIp, Build = build, Pinned = pinned, LastAccessUtc = now };
                    entries.Add(key, entry);
                }
                else
                {
                    entry.Build = build;
                    entry.Pinned |= pinned;
                    entry.LastAccessUtc = now;
                    entry.RetryAfter = RetryDelay; // someone is waiting for it again
                }

                if (entry.Json != null && IsFresh(entry.AsOfUtc, now))
                    return new(ReadSnapshotState.Ready, entry.Json);

                QueueIfNeeded(entry, now);
                return new(entry.Queued ? ReadSnapshotState.Pending : ReadSnapshotState.Busy, null);
            }
        }

        public void Invalidate(string key)
        {
            lock (gate)
            {
                if (!entries.TryGetValue(key, out Entry? entry)) return;
                entry.Json = null;
                entry.AsOfUtc = default;
                entry.LastFailureUtc = default;
                entry.Version++;
                QueueIfNeeded(entry, DateTimeOffset.UtcNow);
            }
        }

        private bool EvictOne()
        {
            Entry? oldest = entries.Values.Where(e => !e.Pinned && !e.Queued)
                .OrderBy(e => e.LastAccessUtc).FirstOrDefault();
            if (oldest == null) return false;
            entries.Remove(oldest.Key);
            return true;
        }

        private void QueueIfNeeded(Entry entry, DateTimeOffset now)
        {
            if (entry.Queued || now - entry.LastFailureUtc < entry.RetryAfter) return;
            entry.Queued = (entry.IsIp ? ipQueue.Writer : requestQueue.Writer).TryWrite(entry);
        }

        private static bool IsFresh(DateTimeOffset asOfUtc, DateTimeOffset now)
        {
            TimeSpan age = now - asOfUtc;
            return age >= TimeSpan.FromMinutes(-1) && age <= MaxAge;
        }

        /// <summary>How long an entry waits after finding every read slot busy: longer each time, but only while nobody asks for it.</summary>
        internal static TimeSpan RetryAfterBusy(TimeSpan lastDelay, TimeSpan sinceAccess)
        {
            if (sinceAccess <= InUseFor) return RetryDelay;
            return lastDelay * 2 < MaxRetryDelay ? lastDelay * 2 : MaxRetryDelay;
        }

        /// <summary>
        /// The age at which an entry is read again. The pinned list slows down while nobody looks, but only
        /// so far that it, a 5 s tick and a read of 12 s stay within <see cref="MaxAge"/>: the next visitor
        /// still finds it ready.
        /// </summary>
        internal static TimeSpan RefreshAfter(bool pinned, TimeSpan sinceAccess)
            => !pinned ? TimeSpan.FromSeconds(25) : sinceAccess <= InUseFor ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(15);

        /// <summary>Counts a refusal. One line when a run of them starts; its end is told by <see cref="GotASlot"/>.</summary>
        private void WasRefusedASlot(Entry entry)
        {
            bool first;
            lock (gate)
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                // The first refusal waits the plain delay, later ones longer.
                entry.RetryAfter = waitingForASlot.Contains(entry) ? RetryAfterBusy(entry.RetryAfter, now - entry.LastAccessUtc) : RetryDelay;
                entry.LastFailureUtc = now;
                waitingForASlot.Add(entry);
                first = ++slotRefusals == 1;
            }
            if (first) log?.Invoke("OmniDefence read slots are all busy: background refreshes of its lists wait and try again.");
        }

        /// <summary>The entry no longer waits for a read slot: it had one, or nobody wants it any more. Caller does not hold the lock.</summary>
        private void GotASlot(Entry entry)
        {
            int refusals;
            lock (gate)
            {
                if (!waitingForASlot.Remove(entry) || waitingForASlot.Count > 0) return;
                refusals = slotRefusals;
                slotRefusals = 0;
            }
            log?.Invoke($"OmniDefence read slots are free again: {refusals} background refresh{(refusals == 1 ? "" : "es")} had to wait.");
        }

        private static Channel<Entry> NewQueue() => Channel.CreateBounded<Entry>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        private async Task RunWorkerAsync(ChannelReader<Entry> queue, CancellationToken cancellationToken)
        {
            try
            {
                await foreach (Entry entry in queue.ReadAllAsync(cancellationToken))
                {
                    long version;
                    lock (gate) version = entry.Version;
                    try
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        deadline.CancelAfter(TimeSpan.FromSeconds(12));
                        DateTimeOffset observedFromUtc = DateTimeOffset.UtcNow;
                        string json = await entry.Build(deadline.Token);
                        ValidateBody(entry.IsIp, json);
                        deadline.Token.ThrowIfCancellationRequested();
                        GotASlot(entry);
                        Publish(entry, json, observedFromUtc, version);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
                    catch (OmniDefenceReadPoolBusyException) { WasRefusedASlot(entry); }
                    catch (Exception ex)
                    {
                        lock (gate)
                        {
                            entry.LastFailureUtc = DateTimeOffset.UtcNow;
                            entry.RetryAfter = RetryDelay;
                        }
                        GotASlot(entry);
                        reportError?.Invoke(ex);
                    }
                    finally
                    {
                        lock (gate)
                        {
                            entry.Queued = false;
                            if (entry.Version != version) QueueIfNeeded(entry, DateTimeOffset.UtcNow);
                        }
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        private bool Publish(Entry entry, string json, DateTimeOffset asOfUtc, long version)
        {
            lock (gate)
            {
                if (entry.Version != version) return false;
                // A completed background result remains immutable to request readers.
                entry.Json = json;
                entry.AsOfUtc = asOfUtc;
                entry.LastFailureUtc = default;
                entry.RetryAfter = RetryDelay;
                return true;
            }
        }

        private async Task RunRefreshLoopAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken); }
                catch (OperationCanceledException) { break; }
                List<Entry> givenUp;
                lock (gate)
                {
                    DateTimeOffset now = DateTimeOffset.UtcNow;
                    foreach (Entry entry in entries.Values)
                    {
                        TimeSpan sinceAccess = now - entry.LastAccessUtc;
                        if (!entry.Pinned && sinceAccess > InUseFor) continue;
                        TimeSpan age = now - entry.AsOfUtc;
                        if (entry.Json == null || age >= RefreshAfter(entry.Pinned, sinceAccess))
                            QueueIfNeeded(entry, now);
                    }
                    givenUp = waitingForASlot.Where(e => !e.Pinned && !e.Queued && now - e.LastAccessUtc > InUseFor).ToList();
                }
                foreach (Entry entry in givenUp) GotASlot(entry);
            }
        }

        private static void ValidateBody(bool isIp, string json)
        {
            JTokenType expected = isIp ? JTokenType.Object : JTokenType.Array;
            if (JToken.Parse(json).Type != expected)
                throw new InvalidDataException($"OmniDefence snapshot must be a JSON {expected}.");
        }
    }
}
