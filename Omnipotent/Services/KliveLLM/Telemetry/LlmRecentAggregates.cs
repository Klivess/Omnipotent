using System.Diagnostics;

namespace Omnipotent.Services.KliveLLM.Telemetry
{
    /// <summary>
    /// The newest rows of the ledger's summary tables, kept in memory as they are stored, so that a page read does not
    /// fetch them from the disk again.
    ///
    /// Source of truth: the tables themselves (agg_1m, agg_1h, agg_1d, router_1h, router_hours, marks) in klivellm.db.
    /// Writers of those tables, all in <see cref="LlmTelemetryDb"/> and all under its write lock:
    ///   Write            hands its rows over once they are committed; when the commit itself fails, what it touched is dropped here.
    ///   Prune            hands over its cut-off in the same way.
    ///   CheckRouterHours and FillRouterHours   router_hours is dropped here, and only loaded once they have completed it.
    ///   Migrate          (renamed services) drops everything here.
    /// Spooled, imported and handed-over calls all go through Write.
    /// Max age: 24 hours, then each table is read from the file again and compared; the file's rows win. A copy that could
    /// not be read again for 48 hours is dropped.
    /// Way back: the setting KliveLLM_RecentAggregatesInMemory (on by default), looked at every minute. Off, or whenever a
    /// table or the window asked for is not here, the read goes to the file as it always did.
    /// Never for budgets: they read the file (<see cref="LlmTelemetryDb.ReadAggregatesFromFile"/>).
    /// </summary>
    internal sealed class LlmRecentAggregates
    {
        internal const string RouterHours = "router_hours", RouterHourRows = "router_1h", Marks = "marks";
        internal static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
        /// <summary>After a load that failed, the file is read for this long before another is tried.</summary>
        private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);
        /// <summary>How long a read waits for a load that another one is doing before it goes to the file itself.</summary>
        private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(60);
        private const long HourMs = 3_600_000, DayMs = 24 * HourMs;
        /// <summary>What a row costs beside its payload and names, roughly.</summary>
        private const int RowOverhead = 160;

        /// <summary>A row's key after its time. Compared as SQLite compares it: by bytes, column by column.</summary>
        internal sealed class RowName : IComparable<RowName>
        {
            public readonly string Service, Lane, Router, Provider, Model, Kind;
            /// <summary>A mark's row id; the other tables have none.</summary>
            public readonly long Id;

            public RowName(string service, string lane, string router, string provider, string model, string kind, long id = 0)
                => (Service, Lane, Router, Provider, Model, Kind, Id) = (service, lane, router, provider, model, kind, id);

            public static RowName OfRouter(string router) => new("", "", router, "", "", "");
            public static RowName OfMark(long id) => new("", "", "", "", "", "", id);

            public int CompareTo(RowName? other)
            {
                if (other == null) return 1;
                int c = string.CompareOrdinal(Service, other.Service);
                if (c == 0) c = string.CompareOrdinal(Lane, other.Lane);
                if (c == 0) c = string.CompareOrdinal(Router, other.Router);
                if (c == 0) c = string.CompareOrdinal(Provider, other.Provider);
                if (c == 0) c = string.CompareOrdinal(Model, other.Model);
                if (c == 0) c = string.CompareOrdinal(Kind, other.Kind);
                return c != 0 ? c : Id.CompareTo(other.Id);
            }

            public string Dimension(string name) => name switch
            {
                "service" => Service,
                "lane" => Service + "/" + Lane,
                "router" => Router,
                "provider" => Provider,
                "model" => Model,
                "kind" => Kind,
                _ => "",
            };

            public bool IsPlain => LlmRecentAggregates.IsPlain(Service) && LlmRecentAggregates.IsPlain(Lane) && LlmRecentAggregates.IsPlain(Router)
                && LlmRecentAggregates.IsPlain(Provider) && LlmRecentAggregates.IsPlain(Model) && LlmRecentAggregates.IsPlain(Kind);

            /// <summary>The same name on strings that are shared with every other row.</summary>
            public RowName Shared(HashSet<string> names)
            {
                string One(string s)
                {
                    if (names.TryGetValue(s, out string? known)) return known;
                    names.Add(s);
                    return s;
                }
                return new(One(Service), One(Lane), One(Router), One(Provider), One(Model), One(Kind), Id);
            }
        }

