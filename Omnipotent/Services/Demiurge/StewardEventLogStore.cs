using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAPI.Caching;
using System.Collections.Concurrent;
using System.Globalization;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Append-only on-disk store for the per-Steward event log — the single source of truth
    /// for a Steward (design doc §7). Cloned from Stratum's StratumTimelineStore JSONL pattern,
    /// with one structural difference: this log is multi-writer (Commander, N sub-agents and
    /// the stimulus bus append concurrently), so the per-Steward lock strictly guards only the
    /// sequence-assign + file-append critical section.
    ///
    /// Layout (under Demiurge/EventLog/):
    ///   &lt;stewardID&gt;.log.jsonl   (append-only event log)
    /// The mutable per-Steward meta (standing digest, active wake) lives in
    /// <see cref="StewardDigestStore"/>, not here.
    /// </summary>
    public class StewardEventLogStore
    {
        private readonly string root;
        private readonly Action<string> log;
        private readonly ConcurrentDictionary<string, WatchedLock> locks = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, long> seqCache = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, List<(long sequence, long offset)>> sparseOffsets = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Dictionary<string, StewardEvent>> lastByType = new(StringComparer.Ordinal);
        /// <summary>Stewards whose sparse offset/last-of-type index has been built from a full read of
        /// the log. Tracked separately from <see cref="seqCache"/>, which the cheap tail read fills.</summary>
        private readonly ConcurrentDictionary<string, byte> fullyIndexed = new(StringComparer.Ordinal);
        /// <summary>Serialises index builds per Steward. Builds read the log outside
        /// <see cref="LockFor"/>, so an old-cursor read never holds up the Steward's appends.</summary>
        private readonly ConcurrentDictionary<string, object> buildLocks = new(StringComparer.Ordinal);
        /// <summary>Every external-action event per Steward, built once from a prefiltered scan and
        /// extended by Append. The ledger is read on every wake; the log it lives in is unbounded.</summary>
        private readonly ConcurrentDictionary<string, List<StewardEvent>> externalActions = new(StringComparer.Ordinal);
        private static readonly byte[][] ExternalActionNeedles = DemiurgeLegacyNames
            .StoredEventTypes(StewardEventTypes.ExternalAction)
            .Select(name => System.Text.Encoding.UTF8.GetBytes("\"" + name + "\""))
            .ToArray();
        private const int SparseStride = 128;
        /// <summary>Bytes read from the log's end when only the last sequence is wanted. One event's
        /// payload is capped at 32KB, so this always spans at least one complete record.</summary>
        private const int TailProbeBytes = 256 * 1024;
        private const int ReverseReadChunkBytes = 64 * 1024;

        /// <summary>Test-only counter: how many times a full log read has been performed.</summary>
        internal int FullIndexBuilds => fullIndexBuilds;
        private int fullIndexBuilds;

        /// <summary>Raised after an event is durably appended. Used by the retrieval index
        /// and (later) the website's live feed. Fired in sequence order.</summary>
        public event Action<StewardEvent>? EventAppended;

        private const int MaxPayloadBytes = 32 * 1024;

        public StewardEventLogStore(Action<string> log)
        {
            this.log = log ?? (_ => { });
            root = OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeEventLogDirectory);
            Directory.CreateDirectory(root);
        }

        private WatchedLock LockFor(string stewardID) => locks.GetOrAdd(stewardID, _ => new WatchedLock("event log lock"));
        private object BuildLockFor(string stewardID) => buildLocks.GetOrAdd(stewardID, _ => new object());
        private string LogPath(string stewardID) => Path.Combine(root, stewardID + ".log.jsonl");

        // Response-cache dependency keys: per-Steward log + the coarse set of logs.
        private static string CacheKey(string stewardID) => "demiurge:eventlog:" + stewardID;
        private const string CacheKeyAll = "demiurge:eventlog";

        /// <summary>Appends an event, assigning the next sequence number. Returns the stored event.</summary>
        public StewardEvent Append(StewardEvent evt)
        {
            AppendMany([evt]);
            return evt;
        }

        /// <summary>
        /// Appends events of one Steward that belong together, with consecutive sequence numbers, in one write
        /// that waits for the disk once instead of once per event. A power cut in the middle can leave the
        /// first ones without the last, as one between two appends can.
        /// </summary>
        public void AppendMany(IReadOnlyList<StewardEvent> events)
        {
            if (events.Count == 0) return;
            string stewardID = events[0]?.StewardID ?? "";
            if (events.Any(e => e == null || string.IsNullOrWhiteSpace(e.StewardID)))
                throw new ArgumentException("event requires StewardID");
            if (events.Any(e => e.StewardID != stewardID))
                throw new ArgumentException("events appended together must belong to one Steward");
            using var step = StewardToolCallWatch.During("event append");
            var own = new Appending(events);
            var line = appending.GetOrAdd(stewardID, _ => new());
            line.Enqueue(own);
            using (LockFor(stewardID).Enter(nameof(Append)))
                while (!own.Done) AppendWaitingLocked(stewardID, line);
            own.Failure?.Throw();
        }

        /// <summary>Events one caller wants appended. Whoever gets the lock writes for everybody who waits.</summary>
        private sealed class Appending(IReadOnlyList<StewardEvent> events)
        {
            public readonly IReadOnlyList<StewardEvent> Events = events;
            public bool Done;
            public System.Runtime.ExceptionServices.ExceptionDispatchInfo? Failure;
        }

        private readonly ConcurrentDictionary<string, ConcurrentQueue<Appending>> appending = new(StringComparer.Ordinal);
        private const int MostEventsInOneWrite = 500;

        /// <summary>Callers whose events wait to be written.</summary>
        internal int WaitingToAppend(string stewardID) => appending.TryGetValue(stewardID, out var line) ? line.Count : 0;

        /// <summary>
        /// Appends what waits, in the order it came, with one wait for the disk. A write is confirmed only once the disk has
        /// it, which takes most of a second on the server's; one after the other, the agents of a busy Steward
        /// waited minutes for each other's.
        /// </summary>
        private void AppendWaitingLocked(string stewardID, ConcurrentQueue<Appending> line)
        {
            var taken = new List<Appending>();
            for (int waitingEvents = 0; waitingEvents < MostEventsInOneWrite && line.TryDequeue(out var waiting); waitingEvents += waiting.Events.Count)
                taken.Add(waiting);
            var events = new List<StewardEvent>();
            var records = new List<byte[]>();
            try
            {
                long next = GetLastSequenceLocked(stewardID);
                foreach (var waiting in taken)
                {
                    // This is the Steward's source of truth, including side-effecting tool-call/result
                    // pairs. Flush the complete JSONL records to disk before publishing them so a process
                    // restart cannot acknowledge an event that existed only in an OS write buffer.
                    long number = next;
                    var own = new List<byte[]>(waiting.Events.Count);
                    try
                    {
                        foreach (var evt in waiting.Events)
                        {
                            evt.Sequence = ++number;
                            if (string.IsNullOrWhiteSpace(evt.EventID)) evt.EventID = Guid.NewGuid().ToString("N");
                            if (evt.Timestamp == default) evt.Timestamp = DateTime.UtcNow;
                            if (evt.PayloadJson != null && System.Text.Encoding.UTF8.GetByteCount(evt.PayloadJson) > MaxPayloadBytes)
                                evt.PayloadJson = TruncateUtf8(evt.PayloadJson, MaxPayloadBytes - 64) + "…(truncated)";
                            own.Add(System.Text.Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(evt) + Environment.NewLine));
                        }
                    }
                    catch (Exception ex)
                    {
                        // Its own fault, so nobody else's events fail with it, and its numbers go to the next.
                        waiting.Failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                        continue;
                    }
                    next = number;
                    events.AddRange(waiting.Events);
                    records.AddRange(own);
                }
                if (events.Count > 0) WriteLocked(stewardID, events, records, next);
            }
            catch (Exception ex)
            {
                var failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                foreach (var waiting in taken) waiting.Failure ??= failure;
            }
            finally
            {
                foreach (var waiting in taken) waiting.Done = true;
            }
        }

        private void WriteLocked(string stewardID, List<StewardEvent> events, List<byte[]> records, long next)
        {
            byte[] all = records.Count == 1 ? records[0] : records.SelectMany(r => r).ToArray();

            string path = LogPath(stewardID);
            long offset = 0, before = 0;
            var newest = newestInMemory.GetOrAdd(stewardID, _ => new NewestEvents());
            newest.BeginAppend();
            bool stored = false;
            try
            {
                using (var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
                           bufferSize: 4096))
                {
                    long end = before = fs.Seek(0, SeekOrigin.End);
                    if (end > 0)
                    {
                        fs.Seek(-1, SeekOrigin.End);
                        int last = fs.ReadByte();
                        fs.Seek(0, SeekOrigin.End);
                        if (last != '\n')
                        {
                            // A hard stop can leave one incomplete trailing JSON record. Isolate
                            // it before this append; otherwise both records become one unreadable
                            // line and the first post-restart event disappears with the tail.
                            fs.WriteByte((byte)'\n');
                        }
                    }
                    offset = fs.Position;
                    fs.Write(all, 0, all.Length);
                    fs.Flush(flushToDisk: true); // the one wait for the disk; writing through as well was a second
                }
                stored = true;
            }
            finally
            {
                // Parsed back from the bytes written, so memory gives exactly what the file would.
                newest.EndAppendMany(stored ? records.Select(r => ParseLine(r)).ToList() : null, before, offset + all.Length);
                // Some of the records may have reached the file all the same: the next append asks the file
                // for the last number instead of giving one of theirs out again.
                if (!stored) seqCache.TryRemove(stewardID, out _);
            }
            seqCache[stewardID] = next;
            for (int i = 0; i < events.Count; i++)
            {
                var evt = events[i];
                // Extend the sparse index only while it is complete. A partial index built from
                // appends alone would leave earlier offsets missing, and the early-return in
                // EnsureIndex would then accept it as authoritative.
                if (fullyIndexed.ContainsKey(stewardID) && (evt.Sequence - 1) % SparseStride == 0)
                {
                    var offsets = sparseOffsets.GetOrAdd(stewardID, _ => new());
                    lock (offsets) offsets.Add((evt.Sequence, offset));
                }
                offset += records[i].Length;
                lastByType.GetOrAdd(stewardID, _ => new(StringComparer.Ordinal))[evt.Type] = evt;
                if (evt.Type == StewardEventTypes.ExternalAction
                    && externalActions.TryGetValue(stewardID, out var ledger))
                    lock (ledger) ledger.Add(evt);
            }
            // Bump under the append lock (write is durably visible above): invalidates
            // any cached read of this Steward's log, and the coarse Steward-set key.
            CacheDeps.Bump(CacheKey(stewardID));
            CacheDeps.Bump(CacheKeyAll);
            // Publish while holding the per-Steward append lock so concurrent writers cannot
            // deliver sequence N+1 to retrieval/WebSocket subscribers before sequence N.
            using (StewardToolCallWatch.During("publish"))
                foreach (var evt in events)
                    try { EventAppended?.Invoke(evt); } catch { }
        }

        /// <summary>Reads events with Sequence &gt; <paramref name="sinceExclusive"/>, ascending, capped at <paramref name="max"/>.</summary>
        public List<StewardEvent> ReadSince(string stewardID, long sinceExclusive, int max = 500)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            if (max <= 0) return new List<StewardEvent>();

            // The website, WebSocket replay, and active wakes almost always read immediately after
            // the current cursor. When the whole missing range fits in this page, read it directly
            // from the file's end instead of cold-building an index over the Steward's unbounded
            // history. A genuinely old cursor still falls through to the sparse forward index so
            // paging keeps its "oldest max events after since" contract.
            long last = GetLastSequenceForRead(stewardID);
            if (sinceExclusive >= last) return new List<StewardEvent>();
            if (sinceExclusive >= Math.Max(0, last - max))
            {
                var newest = ReadNewestFromTail(stewardID, sinceExclusive, max);
                // Appends made since `last` was read push the oldest of the range out of a full page, and the
                // caller's cursor would then pass them for good. The forward read below returns the oldest first.
                if (newest.Count < max || newest[0].Sequence == sinceExclusive + 1) return newest;
            }

            var results = new List<StewardEvent>();
            string path = LogPath(stewardID);
            if (!File.Exists(path)) return results;
            EnsureIndex(stewardID);
            long offset = 0;
            // The offset lookup takes the list's own lock, never the append lock, which is held while
            // the disk confirms a write. The read itself is of append-only bytes, like EnumerateRange:
            // a record still being written is skipped as a partial line and returned by the next read.
            if (sparseOffsets.TryGetValue(stewardID, out var offsets))
                lock (offsets)
                    foreach (var item in offsets)
                    {
                        if (item.sequence > sinceExclusive + 1) break;
                        offset = item.offset;
                    }
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                fs.Seek(offset, SeekOrigin.Begin);
                using var sr = new StreamReader(fs);
                string? line;
                while ((line = sr.ReadLine()) != null && results.Count < max)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    StewardEvent? e = null;
                    try { e = JsonConvert.DeserializeObject<StewardEvent>(line); } catch { /* skip partial line */ }
                    if (e != null && e.Sequence > sinceExclusive) results.Add(e);
                }
            }
            return results;
        }

        /// <summary>
        /// Every external-action event of the Steward, ascending. The first call per Steward scans
        /// the log once, deserializing only lines that name the type; later calls are served from
        /// memory, which Append keeps current.
        /// </summary>
        public List<StewardEvent> ListExternalActions(string stewardID)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            if (!externalActions.ContainsKey(stewardID))
            {
                lock (BuildLockFor(stewardID))
                {
                    if (!externalActions.ContainsKey(stewardID))
                    {
                        string path = LogPath(stewardID);
                        var found = new List<StewardEvent>();
                        long snapshot;
                        using (LockFor(stewardID).Enter()) snapshot = FileLength(path);
                        ScanLines(path, 0, snapshot, (line, _) => CollectExternalAction(line, found));
                        using (LockFor(stewardID).Enter())
                        {
                            // Appends made during the unlocked scan are past the snapshot.
                            long end = FileLength(path);
                            if (end > snapshot)
                                ScanLines(path, snapshot, end, (line, _) => CollectExternalAction(line, found));
                            externalActions[stewardID] = found;
                        }
                    }
                }
            }
            // Its own lock, not the append lock: that one is held while the disk confirms a write.
            if (!externalActions.TryGetValue(stewardID, out var ledger)) return new List<StewardEvent>();
            lock (ledger) return ledger.OrderBy(e => e.Sequence).ToList();
        }

        private static void CollectExternalAction(ReadOnlySpan<byte> line, List<StewardEvent> found)
        {
            bool candidate = false;
            foreach (var needle in ExternalActionNeedles)
                if (line.IndexOf(needle) >= 0) { candidate = true; break; }
            if (!candidate) return;
            var e = ParseLine(line);
            if (e != null && e.Type == StewardEventTypes.ExternalAction) found.Add(e);
        }

        /// <summary>
        /// Reads the most recent <paramref name="count"/> events in ascending order directly from
        /// the log's end. This deliberately does not build the full sparse index or take the append
        /// lock: opening a Steward must remain cheap even when its history is hundreds of MB.
        /// </summary>
        public List<StewardEvent> ReadTail(string stewardID, int count)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            return count <= 0
                ? new List<StewardEvent>()
                : ReadNewestFromTail(stewardID, long.MinValue, count);
        }

        /// <summary>
        /// Reads the newest bounded window after a watermark, ascending. Wake rehydration wants the
        /// latest relevant context rather than a forward-paging cursor, so it must never parse the
        /// complete historical log merely because a digest watermark is old.
        /// </summary>
        public List<StewardEvent> ReadRecentSince(string stewardID, long sinceExclusive, int count)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            return count <= 0
                ? new List<StewardEvent>()
                : ReadNewestFromTail(stewardID, sinceExclusive, count);
        }

        /// <summary>
        /// Streams every event whose timestamp falls within [<paramref name="fromUtc"/>, <paramref name="toUtc"/>]
        /// (inclusive; null bounds are open-ended), ascending by sequence — the lossless export read.
        /// Unlike <see cref="ReadSince"/> this is uncapped and reads the append-only file directly
        /// (FileShare.ReadWrite, no append lock held) so a large export never stalls the fleet's
        /// concurrent event writes; a partially written trailing line is skipped rather than throwing.
        /// A bounded range reads only the stretches of the log that hold events of it, one stretch at
        /// a time, then whatever was appended meanwhile.
        /// </summary>
        public IEnumerable<StewardEvent> EnumerateRange(string stewardID, DateTime? fromUtc, DateTime? toUtc)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            string path = LogPath(stewardID);
            if (!File.Exists(path)) yield break;
            DateTime? from = fromUtc?.ToUniversalTime();
            DateTime? to = toUtc?.ToUniversalTime();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if ((from.HasValue || to.HasValue)
                && !JsonlTimeIndex.IsWhole(path, from, to, UtcNow(), line => TryReadEnvelope(line, out DateTime at, out string? _) ? at : null))
            {
                DateTime first = from ?? DateTime.MinValue, last = to ?? DateTime.MaxValue;
                long done = 0;
                foreach (var block in TimeBlocks(stewardID, path))
                {
                    done = block.End;
                    if (block.MaxUtc < first || block.MinUtc > last) continue;
                    bool whole = block.MinUtc >= first && block.MaxUtc <= last;
                    var found = new List<StewardEvent>();
                    ScanLines(path, block.Start, block.End, (line, offset) => JsonlTimeIndex.EachRecord(line, offset, (bytes, _) =>
                    {
                        if (!whole && TryReadEnvelope(bytes, out DateTime at, out string? _) && (at < first || at > last)) return;
                        var evt = ParseLine(bytes);
                        if (evt == null) return;
                        DateTime timestamp = evt.Timestamp.ToUniversalTime();
                        if (timestamp >= first && timestamp <= last) found.Add(evt);
                    }));
                    Interlocked.Add(ref analyticsBytesRead, block.End - block.Start);
                    foreach (var evt in found) yield return evt;
                }
                fs.Seek(done, SeekOrigin.Begin);
            }
            using var sr = new StreamReader(fs);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                StewardEvent? e = null;
                try { e = JsonConvert.DeserializeObject<StewardEvent>(line); } catch { /* skip partial/corrupt line */ }
                if (e == null) continue;
                DateTime ts = e.Timestamp.ToUniversalTime();
                if (from.HasValue && ts < from.Value) continue;
                if (to.HasValue && ts > to.Value) continue;
                yield return e;
            }
        }

        /// <summary>
        /// Every event of the given wakes, in log order, from one read of the whole log that parses only
        /// the lines naming one of them. An ID is searched for as Append writes it, quoted and escaped.
        /// </summary>
        internal List<StewardEvent> ReadWakes(string stewardID, IReadOnlySet<string> wakeIDs)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            var needles = wakeIDs.Select(id => System.Text.Encoding.UTF8.GetBytes(JsonConvert.ToString(id))).ToArray();
            var found = new List<StewardEvent>();
            string path = LogPath(stewardID);
            ScanLines(path, 0, FileLength(path), (whole, offset) => JsonlTimeIndex.EachRecord(whole, offset, (line, _) =>
            {
                foreach (var needle in needles)
                {
                    if (line.IndexOf(needle) < 0) continue;
                    var e = ParseLine(line);
                    if (e?.WakeID != null && wakeIDs.Contains(e.WakeID)) found.Add(e);
                    return;
                }
            }));
            return found;
        }

        /// <summary>
        /// Analytics needs every event in the selected range plus the sparse lifecycle transitions
        /// before it. Only the stretches of the log that hold events of the range are read; the earlier
        /// transitions come from the time index, which is brought up to date first.
        /// </summary>
        public IEnumerable<StewardEvent> EnumerateForAnalytics(
            string stewardID,
            DateTime fromUtc,
            DateTime toUtc)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            string path = LogPath(stewardID);
            if (!File.Exists(path)) yield break;
            DateTime from = fromUtc.ToUniversalTime();
            DateTime to = toUtc.ToUniversalTime();

            foreach (var block in TimeBlocks(stewardID, path))
            {
                if (block.MaxUtc < from || block.MinUtc > to)
                {
                    foreach (var transition in block.Lifecycle)
                        if (transition.Timestamp.ToUniversalTime() < from) yield return transition;
                    continue;
                }

                var found = new List<StewardEvent>();
                ScanLines(path, block.Start, block.End, (bytes, offset) =>
                {
                    if (TryReadEnvelope(bytes, out DateTime envelopeTimestamp, out string? envelopeType)
                        && (envelopeTimestamp > to || envelopeTimestamp < from
                            && !StewardLifecycleEvents.IsLifecycleCapableType(envelopeType)))
                        return;
                    var evt = ParseLine(bytes);
                    if (evt == null) return;
                    DateTime timestamp = evt.Timestamp.ToUniversalTime();
                    if (timestamp <= to && (timestamp >= from || StewardLifecycleEvents.TryReadToStatus(evt, out _)))
                        found.Add(evt);
                });
                Interlocked.Add(ref analyticsBytesRead, block.End - block.Start);
                foreach (var evt in found) yield return evt;
            }
        }

        /// <summary>A stretch of whole records: where it lies, the span of its timestamps (not assumed
        /// to be in order) and the lifecycle transitions in it. Never changed once in the index.</summary>
        private sealed record TimeBlock(long Start, long End, DateTime MinUtc, DateTime MaxUtc, IReadOnlyList<StewardEvent> Lifecycle);

        /// <summary>The clock the time index ages by; replaced in tests.</summary>
        internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        private sealed class TimeIndex
        {
            public DateTime BuiltUtc;
            public readonly List<TimeBlock> Blocks = new();
            public long End;
            /// <summary>The file's write time at End, and the first bytes of the last block (a record's
            /// sequence and event ID): how a log changed by anything but an append is noticed.</summary>
            public DateTime WrittenUtc;
            public byte[] Anchor = [];
        }

        private readonly ConcurrentDictionary<string, TimeIndex> timeIndexes = new(StringComparer.Ordinal);
        private const int TimeBlockBytes = 256 * 1024;

        /// <summary>Test-only counters: log bytes read to index them, and to answer analytics and bounded range reads.</summary>
        internal long TimeIndexBytesRead => timeIndexBytesRead;
        internal long AnalyticsBytesRead => analyticsBytesRead;
        private long timeIndexBytesRead;
        private long analyticsBytesRead;

        /// <summary>
        /// The log's blocks up to its current end. The first call per Steward reads the log once;
        /// later ones read only what was appended since. Callers for the same Steward wait for each
        /// other instead of scanning side by side; appends wait only for the length to be read.
        /// </summary>
        private TimeBlock[] TimeBlocks(string stewardID, string path)
        {
            var index = timeIndexes.GetOrAdd(stewardID, _ => new TimeIndex());
            lock (index)
            {
                long end;
                DateTime written;
                using (LockFor(stewardID).Enter())
                {
                    end = FileLength(path);
                    written = File.GetLastWriteTimeUtc(path);
                }
                DateTime now = UtcNow();
                if (now - index.BuiltUtc >= JsonlTimeIndex.MaxAge || now < index.BuiltUtc // whatever the checks below cannot see
                    || end < index.End // replaced by a shorter file, or by another one, or edited in place
                    || (end == index.End
                        ? written != index.WrittenUtc
                        : index.End > 0 && !ReadAt(path, index.Blocks[^1].Start, index.Anchor.Length).AsSpan().SequenceEqual(index.Anchor)))
                {
                    index.Blocks.Clear();
                    index.End = 0;
                    index.BuiltUtc = now;
                }
                if (end == index.End) return index.Blocks.ToArray();

                // The last block is replaced, not extended: a reader may still hold it.
                long start = index.End;
                DateTime min = DateTime.MaxValue, max = DateTime.MinValue;
                var lifecycle = new List<StewardEvent>();
                var added = new List<TimeBlock>();
                bool reopened = index.Blocks.Count > 0 && index.Blocks[^1].End - index.Blocks[^1].Start < TimeBlockBytes;
                if (reopened)
                {
                    var open = index.Blocks[^1];
                    (start, min, max) = (open.Start, open.MinUtc, open.MaxUtc);
                    lifecycle.AddRange(open.Lifecycle);
                }
                ScanLines(path, index.End, end, (line, lineOffset) => JsonlTimeIndex.EachRecord(line, lineOffset, (bytes, offset) =>
                {
                    if (offset - start >= TimeBlockBytes)
                    {
                        added.Add(new TimeBlock(start, offset, min, max, lifecycle));
                        (start, min, max, lifecycle) = (offset, DateTime.MaxValue, DateTime.MinValue, new());
                    }
                    bool enveloped = TryReadEnvelope(bytes, out DateTime timestamp, out string? type);
                    if (!enveloped || StewardLifecycleEvents.IsLifecycleCapableType(type))
                    {
                        var evt = ParseLine(bytes);
                        if (evt == null) return;
                        if (!enveloped)
                        {
                            // No stored time to go by, so this block is read for every range.
                            (min, max) = (DateTime.MinValue, DateTime.MaxValue);
                            return;
                        }
                        if (StewardLifecycleEvents.TryReadToStatus(evt, out _)) lifecycle.Add(evt);
                    }
                    if (timestamp < min) min = timestamp;
                    if (timestamp > max) max = timestamp;
                }));
                added.Add(new TimeBlock(start, end, min, max, lifecycle));
                byte[] anchor = ReadAt(path, start, (int)Math.Min(128, end - start));
                Interlocked.Add(ref timeIndexBytesRead, end - index.End);
                if (reopened) index.Blocks.RemoveAt(index.Blocks.Count - 1);
                index.Blocks.AddRange(added);
                index.End = end;
                index.WrittenUtc = written;
                index.Anchor = anchor;
                return index.Blocks.ToArray();
            }
        }

        private static byte[] ReadAt(string path, long offset, int count)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
            fs.Seek(offset, SeekOrigin.Begin);
            var bytes = new byte[count];
            int read = fs.ReadAtLeast(bytes, count, throwOnEndOfStream: false);
            return read == count ? bytes : bytes[..read];
        }

        /// <summary>The envelope from the front of a record: Timestamp and Type are written before the
        /// large fields, so the rest is decoded only when they are not there.</summary>
        private static bool TryReadEnvelope(ReadOnlySpan<byte> line, out DateTime timestamp, out string? type)
        {
            const int front = 1024;
            return line.Length > front && TryReadAnalyticsEnvelope(Decode(line[..front]), out timestamp, out type)
                || TryReadAnalyticsEnvelope(Decode(line), out timestamp, out type);
        }

        private static string Decode(ReadOnlySpan<byte> bytes) =>
            System.Text.Encoding.UTF8.GetString(bytes).TrimEnd('\r').TrimStart('\uFEFF');

        private static bool TryReadAnalyticsEnvelope(
            string json,
            out DateTime timestamp,
            out string? type)
        {
            timestamp = default;
            type = null;
            bool hasTimestamp = false;
            bool hasType = false;
            try
            {
                using var reader = new JsonTextReader(new StringReader(json))
                {
                    DateParseHandling = DateParseHandling.DateTime,
                };
                while (reader.Read())
                {
                    if (reader.TokenType != JsonToken.PropertyName) continue;
                    string? name = reader.Value?.ToString();
                    if (!reader.Read()) break;
                    if (string.Equals(name, nameof(StewardEvent.Timestamp), StringComparison.OrdinalIgnoreCase))
                    {
                        if (reader.Value is DateTime value)
                        {
                            timestamp = value.ToUniversalTime();
                            hasTimestamp = true;
                        }
                        else if (DateTime.TryParse(
                            reader.Value?.ToString(), CultureInfo.InvariantCulture,
                            DateTimeStyles.RoundtripKind, out value))
                        {
                            timestamp = value.ToUniversalTime();
                            hasTimestamp = true;
                        }
                    }
                    else if (string.Equals(name, nameof(StewardEvent.Type), StringComparison.OrdinalIgnoreCase))
                    {
                        type = DemiurgeLegacyNames.CurrentEventType(reader.Value?.ToString());
                        hasType = true;
                    }

                    // StewardEvent serializes Timestamp and Type before the potentially 32KB Text /
                    // PayloadJson fields, so the normal path stops before parsing those strings.
                    if (hasTimestamp && hasType) return true;
                }
            }
            catch { }
            return hasTimestamp && hasType;
        }

        public long GetLastSequence(string stewardID)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            // Lock-free once the sequence is known. Append publishes it only after its durable
            // write, so an unlocked read returns a value that was true at some instant during the
            // call — exactly the guarantee taking the lock would give — while keeping the fleet
            // list off a lock that Append holds across an fsync.
            if (seqCache.TryGetValue(stewardID, out long cached)) return cached;
            using (LockFor(stewardID).Enter()) return GetLastSequenceLocked(stewardID);
        }

        public StewardEvent? GetLastOfType(string stewardID, string type)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            EnsureIndex(stewardID);
            using (LockFor(stewardID).Enter())
            {
                return lastByType.TryGetValue(stewardID, out var byType) && byType.TryGetValue(type, out var evt)
                    ? evt : null;
            }
        }

        /// <summary>All Steward IDs that have an event log on disk.</summary>
        public List<string> AllStewardIDsWithLogs()
        {
            CacheDeps.NoteRead(CacheKeyAll);
            if (!Directory.Exists(root)) return new List<string>();
            return Directory.EnumerateFiles(root, "*.log.jsonl")
                .Select(f => Path.GetFileName(f).Replace(".log.jsonl", ""))
                .ToList();
        }

        private long GetLastSequenceLocked(string stewardID)
        {
            if (seqCache.TryGetValue(stewardID, out long cached)) return cached;
            // Only the final sequence number is wanted here, and the log's tail answers that in a
            // few KB. Building the sparse index instead costs a full parse of a log that grows
            // without bound — and /demiurge/list asks this of every Steward on every fleet event,
            // while Append asks it for every event written. It must never be O(log size).
            long last = ReadLastSequenceFromTailLocked(stewardID);
            seqCache[stewardID] = last;
            return last;
        }

        private long GetLastSequenceForRead(string stewardID)
        {
            if (seqCache.TryGetValue(stewardID, out long cached)) return cached;
            using (LockFor(stewardID).Enter()) return GetLastSequenceLocked(stewardID);
        }

        /// <summary>
        /// Reverse-scans complete JSONL records from a snapshot of the current file length. Records
        /// can cross chunk boundaries; a partial crash tail is ignored. Results are collected
        /// newest-first and reversed before return, preserving the public ascending-order contract.
        /// No Steward lock is taken, so a history viewer cannot stop an agent from appending.
        /// Answered from memory when the newest events held there reach far enough back.
        /// </summary>
        private List<StewardEvent> ReadNewestFromTail(string stewardID, long sinceExclusive, int count)
        {
            string path = LogPath(stewardID);
            if (!NewestInMemoryEnabled) return ReadNewestFromFile(path, sinceExclusive, count, out _, out _);
            var newest = newestInMemory.GetOrAdd(stewardID, _ => new NewestEvents());
            if (newest.TryRead(sinceExclusive, count, () => FileLength(path), out var remembered))
            {
                if (newest.CheckIsDue(UtcNow())) _ = Task.Run(() => CheckNewest(path, newest));
                return remembered;
            }
            long version = newest.Version;
            var read = ReadNewestFromFile(path, sinceExclusive, count, out long length, out bool whole);
            newest.Remember(read, length, whole, version, UtcNow());
            return read;
        }

        /// <summary>Off, every read of the newest events goes to the file again.</summary>
        internal bool NewestInMemoryEnabled { get; set; } = true;
        private readonly ConcurrentDictionary<string, NewestEvents> newestInMemory = new(StringComparer.Ordinal);

        /// <summary>Compares what is remembered with the file, and forgets it when they differ.</summary>
        internal bool CheckNewest(string path, NewestEvents newest)
        {
            try
            {
                var (held, version) = newest.Snapshot();
                if (held.Count == 0) return true;
                var stored = ReadNewestFromFile(path, long.MinValue, held.Count, out _, out _);
                if (held.Select(JsonConvert.SerializeObject).SequenceEqual(stored.Select(JsonConvert.SerializeObject))) return true;
                if (!newest.ForgetIfStill(version)) return true; // appended to meanwhile: the next check decides
                log($"Demiurge event log: the newest events in memory differed from {Path.GetFileName(path)} and were read again from the file.");
                return false;
            }
            catch (Exception ex)
            {
                log($"Demiurge event log: could not compare memory with {Path.GetFileName(path)}: {ex.Message}");
                return true;
            }
        }

        /// <summary>
        /// The newest events of one log: an unbroken run ending at the last durable record.
        /// Source of truth: the log file. Its only writer is <see cref="AppendMany"/>, which adds records
        /// here once they are on disk. A file of another length (another writer, a replaced file) is read
        /// again; an edit that keeps the length is found by the check every <see cref="CheckEvery"/>.
        /// While a write is being confirmed the file is not even asked its length: Windows answers that only
        /// once the write is through, so readers would wait for the disk after all.
        /// </summary>
        internal sealed class NewestEvents
        {
            internal const int MaxEvents = 2000, MaxCharacters = 3_000_000;
            internal static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(10);
            private readonly object gate = new();
            private readonly List<StewardEvent> events = new();
            private bool known, whole, appending;
            private long end, characters, version;
            private DateTime checkedUtc;

            public long Version { get { lock (gate) return version; } }

            public void BeginAppend() { lock (gate) { appending = true; version++; } }

            /// <summary>Null when the record could not be stored: what the file holds is then unknown.</summary>
            public void EndAppend(StewardEvent? stored, long fileBefore, long fileAfter) =>
                EndAppendMany([stored], fileBefore, fileAfter);

            /// <inheritdoc cref="EndAppend"/>
            public void EndAppendMany(IReadOnlyList<StewardEvent?>? stored, long fileBefore, long fileAfter)
            {
                lock (gate)
                {
                    appending = false;
                    version++;
                    if (!known) return;
                    if (stored == null || stored.Contains(null) || fileBefore != end) { Forget(); return; }
                    foreach (var e in stored)
                    {
                        events.Add(e!);
                        characters += Size(e!);
                    }
                    end = fileAfter;
                    Trim();
                }
            }

            public bool TryRead(long sinceExclusive, int count, Func<long> fileLength, out List<StewardEvent> found)
            {
                found = new List<StewardEvent>();
                long before;
                lock (gate)
                {
                    if (!known) return false;
                    if (appending) return Answer(sinceExclusive, count, found);
                    before = version;
                }
                long length = fileLength();
                lock (gate)
                {
                    if (!known) return false;
                    // An append of ours since then explains any difference; the next read looks again.
                    if (version == before && length != end) { Forget(); return false; }
                    return Answer(sinceExclusive, count, found);
                }
            }

            private bool Answer(long sinceExclusive, int count, List<StewardEvent> found)
            {
                int first = events.Count;
                while (first > 0 && events.Count - first < count && events[first - 1].Sequence > sinceExclusive) first--;
                // Ran out before the page was full or the cursor was met: the rest is only in the file.
                if (first == 0 && events.Count < count && !whole) return false;
                found.Capacity = events.Count - first;
                for (int i = first; i < events.Count; i++) found.Add(events[i].Copy());
                return true;
            }

            public void Remember(List<StewardEvent> read, long fileLength, bool readWhole, long versionBefore, DateTime now)
            {
                lock (gate)
                {
                    if (appending || version != versionBefore || read.Count == 0) return;
                    if (known && events.Count >= read.Count && end == fileLength) return;
                    Forget();
                    foreach (var e in read) { events.Add(e.Copy()); characters += Size(e); }
                    (known, whole, end, checkedUtc) = (true, readWhole, fileLength, now);
                    Trim();
                }
            }

            public bool CheckIsDue(DateTime now)
            {
                lock (gate)
                {
                    if (now - checkedUtc < CheckEvery && now >= checkedUtc) return false;
                    checkedUtc = now;
                    return true;
                }
            }

            public (List<StewardEvent> Events, long Version) Snapshot()
            {
                lock (gate) return (events.Select(e => e.Copy()).ToList(), version);
            }

            public bool ForgetIfStill(long expected)
            {
                lock (gate)
                {
                    if (version != expected) return false;
                    Forget();
                    return true;
                }
            }

            private void Forget()
            {
                events.Clear();
                (known, whole, end, characters) = (false, false, 0, 0);
            }

            /// <summary>Lets go of the oldest quarter at once, so that most appends move nothing.</summary>
            private void Trim()
            {
                if (events.Count <= MaxEvents && characters <= MaxCharacters) return;
                int drop = 0;
                while (drop < events.Count - 1 && (events.Count - drop > MaxEvents * 3 / 4 || characters > MaxCharacters * 3 / 4))
                    characters -= Size(events[drop++]);
                events.RemoveRange(0, drop);
                whole = false;
            }

            private static long Size(StewardEvent e) => 200 + (e.Text?.Length ?? 0) + (e.PayloadJson?.Length ?? 0);
        }

        /// <param name="length">The file's length when it was read.</param>
        /// <param name="whole">Whether the start of the file was reached, so nothing older exists.</param>
        private static List<StewardEvent> ReadNewestFromFile(string path, long sinceExclusive, int count, out long length, out bool whole)
        {
            (length, whole) = (0, false);
            var newestFirst = new List<StewardEvent>(Math.Min(count, 2048));
            if (!File.Exists(path)) return newestFirst;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long position = length = fs.Length;
            if (position == 0) return newestFirst;

            var reversedLine = new List<byte>(4096);
            var chunk = new byte[ReverseReadChunkBytes];
            bool reachedBoundary = false;

            while (position > 0 && newestFirst.Count < count && !reachedBoundary)
            {
                int bytesToRead = (int)Math.Min(chunk.Length, position);
                position -= bytesToRead;
                fs.Seek(position, SeekOrigin.Begin);
                fs.ReadExactly(chunk, 0, bytesToRead);

                for (int i = bytesToRead - 1; i >= 0; i--)
                {
                    if (chunk[i] != (byte)'\n')
                    {
                        reversedLine.Add(chunk[i]);
                        continue;
                    }

                    reachedBoundary = ConsumeReverseLine();
                    if (reachedBoundary || newestFirst.Count >= count) break;
                }
            }

            if (!reachedBoundary && newestFirst.Count < count && reversedLine.Count > 0)
                reachedBoundary = ConsumeReverseLine();
            whole = position == 0 && !reachedBoundary && newestFirst.Count < count;

            newestFirst.Reverse();
            return newestFirst;

            bool ConsumeReverseLine()
            {
                if (reversedLine.Count == 0) return false; // normal trailing newline / blank record

                var bytes = reversedLine.ToArray();
                Array.Reverse(bytes);
                reversedLine.Clear();

                StewardEvent? evt = null;
                try
                {
                    string line = System.Text.Encoding.UTF8.GetString(bytes)
                        .TrimEnd('\r')
                        .TrimStart('\uFEFF');
                    if (!string.IsNullOrWhiteSpace(line))
                        evt = JsonConvert.DeserializeObject<StewardEvent>(line);
                }
                catch { /* partial/corrupt record: continue to the preceding complete line */ }

                if (evt == null) return false;
                if (evt.Sequence <= sinceExclusive) return true;
                newestFirst.Add(evt);
                return false;
            }
        }

        /// <summary>
        /// Highest sequence in the log, read from the last <see cref="TailProbeBytes"/> of the file.
        /// Only whole lines are considered (the first line of a mid-file window may be a fragment),
        /// and the window widens until something parses so a corrupt or oversized tail still resolves
        /// to the same answer a full read would give.
        /// </summary>
        private long ReadLastSequenceFromTailLocked(string stewardID)
        {
            string path = LogPath(stewardID);
            if (!File.Exists(path)) return 0;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long length = fs.Length;
            if (length == 0) return 0;

            for (long window = Math.Min(TailProbeBytes, length); ; window = Math.Min(window * 8, length))
            {
                fs.Seek(length - window, SeekOrigin.Begin);
                var buffer = new byte[window];
                fs.ReadExactly(buffer, 0, (int)window);

                string[] lines = System.Text.Encoding.UTF8.GetString(buffer).Split('\n');
                // A window that starts mid-file begins with the tail of an earlier record.
                int first = window < length ? 1 : 0;
                long last = 0;
                for (int i = first; i < lines.Length; i++)
                {
                    string line = lines[i].TrimEnd('\r').TrimStart('\uFEFF');
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var e = JsonConvert.DeserializeObject<StewardEvent>(line);
                        if (e != null && e.Sequence > last) last = e.Sequence;
                    }
                    catch { /* partial/corrupt trailing record */ }
                }
                if (last > 0 || window >= length) return last;
            }
        }

        /// <summary>
        /// Builds the sparse offset and last-of-type index from one full read of the log. The bulk
        /// of the read runs outside the append lock, up to a length taken under it (Append writes
        /// whole records under that lock, so the length is a record boundary); only the records
        /// appended meanwhile are read under the lock, before the index is published.
        /// </summary>
        private void EnsureIndex(string stewardID)
        {
            if (fullyIndexed.ContainsKey(stewardID)) return;
            lock (BuildLockFor(stewardID))
            {
                if (fullyIndexed.ContainsKey(stewardID)) return;
                Interlocked.Increment(ref fullIndexBuilds);
                long last = 0;
                string path = LogPath(stewardID);
                var offsets = new List<(long sequence, long offset)>();
                var types = new Dictionary<string, StewardEvent>(StringComparer.Ordinal);
                long snapshot;
                using (LockFor(stewardID).Enter()) snapshot = FileLength(path);
                ScanLines(path, 0, snapshot, IndexLine);
                using (LockFor(stewardID).Enter())
                {
                    long end = FileLength(path);
                    if (end > snapshot) ScanLines(path, snapshot, end, IndexLine);
                    seqCache[stewardID] = last;
                    sparseOffsets[stewardID] = offsets;
                    lastByType[stewardID] = types;
                    fullyIndexed[stewardID] = 0;
                }

                void IndexLine(ReadOnlySpan<byte> line, long offset)
                {
                    var e = ParseLine(line);
                    if (e == null) return;
                    if ((e.Sequence - 1) % SparseStride == 0) offsets.Add((e.Sequence, offset));
                    if (e.Sequence > last) last = e.Sequence;
                    types[e.Type] = e;
                }
            }
        }

        internal delegate void LineHandler(ReadOnlySpan<byte> line, long offset);

        internal static long FileLength(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }

        /// <summary>Calls <paramref name="onLine"/> for every line in [start, end) with the line's
        /// byte offset. Chunked: this can walk a log of hundreds of MB.</summary>
        internal static void ScanLines(string path, long start, long end, LineHandler onLine)
        {
            if (end <= start || !File.Exists(path)) return;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                bufferSize: 1, FileOptions.SequentialScan);
            fs.Seek(start, SeekOrigin.Begin);
            var chunk = new byte[64 * 1024];
            byte[] pending = new byte[4096];
            int pendingLength = 0;
            long position = start;
            long lineOffset = start;
            while (position < end)
            {
                int read = fs.Read(chunk, 0, (int)Math.Min(chunk.Length, end - position));
                if (read <= 0) break;
                int lineStart = 0;
                while (lineStart < read)
                {
                    int newline = chunk.AsSpan(lineStart, read - lineStart).IndexOf((byte)'\n');
                    if (newline < 0) break;
                    if (pendingLength > 0)
                    {
                        Keep(chunk.AsSpan(lineStart, newline));
                        onLine(pending.AsSpan(0, pendingLength), lineOffset);
                        pendingLength = 0;
                    }
                    else onLine(chunk.AsSpan(lineStart, newline), lineOffset);
                    lineStart += newline + 1;
                    lineOffset = position + lineStart;
                }
                if (lineStart < read) Keep(chunk.AsSpan(lineStart, read - lineStart));
                position += read;
            }
            if (pendingLength > 0) onLine(pending.AsSpan(0, pendingLength), lineOffset);

            void Keep(ReadOnlySpan<byte> bytes)
            {
                if (pendingLength + bytes.Length > pending.Length)
                    Array.Resize(ref pending, Math.Max(pending.Length * 2, pendingLength + bytes.Length));
                bytes.CopyTo(pending.AsSpan(pendingLength));
                pendingLength += bytes.Length;
            }
        }

        private static StewardEvent? ParseLine(ReadOnlySpan<byte> bytes)
        {
            try
            {
                string line = Decode(bytes);
                return string.IsNullOrWhiteSpace(line) ? null : JsonConvert.DeserializeObject<StewardEvent>(line);
            }
            catch { return null; /* partial/corrupt record */ }
        }

        private static string TruncateUtf8(string s, int maxBytes)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(s);
            if (bytes.Length <= maxBytes) return s;
            int len = maxBytes;
            while (len > 0 && (bytes[len] & 0xC0) == 0x80) len--; // don't split a code point
            return System.Text.Encoding.UTF8.GetString(bytes, 0, len);
        }
    }
}
