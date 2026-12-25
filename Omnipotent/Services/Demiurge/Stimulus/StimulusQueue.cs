using System.Collections.Concurrent;
using System.Threading.Channels;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;

namespace Omnipotent.Services.Demiurge.Stimulus
{
    /// <summary>
    /// The durable, multi-consumer stimulus bus (design doc §5.4; the plan's gap #2). Composed
    /// from the two building blocks the repo already proves — StratumTimelineStore's JSONL
    /// durability shape and BacktestJobQueue's Channel&lt;T&gt; dispatch — rather than reinvented.
    ///
    /// Shape:
    ///   * Durability: every enqueued envelope is appended to a per-(Steward,hook) JSONL file
    ///     BEFORE it is dispatched, and marked delivered on ack — so at-least-once survives
    ///     restarts (undelivered lines replay on boot).
    ///   * Fan-out: one in-memory Channel&lt;StimulusEnvelope&gt; PER DESTINATION AGENT, each with
    ///     its own reader, so 50 agents are 50 independent channels — no head-of-line blocking
    ///     between unrelated agents.
    ///   * Supersession: for SupersedingByKey envelopes, a newer one with the same key overwrites
    ///     the pending record (skipping a fresh append) and carries a short TTL, so a
    ///     high-frequency sensor never persists garbage or replays stale frames. A timer's firings
    ///     replace each other the same way, by hook and without a TTL.
    ///
    /// In-process/single-host for V1 (matches the doc's "pool later"); a real broker is a
    /// documented V2 concern only if Demiurge spans multiple Omnipotent instances.
    /// </summary>
    public class StimulusQueue
    {
        private readonly string dir;
        private readonly Action<string> log;

        // One channel + reader per destination key "stewardID/agentID".
        private readonly ConcurrentDictionary<string, Channel<StimulusEnvelope>> channels = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Task> readers = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> deliveryFailureCounts = new(StringComparer.Ordinal);

        // Pending (undelivered) supersession slots: "stewardID|sourceKey" → envelope ID currently pending.
        private readonly ConcurrentDictionary<string, string> supersedePending = new(StringComparer.Ordinal);
        // Queue files are global to the process, so every StimulusQueue instance must share the
        // same gates. This matters during service replacement/recovery and in integration tests
        // where an old queue can still be draining while its successor replays the journal.
        // One gate per journal file: a single process-wide gate made every Steward's enqueues (and
        // the webhook requests behind them) wait on another hook's whole-file rewrite.
        private static readonly ConcurrentDictionary<string, object> FileGates = new(StringComparer.OrdinalIgnoreCase);
        private static object GateFor(string path) => FileGates.GetOrAdd(Path.GetFullPath(path), _ => new object());

        // Claims (envelope → the wake that took it) are held in memory, shared like the gates. A
        // restart interrupts every wake and replay redispatches its envelopes anyway, so a claim on
        // disk bought nothing but a full journal rewrite per claim, and it made every wake's end
        // parse every queue file to find its claims. Now a wake's end touches only its own journals.
        private static readonly object ClaimGate = new();
        private static readonly Dictionary<string, string> ClaimedBy = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, List<(StimulusEnvelope env, string dest)>> WakeClaims = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, (bool succeeded, DateTime at)> earlyWakeOutcomes = new(StringComparer.Ordinal);

        // What each journal still holds, read once and then kept up to date under its gate, so a
        // delivery appends a small "delivered" marker instead of re-reading and rewriting the whole
        // file: draining a backlog of N used to cost N full-file rewrites. Markers are folded away
        // once enough pile up, and the file is deleted when nothing undelivered is left.
        private sealed class JournalState
        {
            public readonly HashSet<string> Live = new(StringComparer.Ordinal);
            public bool HasUnreadable;
            public int Markers;
        }
        private static readonly ConcurrentDictionary<string, JournalState> Journals = new(StringComparer.OrdinalIgnoreCase);
        private const int CompactAfterMarkers = 64;