        internal sealed record MarkText(string Kind, string Title, string? Detail);

        /// <summary>A stored row. The value is byte[] (agg tables), string (router_1h), <see cref="LlmRouterHourCounts"/> or
        /// <see cref="MarkText"/>, and is never changed once it is here.</summary>
        internal readonly record struct Row(long Ts, RowName Name, object Value);

        /// <summary>One committed change: a row put in place, or (without a name) everything before a time deleted.</summary>
        internal readonly record struct Change(string Table, long Ts, RowName? Name, object? Value)
        {
            public static Change Put(string table, long ts, RowName name, object value) => new(table, ts, name, value);
            public static Change Pruned(string table, long before) => new(table, before, null, null);
        }

        /// <summary>
        /// Whether text compares the same here as in the file, and comes back from it unchanged. Half a surrogate pair or
        /// a NUL would not, and pairs sort differently as UTF-8. No service, router or model has any: a table that meets
        /// one is left to the file.
        /// </summary>
        internal static bool IsPlain(string text)
        {
            foreach (char c in text)
                if (c == '\0' || char.IsSurrogate(c)) return false;
            return true;
        }

        /// <summary>Text that is only shown, as the file gives it back.</summary>
        private static string? Stored(string? text)
        {
            if (text == null || IsPlain(text)) return text;
            if (text.Contains('\0')) throw new InvalidDataException("A text with a NUL in it is left to the file.");
            return System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(text));
        }

        /// <summary>The rows of one table from a time on. Used under <see cref="sync"/> once it is shared.</summary>
        private sealed class Copy
        {
            /// <summary>Every stored row from this time on is here.</summary>
            public long From;
            public DateTime LoadedUtc;
            public long Bytes;
            public int Rows;
            public readonly SortedList<long, SortedList<RowName, object>> ByTs = new();
            private readonly HashSet<string> names = new(StringComparer.Ordinal);

            public void Apply(in Change change)
            {
                if (change.Name == null) RemoveBefore(change.Ts);
                else Put(change.Ts, change.Name, change.Value!);
            }

            public void Put(long ts, RowName name, object value)
            {
                if (ts < From) return;
                if (!name.IsPlain) throw new InvalidDataException("A name that sorts differently in the file is left to it.");
                if (value is MarkText mark) value = new MarkText(Stored(mark.Kind)!, Stored(mark.Title)!, Stored(mark.Detail));
                else if (value is string json) value = Stored(json)!;
                if (!ByTs.TryGetValue(ts, out var rows)) ByTs[ts] = rows = new SortedList<RowName, object>();
                int at = rows.IndexOfKey(name);
                if (at >= 0)
                {
                    Bytes += Size(value) - Size(rows.GetValueAtIndex(at));
                    rows.SetValueAtIndex(at, value);
                    return;
                }
                rows.Add(name.Shared(names), value);
                Bytes += Size(value) + RowOverhead;
                Rows++;
            }

            public void RemoveBefore(long ts)
            {
                for (int i = FirstAt(ts) - 1; i >= 0; i--) RemoveAt(i);
            }

            /// <summary>Lets go of the oldest time there is; the window then starts after it.</summary>
            public void DropOldest()
            {
                From = ByTs.GetKeyAtIndex(0) + 1;
                RemoveAt(0);
            }

            private void RemoveAt(int index)
            {
                var rows = ByTs.GetValueAtIndex(index);
                foreach (var value in rows.Values) Bytes -= Size(value) + RowOverhead;
                Rows -= rows.Count;
                ByTs.RemoveAt(index);
            }

            /// <summary>The place of the first time at or after <paramref name="ts"/>.</summary>
            public int FirstAt(long ts)
            {
                int lo = 0, hi = ByTs.Count;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (ByTs.GetKeyAtIndex(mid) < ts) lo = mid + 1;
                    else hi = mid;
                }
                return lo;
            }

            private static long Size(object value) => value switch
            {
                byte[] payload => payload.Length,
                string text => 2L * text.Length,
                MarkText mark => 2L * (mark.Kind.Length + mark.Title.Length + (mark.Detail?.Length ?? 0)),
                _ => 48,
            };
        }

        private sealed class Table
        {
            public Table(string name, long keepMs) => (Name, KeepMs) = (name, keepMs);
            public readonly string Name;
            public readonly long KeepMs;
            /// <summary>Held by whoever loads the table: one load at a time.</summary>
            public readonly object Gate = new();
            // The rest is read and changed under sync.
            public Copy? Copy;
            /// <summary>What was committed since the load that is running began.</summary>
            public List<Change>? Log;
            /// <summary>Counts how often the copy was dropped: a load that was running meanwhile is not used.</summary>
            public int Dropped;
            public DateTime RetryUtc;
        }

        private readonly LlmTelemetryDb db;
        private readonly object sync = new();
        private readonly object fileCacheGate = new();
        private bool fileRead;
        private volatile bool enabled;

        /// <summary>In the order they are loaded: what the page shows first comes first.</summary>
        private readonly Table[] tables =
        {
            // The last 24 hours and the 24 before them, each up to one wide bucket longer.
            new("agg_1m", 51 * HourMs),
            // 90 days and the 90 before them, in whole days.
            new("agg_1d", 183 * DayMs),
            new(RouterHours, 31 * DayMs + 2 * HourMs),
            new(RouterHourRows, 27 * HourMs),
            new(Marks, 183 * DayMs),
            new("agg_1h", 31 * DayMs + 2 * HourMs),
        };
        /// <summary>Which table lets go of its oldest rows first when all of it is too much.</summary>
        private static readonly string[] ShrinkOrder = { "agg_1h", "agg_1d", "agg_1m", RouterHourRows, RouterHours, Marks };

        public LlmRecentAggregates(LlmTelemetryDb db) => this.db = db;

        public Action<string> Log { get; set; } = _ => { };
        /// <summary>Ends a load when the ledger stops.</summary>
        public CancellationToken Stopping { get; set; }
        public long MaxBytes { get; set; } = 64L * 1024 * 1024;

        /// <summary>Test seams: the time, and a call between a load's read of the file and its taking effect.</summary>
        internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
        internal Action<string>? RowsRead { get; set; }

        public bool Enabled
        {
            get => enabled;
            set
            {
                if (enabled == value) return;
                enabled = value;
                DropAll();
            }
        }

        private long NowMs => new DateTimeOffset(UtcNow()).ToUnixTimeMilliseconds();
        private Table? Find(string name) => Array.Find(tables, t => t.Name == name);

        internal bool IsLoaded(string table)
        {
            lock (sync) return Find(table)?.Copy != null;
        }

        internal long Bytes
        {
            get { lock (sync) return tables.Sum(t => t.Copy?.Bytes ?? 0); }
        }

        // ── reads ──

        /// <summary>The rows of [from, to) in the order of the table's key, or false when the file must be asked. The first
        /// read of a table loads it, and reads that come meanwhile wait for that.</summary>
        public bool TryRead(string name, long fromMs, long toMs, out List<Row> rows)
        {
            rows = new List<Row>();
            if (!enabled || Find(name) is not { } table) return false;
            if (!TryCopy(table, fromMs, toMs, rows, out bool loaded))
            {
                // Loading would not help a window that starts before what is kept.
                if (loaded || fromMs < NowMs - table.KeepMs || !EnsureLoaded(table)) return false;
                return TryCopy(table, fromMs, toMs, rows, out _);
            }
            return true;
        }

        private bool TryCopy(Table table, long fromMs, long toMs, List<Row> rows, out bool loaded)
        {
            // Only references are copied under the lock; they are decoded outside it.
            lock (sync)
            {
                loaded = table.Copy != null;
                if (table.Copy is not { } copy || fromMs < copy.From) return false;
                for (int i = copy.FirstAt(fromMs); i < copy.ByTs.Count; i++)
                {
                    long ts = copy.ByTs.GetKeyAtIndex(i);
                    if (ts >= toMs) break;
                    foreach (var (name, value) in copy.ByTs.GetValueAtIndex(i)) rows.Add(new Row(ts, name, value));
                }
                return true;
            }
        }

        // ── writes ──

        /// <summary>
        /// Takes over a committed transaction, all of it under one lock, so a read sees all of it or nothing. Call it
        /// under the write lock, right after the commit. It never throws: what is written is written, and a table it
        /// cannot keep in step is dropped instead.
        /// </summary>
        public void Apply(IReadOnlyList<Change> changes)
        {
            if (changes.Count == 0) return;
            string? problem = null;
            lock (sync)
            {
                try
                {
                    foreach (var change in changes)
                    {
                        if (Find(change.Table) is not { } table) continue;
                        table.Log?.Add(change);
                        table.Copy?.Apply(change);
                    }
                    ForgetOld();
                    Fit();
                }
                catch (Exception ex)
                {
                    problem = ex.Message;
                    foreach (var change in changes)
                    {
                        if (Find(change.Table) is not { } table) continue;
                        Drop(table);
                        table.RetryUtc = UtcNow() + RetryAfter;
                    }
                }
            }
            if (problem != null) Say($"KliveLLM ledger: new rows could not be kept in memory ({problem}); they are read from the file for now.");
        }

        /// <summary>For when it is not known what the file holds: these tables are read from it again.</summary>
        public void Drop(IEnumerable<string> names)
        {
            lock (sync)
                foreach (string name in names)
                    if (Find(name) is { } table) Drop(table);
        }

        public void DropAll() => Drop(tables.Select(t => t.Name));

        private static void Drop(Table table)
        {
            table.Copy = null;
            table.Log = null;
            table.Dropped++;
        }

        /// <summary>Lets the windows move on with the time, an hour at a time.</summary>
        private void ForgetOld()
        {
            long now = NowMs;
            foreach (var table in tables)
            {
                if (table.Copy is not { } copy || now - table.KeepMs - copy.From < HourMs) continue;
                copy.From = now - table.KeepMs;
                copy.RemoveBefore(copy.From);
            }
        }

        private void Fit()
        {
            long total = tables.Sum(t => t.Copy?.Bytes ?? 0);
            foreach (string name in ShrinkOrder)
            {
                if (total <= MaxBytes) return;
                if (Find(name)?.Copy is not { } copy) continue;
                long before = copy.Bytes, others = total - before;
                while (others + copy.Bytes > MaxBytes && copy.ByTs.Count > 0) copy.DropOldest();
                total = others + copy.Bytes;
            }
        }

        // ── loading ──

        /// <summary>Loads what is not here yet, and reads again what is older than <see cref="MaxAge"/>.</summary>
        public void LoadMissingOrOld(CancellationToken ct)
        {
            foreach (var table in tables)
            {
                ct.ThrowIfCancellationRequested();
                if (!enabled) return;
                if (table.Name == RouterHours && !db.RouterHoursReady) continue;
                lock (table.Gate)
                {
                    DateTime? loadedUtc;
                    DateTime retryUtc;
                    lock (sync) (loadedUtc, retryUtc) = (table.Copy?.LoadedUtc, table.RetryUtc);
                    var now = UtcNow();
                    if (loadedUtc is { } loaded && now - loaded < MaxAge || now < retryUtc) continue;
                    if (!Load(table, ct) && loadedUtc is { } old && now - old > 2 * MaxAge)
                        lock (sync) Drop(table);
                }
            }
        }

        private bool EnsureLoaded(Table table)
        {
            if (!Monitor.TryEnter(table.Gate, LongestWait)) return false;
            try
            {
                lock (sync)
                {
                    if (table.Copy != null) return true;
                    if (UtcNow() < table.RetryUtc) return false;
                }
                return Load(table, Stopping);
            }
            finally { Monitor.Exit(table.Gate); }
        }

        /// <summary>
        /// Reads one table from the file and puts it in place of the copy there is, which goes on answering until then.
        /// Call it with the table's gate held. Whatever is committed after the log is opened is replayed over what was
        /// read, in the order it was committed: rows are whole, so one that was read already is only put there again, and
        /// a row written after a cut-off is not lost to it. On a failure the copy there is stays.
        /// </summary>
        private bool Load(Table table, CancellationToken ct)
        {
            var took = Stopwatch.StartNew();
            string? message = null;
            bool done = false, writesHeld = false;
            try
            {
                ReadFileOnce(ct);
                int dropped;
                bool again;
                lock (sync)
                {
                    table.Log = new List<Change>();
                    dropped = table.Dropped;
                    again = table.Copy != null;
                }
                took.Restart();
                var copy = new Copy { From = NowMs - table.KeepMs, LoadedUtc = UtcNow() };
                long complete = db.ReadForMemory(table.Name, copy.From, row =>
                {
                    copy.Put(row.Ts, row.Name, row.Value);
                    while (copy.Bytes > MaxBytes && copy.ByTs.Count > 1) copy.DropOldest();
                }, ct);
                copy.From = Math.Max(copy.From, complete);
                RowsRead?.Invoke(table.Name);
                // To compare the two, no commit may be in one and not yet in the other.
                if (again) { db.WriteLock.Wait(ct); writesHeld = true; }
                lock (sync)
                {
                    if (table.Dropped == dropped && enabled)
                    {
                        foreach (var change in table.Log!) copy.Apply(change);
                        int different = table.Copy is { } old ? Differences(old, copy) : 0;
                        table.Copy = copy;
                        ForgetOld();
                        Fit();
                        done = true;
                        message = different > 0
                            ? $"KliveLLM ledger: {different:N0} rows of {table.Name} in memory were not as in the file; the file's are used now."
                            : again ? null
                            : $"KliveLLM ledger: {table.Name} since {DateTimeOffset.FromUnixTimeMilliseconds(copy.From).UtcDateTime:yyyy-MM-dd HH:mm} UTC is in memory: {copy.Rows:N0} rows, {copy.Bytes / 1_048_576.0:0.0} MB, read in {took.ElapsedMilliseconds:N0} ms.";
                    }
                }
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                lock (sync) table.RetryUtc = UtcNow() + RetryAfter;
                message = $"KliveLLM ledger: {table.Name} could not be read into memory ({ex.Message}); it is read from the file for now.";
            }
            finally
            {
                lock (sync) table.Log = null;
                if (writesHeld) db.WriteLock.Release();
            }
            if (message != null) Say(message);
            return done;
        }

        /// <summary>Before the first load, the whole file is read once from front to back: the rows are spread over it, and
        /// fetching their pages one by one takes a busy disk far longer.</summary>
        private void ReadFileOnce(CancellationToken ct)
        {
            // Without it the load is only slower.
            if (!Monitor.TryEnter(fileCacheGate, LongestWait)) return;
            try
            {
                if (fileRead) return;
                var (bytes, took) = db.ReadIntoFileCache(ct);
                fileRead = true;
                Say($"KliveLLM ledger: its file was read once ({bytes / 1_048_576.0:0.0} MB in {took.TotalMilliseconds:N0} ms).");
            }
            finally { Monitor.Exit(fileCacheGate); }
        }

        private static int Differences(Copy old, Copy fresh)
        {
            long from = Math.Max(old.From, fresh.From);
            var before = new Dictionary<(long, RowName), object>(new SameRow());
            for (int i = old.FirstAt(from); i < old.ByTs.Count; i++)
                foreach (var (name, value) in old.ByTs.GetValueAtIndex(i)) before[(old.ByTs.GetKeyAtIndex(i), name)] = value;
            int different = 0;
            for (int i = fresh.FirstAt(from); i < fresh.ByTs.Count; i++)
                foreach (var (name, value) in fresh.ByTs.GetValueAtIndex(i))
                    if (!before.Remove((fresh.ByTs.GetKeyAtIndex(i), name), out object? had) || !SameValue(had, value)) different++;
            return different + before.Count;
        }

        private static bool SameValue(object a, object b)
            => a is byte[] x && b is byte[] y ? x.AsSpan().SequenceEqual(y) : a.Equals(b);

        private sealed class SameRow : IEqualityComparer<(long Ts, RowName Name)>
        {
            public bool Equals((long Ts, RowName Name) a, (long Ts, RowName Name) b) => a.Ts == b.Ts && a.Name.CompareTo(b.Name) == 0;
            public int GetHashCode((long Ts, RowName Name) row)
                => HashCode.Combine(row.Ts, row.Name.Service, row.Name.Lane, row.Name.Router, row.Name.Provider, row.Name.Model, row.Name.Kind, row.Name.Id);
        }

        private void Say(string message)
        {
            try { Log(message); } catch { }
        }
    }
}