        // Envelope → the reader pass delivering it now. Shared like the claims: around a service restart
        // two queues can hold the same envelope, one from its channel and one from replay.
        private static readonly ConcurrentDictionary<string, object> InDelivery = new(StringComparer.Ordinal);

        private volatile bool stopped;
        private volatile StimulusQueue? successor;

        /// <summary>Delivers a confirmed stimulus to its destination agent (its wake trigger). Set by the service.</summary>
        public const string DiscardReceipt = "__discard__";

        /// <summary>Legacy delivery callback retained for non-runner consumers/tests. Completion
        /// acknowledges the envelope immediately.</summary>
        public Func<StimulusEnvelope, Task>? OnDeliver { get; set; }

        /// <summary>Returns the durable wake ID that claimed the envelope, null when the
        /// destination is temporarily unavailable, or <see cref="DiscardReceipt"/> when the
        /// envelope can be permanently discarded.</summary>
        public Func<StimulusEnvelope, Task<string?>>? OnClaim { get; set; }

        public StimulusQueue(Action<string> log)
        {
            this.log = log ?? (_ => { });
            dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeStimulusDirectory);
            Directory.CreateDirectory(dir);
        }

        /// <summary>Ends delivery from this queue at a service stop or restart. The journal is untouched:
        /// whatever was not delivered comes back through replay, or through the queue taking over.</summary>
        public void Stop()
        {
            stopped = true;
            foreach (var channel in channels.Values) channel.Writer.TryComplete();
        }

        /// <summary>Sends everything that still reaches this queue (a triage finishing late, a retry, a
        /// released claim) to the queue replacing it. Call before the replacement replays the journal.</summary>
        public void HandOverTo(StimulusQueue next)
        {
            if (ReferenceEquals(next, this)) return;
            successor = next;
            Stop();
        }

        // Both IDs become part of a file name; a hook ID with "..\" or a rooted path would put the
        // journal (and its later deletion by compaction) outside the stimulus directory.
        private string QueuePath(string stewardID, string hookID) =>
            StimulusHookStore.IsSafeID(stewardID) && StimulusHookStore.IsSafeID(hookID)
                ? Path.Combine(dir, $"{stewardID}__{hookID}.queue.jsonl")
                : throw new ArgumentException("Stimulus envelope steward and hook IDs must be plain identifiers.");
        private static string DestKey(string stewardID, string agentID) => $"{stewardID}/{agentID}";
        /// <summary>The slot in which a newer envelope replaces this one, or null when none does.</summary>
        private static string? SupersedeKey(StimulusEnvelope env) =>
            env.IsTimer ? $"{env.StewardID}|timer:{env.HookID}"
            : env.Durability == StimulusDurability.SupersedingByKey && !string.IsNullOrEmpty(env.SupersessionKey)
                ? $"{env.StewardID}|{env.SupersessionKey}" : null;

        private sealed class QueueLine
        {
            public StimulusEnvelope Envelope { get; set; } = new();
            public string DestinationAgentID { get; set; } = "commander";
            public bool Delivered { get; set; }
            public string? ClaimedWakeID { get; set; }
        }

        /// <summary>
        /// Enqueues a confirmed envelope for its destination agent. Durably appended (or
        /// superseded) before it hits the in-memory channel.
        /// </summary>
        public async Task EnqueueAsync(StimulusEnvelope env, string destinationAgentID)
        {
            if (stopped && successor is { } next) { await next.EnqueueAsync(env, destinationAgentID); return; }
            env.DestinationAgentID = destinationAgentID;
            string path = QueuePath(env.StewardID, env.HookID);

            if (SupersedeKey(env) is { } sk)
            {
                lock (GateFor(path))
                {
                    if (supersedePending.TryGetValue(sk, out var pendingId))
                    {
                        // Overwrite the still-pending older record in place; don't grow the file.
                        RewriteSupersededLocked(path, pendingId, env, destinationAgentID);
                        supersedePending[sk] = env.EnvelopeID;
                        // fall through to re-dispatch the newer envelope
                    }
                    else
                    {
                        AppendLocked(path, env, destinationAgentID);
                        supersedePending[sk] = env.EnvelopeID;
                    }
                }
            }
            else
            {
                lock (GateFor(path)) AppendLocked(path, env, destinationAgentID);
            }

            await DispatchAsync(env, destinationAgentID);
        }

        private void AppendLocked(string path, StimulusEnvelope env, string dest)
        {
            var state = StateLocked(path);
            var line = new QueueLine { Envelope = env, DestinationAgentID = dest, Delivered = false };
            AppendLinesLocked(path, new[] { JsonConvert.SerializeObject(line) });
            state.Live.Add(env.EnvelopeID);
        }

        private static void AppendLinesLocked(string path, IEnumerable<string> lines)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read,
                bufferSize: 4096, FileOptions.WriteThrough);
            using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                bufferSize: 1024, leaveOpen: true);
            foreach (string line in lines) writer.WriteLine(line);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        /// <summary>The journal's undelivered envelope IDs. Call under the journal's gate.</summary>
        private static JournalState StateLocked(string path)
        {
            string key = Path.GetFullPath(path);
            if (!File.Exists(path))
            {
                var empty = new JournalState();
                Journals[key] = empty;
                return empty;
            }
            if (Journals.TryGetValue(key, out var known)) return known;

            var state = new JournalState();
            var delivered = new HashSet<string>(StringComparer.Ordinal);
            var undelivered = new List<string>();
            foreach (var raw in File.ReadAllLines(path))
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                QueueLine? ql = null;
                try { ql = JsonConvert.DeserializeObject<QueueLine>(raw); } catch { }
                if (ql == null) { state.HasUnreadable = true; continue; }
                if (ql.Delivered) { delivered.Add(ql.Envelope.EnvelopeID); state.Markers++; }
                else undelivered.Add(ql.Envelope.EnvelopeID);
            }
            foreach (var id in undelivered)
                if (!delivered.Contains(id)) state.Live.Add(id);
            Journals[key] = state;
            return state;
        }

        internal static void RewriteDurablyLocked(string path, IReadOnlyCollection<string> lines)
        {
            // The whole text first, then one write: the file is written through to the disk, so each
            // buffer-full used to be a disk request of its own.
            using var text = new MemoryStream();
            using (var writer = new StreamWriter(text,
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                bufferSize: 4096, leaveOpen: true))
            {
                foreach (string line in lines) writer.WriteLine(line);
            }
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 1, FileOptions.WriteThrough))
                {
                    stream.Write(text.GetBuffer(), 0, (int)text.Length);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        private void RewriteSupersededLocked(string path, string oldEnvelopeId, StimulusEnvelope newEnv, string dest)
        {
            if (!File.Exists(path)) { AppendLocked(path, newEnv, dest); return; }
            var lines = File.ReadAllLines(path).ToList();
            bool replaced = false;
            for (int i = 0; i < lines.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i])) continue;
                QueueLine? ql = null;
                try { ql = JsonConvert.DeserializeObject<QueueLine>(lines[i]); } catch { }
                if (ql != null && !ql.Delivered && string.IsNullOrEmpty(ql.ClaimedWakeID) && ql.Envelope.EnvelopeID == oldEnvelopeId
                    && !IsClaimed(oldEnvelopeId) && StateLocked(path).Live.Contains(oldEnvelopeId))
                {
                    lines[i] = JsonConvert.SerializeObject(new QueueLine { Envelope = newEnv, DestinationAgentID = dest, Delivered = false });
                    replaced = true;
                    break;
                }
            }
            if (!replaced) { AppendLocked(path, newEnv, dest); return; }
            RewriteDurablyLocked(path, lines);
            var state = StateLocked(path);
            state.Live.Remove(oldEnvelopeId);
            state.Live.Add(newEnv.EnvelopeID);
        }

        private async Task DispatchAsync(StimulusEnvelope env, string dest)
        {
            if (!stopped)
            {
                try
                {
                    await ChannelFor(env.StewardID, dest).Writer.WriteAsync(env);
                    return;
                }
                catch (ChannelClosedException) { } // stopped meanwhile
            }
            // With no successor yet the journal still holds the envelope, and replay delivers it.
            if (successor is { } next) await next.DispatchAsync(env, dest);
        }

        private Channel<StimulusEnvelope> ChannelFor(string stewardID, string agentID)
        {
            string key = DestKey(stewardID, agentID);
            return channels.GetOrAdd(key, _ =>
            {
                var ch = Channel.CreateBounded<StimulusEnvelope>(new BoundedChannelOptions(256)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.Wait,
                });
                readers[key] = Task.Run(() => ReaderLoopAsync(stewardID, agentID, ch));
                return ch;
            });
        }

        private async Task ReaderLoopAsync(string stewardID, string agentID, Channel<StimulusEnvelope> ch)
        {
            // Else everything delivered here is counted as the work of whoever sent the first one.
            WorkMeter.Enter(WorkMeter.TagFor(nameof(Demiurge)));
            await foreach (var env in ch.Reader.ReadAllAsync())
            {
                if (stopped)
                {
                    try { await DispatchAsync(env, agentID); }
                    catch (Exception ex) { log($"Could not hand over a stimulus for {stewardID}/{agentID}: {ex.Message}; it stays on disk for the next replay."); }
                    continue;
                }
                var delivery = new KeyValuePair<string, object>(env.EnvelopeID, new object());
                try
                {
                    // Drop a superseding stimulus that outlived its TTL rather than deliver a stale frame.
                    if (env.ExpiresAt.HasValue && env.ExpiresAt.Value < DateTime.UtcNow)
                    {
                        MarkDelivered(env);
                        ClearSupersedePending(env);
                        continue;
                    }
                    // A newer envelope with the same key replaced this one's journal line, but this
                    // object was already in the channel (or its retry). Delivering it would wake the
                    // agent on a stale frame and then again on the newer one.
                    if (IsSuperseded(env))
                    {
                        deliveryFailureCounts.TryRemove(env.EnvelopeID, out _);
                        MarkDelivered(env);
                        continue;
                    }
                    // Another copy of this envelope is being delivered, belongs to a running wake, or is
                    // already done. Whoever holds it redelivers it on failure. In this order: a delivery
                    // registers its claim before it leaves the map, and a claim ends after the journal is updated.
                    if (!InDelivery.TryAdd(delivery.Key, delivery.Value)) continue;
                    if (IsClaimed(env.EnvelopeID) || !IsUndelivered(env))
                    {
                        deliveryFailureCounts.TryRemove(env.EnvelopeID, out _);
                        continue;
                    }
                    string? receipt;
                    if (OnClaim != null) receipt = await OnClaim(env);
                    else if (OnDeliver != null) { await OnDeliver(env); receipt = DiscardReceipt; }
                    else receipt = null;
                    if (receipt == DiscardReceipt)
                    {
                        deliveryFailureCounts.TryRemove(env.EnvelopeID, out _);
                        MarkDelivered(env);
                        ClearSupersedePending(env);
                    }
                    else if (!string.IsNullOrWhiteSpace(receipt))
                    {
                        deliveryFailureCounts.TryRemove(env.EnvelopeID, out _);
                        MarkClaimed(env, agentID, receipt, delivery);
                    }
                    else
                    {
                        deliveryFailureCounts.TryRemove(env.EnvelopeID, out _);
                        // Keep the sole reader free to consume newer stimuli. Awaiting a requeue
                        // here deadlocks when the bounded channel fills: only this reader can make
                        // room for its own write. The durable envelope remains unacknowledged.
                        _ = RetryAfterFailureAsync(env, agentID, TimeSpan.FromSeconds(2));
                    }
                }
                catch (Exception ex)
                {
                    // At-least-once: retain the journal entry and retry with bounded exponential
                    // backoff. A transient callback failure must not require a process restart,
                    // and one bad envelope must not block unrelated work for this destination.
                    int failure = deliveryFailureCounts.AddOrUpdate(env.EnvelopeID, 1, (_, count) => Math.Min(16, count + 1));
                    int delaySeconds = Math.Min(300, 1 << Math.Min(8, failure));
                    log($"Stimulus delivery failed for {stewardID}/{agentID} ({ex.Message}); retrying in {delaySeconds}s.");
                    _ = RetryAfterFailureAsync(env, agentID, TimeSpan.FromSeconds(delaySeconds));
                }
                finally { InDelivery.TryRemove(delivery); }
            }
        }

        private async Task RetryAfterFailureAsync(StimulusEnvelope env, string destinationAgentID, TimeSpan delay)
        {
            try
            {
                await Task.Delay(delay);
                await DispatchAsync(env, destinationAgentID);
            }
            catch (Exception ex)
            {
                // The durable record remains replayable even if shutdown races this retry.
                log($"Could not schedule stimulus retry for {env.StewardID}/{destinationAgentID}: {ex.Message}");
            }
        }

        private void ClearSupersedePending(StimulusEnvelope env)
        {
            if (SupersedeKey(env) is { } sk)
                supersedePending.TryRemove(new KeyValuePair<string, string>(sk, env.EnvelopeID));
        }

        private bool IsSuperseded(StimulusEnvelope env) =>
            SupersedeKey(env) is { } sk
            && supersedePending.TryGetValue(sk, out var pendingId)
            && !string.Equals(pendingId, env.EnvelopeID, StringComparison.Ordinal);

        private static bool IsClaimed(string envelopeID)
        {
            lock (ClaimGate) return ClaimedBy.ContainsKey(envelopeID);
        }

        private bool IsUndelivered(StimulusEnvelope env)
        {
            string path = QueuePath(env.StewardID, env.HookID);
            lock (GateFor(path)) return StateLocked(path).Live.Contains(env.EnvelopeID);
        }

        private void MarkDelivered(StimulusEnvelope env) =>
            RemoveDelivered(QueuePath(env.StewardID, env.HookID), new HashSet<string>(StringComparer.Ordinal) { env.EnvelopeID });

        private void RemoveDelivered(string path, IReadOnlySet<string> envelopeIDs)
        {
            lock (GateFor(path))
            {
                if (!File.Exists(path)) { Journals.TryRemove(Path.GetFullPath(path), out _); return; }
                var state = StateLocked(path);
                var done = envelopeIDs.Where(state.Live.Contains).ToList();
                if (done.Count == 0) return;
                foreach (var id in done) state.Live.Remove(id);

                // Replay only needs the undelivered set (the event log is the audit trail), so a
                // journal with nothing undelivered left is removed outright. An unreadable line is
                // kept for operator recovery: never turn a parse problem into silent loss.
                if (state.Live.Count == 0 && !state.HasUnreadable)
                {
                    try { File.Delete(path); } catch { }
                    Journals.TryRemove(Path.GetFullPath(path), out _);
                    return;
                }
                if (state.Markers + done.Count < CompactAfterMarkers)
                {
                    AppendLinesLocked(path, done.Select(id =>
                        JsonConvert.SerializeObject(new { Envelope = new { EnvelopeID = id }, Delivered = true })));
                    state.Markers += done.Count;
                    return;
                }

                var kept = new List<string>();
                bool preservedCorruptRecord = false;
                foreach (var raw in File.ReadAllLines(path))
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    QueueLine? ql = null;
                    try { ql = JsonConvert.DeserializeObject<QueueLine>(raw); } catch { }
                    if (ql == null)
                    {
                        kept.Add(raw);
                        preservedCorruptRecord = true;
                        continue;
                    }
                    if (!ql.Delivered && state.Live.Contains(ql.Envelope.EnvelopeID)) kept.Add(raw);
                }
                if (kept.Count == 0)
                {
                    try { File.Delete(path); } catch { }
                    Journals.TryRemove(Path.GetFullPath(path), out _);
                    return;
                }
                RewriteDurablyLocked(path, kept);
                state.Markers = 0;
                if (preservedCorruptRecord)
                    log($"Preserved an unreadable durable stimulus record in {Path.GetFileName(path)} for operator recovery.");
            }
        }

        private void MarkClaimed(StimulusEnvelope env, string destinationAgentID, string wakeID, KeyValuePair<string, object> delivery)
        {
            lock (ClaimGate)
            {
                ClaimedBy[env.EnvelopeID] = wakeID;
                if (!WakeClaims.TryGetValue(wakeID, out var claimed)) WakeClaims[wakeID] = claimed = new();
                claimed.Add((env, destinationAgentID));
            }
            InDelivery.TryRemove(delivery); // before a failed outcome below redispatches it
            // A very fast wake can finish between OnClaim returning and this claim being recorded.
            // Reconcile any outcome that arrived in that narrow window. AcknowledgeWake records the
            // outcome before it takes the claims, so a claim added after that is caught here.
            if (earlyWakeOutcomes.TryGetValue(wakeID, out var outcome))
                AcknowledgeWake(wakeID, outcome.succeeded);
        }

        /// <summary>Completes every stimulus claimed by a wake. Successful wakes remove their
        /// queue records; failed/cancelled wakes release the claim and redispatch them.</summary>
        public void AcknowledgeWake(string wakeID, bool succeeded)
        {
            if (string.IsNullOrWhiteSpace(wakeID)) return;
            earlyWakeOutcomes[wakeID] = (succeeded, DateTime.UtcNow);
            List<(StimulusEnvelope env, string dest)>? claimed;
            lock (ClaimGate) WakeClaims.Remove(wakeID, out claimed);

            if (claimed != null)
            {
                try
                {
                    if (succeeded)
                    {
                        foreach (var journal in claimed.GroupBy(c => QueuePath(c.env.StewardID, c.env.HookID), StringComparer.OrdinalIgnoreCase))
                            RemoveDelivered(journal.Key, journal.Select(c => c.env.EnvelopeID).ToHashSet(StringComparer.Ordinal));
                        foreach (var item in claimed) ClearSupersedePending(item.env);
                    }
                }
                finally
                {
                    // After the journal: a replayed copy must see the claim or the finished journal entry.
                    lock (ClaimGate)
                        foreach (var item in claimed)
                            if (ClaimedBy.TryGetValue(item.env.EnvelopeID, out var by) && by == wakeID)
                                ClaimedBy.Remove(item.env.EnvelopeID);
                }
                if (!succeeded)
                    foreach (var item in claimed) _ = DispatchAsync(item.env, item.dest);
            }
            // Keep the outcome briefly even after a match. More than one directed message can be
            // accepted by the same live wake, and a second MarkClaimed can land just after that
            // wake acknowledged its first envelope. The grace record lets every late claim
            // reconcile instead of remaining stuck against an already-finished wake until restart.
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(10));
                if (earlyWakeOutcomes.TryGetValue(wakeID, out var pending) &&
                    DateTime.UtcNow - pending.at >= TimeSpan.FromSeconds(10))
                    earlyWakeOutcomes.TryRemove(wakeID, out _);
            });
        }

        /// <summary>
        /// Boot replay: re-dispatch every undelivered envelope from disk into its destination
        /// channel before normal operation resumes — the "replayed across restarts" guarantee.
        /// </summary>
        public void ReplayUndelivered()
        {
            if (!Directory.Exists(dir)) return;
            int replayed = 0;
            int unreadable = 0;
            int olderTimers = 0;
            var pendingDispatch = new List<(StimulusEnvelope env, string destinationAgentID)>();
            foreach (var file in Directory.GetFiles(dir, "*.queue.jsonl"))
            {
                // One missing, locked or damaged journal must not strand every other Steward's stimuli.
                try
                {
                    lock (GateFor(file))
                    {
                        // Listed without its gate, so a wake that ended meanwhile may have deleted it.
                        if (!File.Exists(file)) continue;
                        bool changed = false;
                        var kept = new List<string>();
                        var lines = File.ReadAllLines(file);
                        var parsed = new QueueLine?[lines.Length];
                        var deliveredIDs = new HashSet<string>(StringComparer.Ordinal);
                        for (int i = 0; i < lines.Length; i++)
                        {
                            if (string.IsNullOrWhiteSpace(lines[i])) continue;
                            try { parsed[i] = JsonConvert.DeserializeObject<QueueLine>(lines[i]); } catch { }
                            if (parsed[i]?.Delivered == true) deliveredIDs.Add(parsed[i]!.Envelope.EnvelopeID);
                        }
                        // Timers waited here without replacing each other until December 2026, thousands of them.
                        var newestTimers = parsed
                            .Where(l => l is { Delivered: false } && l.Envelope.IsTimer && !deliveredIDs.Contains(l.Envelope.EnvelopeID))
                            .GroupBy(l => l!.Envelope.HookID, StringComparer.Ordinal)
                            .Select(g => g.Reverse().MaxBy(l => l!.Envelope.CreatedAt)).ToHashSet();
                        Journals.TryRemove(Path.GetFullPath(file), out _);
                        for (int i = 0; i < lines.Length; i++)
                        {
                            string raw = lines[i];
                            if (string.IsNullOrWhiteSpace(raw)) { changed = true; continue; }
                            QueueLine? ql = parsed[i];
                            if (ql == null)
                            {
                                kept.Add(raw);
                                unreadable++;
                                continue;
                            }
                            if (ql.Delivered || deliveredIDs.Contains(ql.Envelope.EnvelopeID)
                                || (ql.Envelope.ExpiresAt.HasValue && ql.Envelope.ExpiresAt.Value < DateTime.UtcNow))
                            {
                                changed = true;
                                continue;
                            }
                            if (ql.Envelope.IsTimer && !newestTimers.Contains(ql))
                            {
                                changed = true;
                                olderTimers++;
                                continue;
                            }

                            // A process restart means an old claimed wake was interrupted. Persist
                            // the cleared claim before dispatch so another crash cannot resurrect it.
                            if (!string.IsNullOrEmpty(ql.ClaimedWakeID))
                            {
                                ql.ClaimedWakeID = null;
                                changed = true;
                                kept.Add(JsonConvert.SerializeObject(ql));
                            }
                            else kept.Add(raw);

                            if (SupersedeKey(ql.Envelope) is { } sk) supersedePending[sk] = ql.Envelope.EnvelopeID;
                            pendingDispatch.Add((ql.Envelope, ql.DestinationAgentID));
                            replayed++;
                        }

                        if (!changed) continue;
                        if (kept.Count == 0) { try { File.Delete(file); } catch { } }
                        else RewriteDurablyLocked(file, kept);
                    }
                }
                catch (Exception ex)
                {
                    log($"Stimulus bus could not replay {Path.GetFileName(file)} ({ex.Message}); its records stay on disk for the next replay.");
                }
            }

            foreach (var item in pendingDispatch)
                _ = DispatchReplayAsync(item.env, item.destinationAgentID);
            if (replayed > 0) log($"Stimulus bus replayed {replayed} undelivered envelope(s) on boot.");
            if (olderTimers > 0) log($"Stimulus bus dropped {olderTimers} older timer firing(s): only the newest of each timer is kept.");
            if (unreadable > 0) log($"Stimulus bus preserved {unreadable} unreadable durable record(s) for operator recovery.");
        }

        private async Task DispatchReplayAsync(StimulusEnvelope env, string destinationAgentID)
        {
            try { await DispatchAsync(env, destinationAgentID); }
            catch (Exception ex)
            {
                log($"Could not dispatch replayed stimulus for {env.StewardID}/{destinationAgentID}: {ex.Message}");
            }
        }
    }
}
