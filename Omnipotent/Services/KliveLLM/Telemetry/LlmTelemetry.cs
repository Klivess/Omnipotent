using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using System.Threading.Channels;

namespace Omnipotent.Services.KliveLLM.Telemetry
{
    public sealed class LlmTelemetryOptions
    {
        public int CallRetentionDays { get; set; } = 90;
        public int MinuteRetentionDays { get; set; } = 14;
        public int HourRetentionDays { get; set; } = 400;
        /// <summary>0 keeps daily rows forever.</summary>
        public int DayRetentionDays { get; set; } = 0;
        public int RouterMinuteRetentionDays { get; set; } = 14;
        public int RouterHourRetentionDays { get; set; } = 400;
        public int SubjectRetentionDays { get; set; } = 400;
        public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(2);
        public int Capacity { get; set; } = 50_000;
        public int RecentCalls { get; set; } = 500;
        /// <summary>Calls held in memory while the database will not take them; the rest wait in the spool file.</summary>
        public int HeldCalls { get; set; } = 20_000;
    }

    /// <summary>
    /// The KliveLLM ledger: every model call, kept as a numbers-only row plus minute, hour and day
    /// aggregates, per-subject day aggregates and router health.
    ///
    /// The request path counts the call towards its budgets, pays one bounded-channel write and never waits:
    /// a single writer task turns records into rows, updates the open aggregates in memory and writes everything it changed
    /// in one transaction every couple of seconds. A full channel drops the record and counts the drop
    /// rather than block a model call. Calls the database would not take are kept, in a file beside it too,
    /// until it does, so neither a fault nor a restart during one loses them or the budgets built on them.
    /// </summary>
    public sealed class LlmTelemetry : IAsyncDisposable
    {
        private readonly LlmTelemetryOptions options;
        private readonly Func<LlmPriceBook?> prices;
        private readonly Action<string> log;
        private readonly Channel<LlmCallRecord> channel;
        private readonly ConcurrentDictionary<long, LlmCallTrace> inFlight = new();
        private readonly ConcurrentQueue<(long Ts, string Kind, string Title, string? Detail)> pendingMarks = new();
        private readonly ConcurrentDictionary<string, UsageCounter> usage = new(StringComparer.OrdinalIgnoreCase);
        private readonly object recentLock = new();
        private readonly LinkedList<LlmCallRecord> recent = new();
        private readonly CancellationTokenSource stop = new();

        // Owned by the writer task.
        private readonly Dictionary<LlmAggKey, LlmAggregate> buckets = new();
        private readonly HashSet<LlmAggKey> dirty = new();
        private readonly Dictionary<LlmSubjectKey, LlmAggregate> subjects = new();
        private readonly HashSet<LlmSubjectKey> dirtySubjects = new();
        /// <summary>Counted towards health, not yet in the aggregates.</summary>
        private readonly Queue<LlmCallRecord> unapplied = new();
        /// <summary>In the (dirty) aggregates, not yet written.</summary>
        private readonly List<LlmCallRecord> unwritten = new();
        private readonly List<(string Table, long Ts, string Router, string Json)> unwrittenRouters = new();
        private readonly HashSet<long> spooled = new();
        /// <summary>In the spool only: above <see cref="LlmTelemetryOptions.HeldCalls"/> they are not kept in memory.</summary>
        private readonly HashSet<long> onDisk = new();
        private List<LlmCallRecord> recovered = new();
        private bool spoolInUse;
        /// <summary>False when the last run's file could not be read: it is then left as it is for the next start.</summary>
        private bool spoolReadable = true;

        private volatile int backlog;
        private volatile bool closing;

        private Task? writer;
        private Task? derived;
        private Task? recentRows;
        private long nextId;
        private long enqueued;
        private long processed;
        private long dropped;
        private long written;
        private long writeFailures;
        private DateTime lastErrorLogUtc = DateTime.MinValue;
        private DateTime lastMaintenanceUtc = DateTime.MinValue;
        private DateTime lastOptimizeUtc = DateTime.MinValue;

        public LlmTelemetry(LlmTelemetryDb db, LlmTelemetryOptions? options = null, Func<LlmPriceBook?>? prices = null,
            LlmContentStore? content = null, Action<string>? log = null)
        {
            Db = db;
            this.options = options ?? new LlmTelemetryOptions();
            this.prices = prices ?? (() => null);
            Content = content;
            this.log = log ?? (_ => { });
            Db.Recent.Log = this.log;
            Db.Recent.Stopping = stop.Token;
            channel = Channel.CreateBounded<LlmCallRecord>(new BoundedChannelOptions(Math.Max(100, this.options.Capacity))
            {
                SingleReader = true,
                SingleWriter = false,
                // TryWrite then says no when the channel is full; DropWrite says yes and discards the call.
                FullMode = BoundedChannelFullMode.Wait,
            });
        }

        public LlmTelemetryDb Db { get; }
        /// <summary>When after the start the recent summary rows are read into memory, if no page asked for them sooner.</summary>
        internal TimeSpan RecentLoadDelay { get; init; } = TimeSpan.FromMinutes(2);
        /// <summary>When after the start missing indexes are built. KliveLLM waits until the other services have loaded.</summary>
        internal TimeSpan IndexBuildDelay { get; init; } = TimeSpan.Zero;
        /// <summary>A router's billing as configured now; set by KliveLLM.</summary>
        public Func<string, LlmBilling?>? BillingOf { get; set; }
        public LlmRouterHealth Health { get; } = new();
        public LlmContentStore? Content { get; }
        public LlmTelemetryOptions Options => options;
        public DateTime StartedUtc { get; private set; }
        public long FirstLiveMs { get; private set; }
        public bool Running => writer is { IsCompleted: false };
        /// <summary>Calls the database has not taken yet; zero unless a write failed.</summary>
        public int Backlog => backlog;
        /// <summary>What a budget counts a token at when its router reports no cost and its model has no price.
        /// Used for budgets only: the ledger's own figures keep such tokens apart as unpriced.</summary>
        public LlmPriceEntry AssumedPrice { get; set; } = new() { InputPerMTok = 3, OutputPerMTok = 15 };

        public void Start()
        {
            Db.Migrate();
            ReadSpool();
            long lastId = Math.Max(Db.MaxCallId(), recovered.Count > 0 ? recovered.Max(r => r.Id) : 0);
            Interlocked.Exchange(ref nextId, Math.Max(lastId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 10));
            StartedUtc = DateTime.UtcNow;
            string? first = Db.GetMeta("first_live_ms");
            if (first == null || !long.TryParse(first, out long firstMs))
            {
                firstMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Db.SetMeta("first_live_ms", firstMs.ToString());
            }
            FirstLiveMs = firstMs;
            try { LoadUsageTotals(); } catch (Exception ex) { log($"KliveLLM ledger: budget totals could not be loaded ({ex.Message}); they start from zero."); }
            foreach (var record in recovered) CountUsage(record);
            AddMark("restart", "Omnipotent started", null);
            // Before the writer's first write, which would hide what an older build wrote.
            bool fill = false;
            try { fill = !Db.CheckRouterHours(); }
            catch (Exception ex) { log($"KliveLLM ledger: router_hours could not be checked ({ex.Message}); router uptime is read from the full hours."); }
            writer = Task.Run(WriteLoopAsync);
            derived = Task.Run(() => BuildDerivedAsync(fill));
            recentRows = Task.Run(KeepRecentRowsAsync);
        }

        /// <summary>Loads <see cref="LlmTelemetryDb.Recent"/> once the start is over, and every hour what is missing from it or a day old.</summary>
        private async Task KeepRecentRowsAsync()
        {
            try
            {
                await Task.Delay(RecentLoadDelay, stop.Token).ConfigureAwait(false);
                while (true)
                {
                    Db.Recent.LoadMissingOrOld(stop.Token);
                    await Task.Delay(TimeSpan.FromHours(1), stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
            catch (Exception ex) { log($"KliveLLM ledger: the recent rows are no longer refreshed in memory ({ex.Message})."); Db.Recent.Enabled = false; }
        }

        /// <summary>Builds what only makes reads faster, beside the running writer. Reads go the slower way until it
        /// is there, and when it fails, until a later start.</summary>
        private async Task BuildDerivedAsync(bool fillRouterHours)
        {
            var took = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                if (fillRouterHours)
                {
                    Db.FillRouterHours(stop.Token);
                    log($"KliveLLM ledger: router_hours was filled in {took.ElapsedMilliseconds:N0} ms.");
                }
            }
            catch (Exception) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex) { log($"KliveLLM ledger: router_hours could not be filled ({ex.Message}); router uptime is read from the full hours."); }
            // Recording goes on meanwhile: calls queue in memory while a build holds the write lock. A stop interrupts it.
            try
            {
                var wait = IndexBuildDelay - took.Elapsed;
                if (wait > TimeSpan.Zero) await Task.Delay(wait, stop.Token).ConfigureAwait(false);
                foreach (var (index, held, error) in Db.BuildCallIndexes(TimeSpan.FromSeconds(20), stop.Token, skipFailed: true, log))
                    log(error == null ? $"KliveLLM ledger: {index} was built; writes waited {held.TotalMilliseconds:N0} ms."
                        : $"KliveLLM ledger: {index} could not be built ({error}); writes waited {held.TotalMilliseconds:N0} ms, and the lists it is for walk the whole window until a later start.");
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
            catch (Exception ex) { log($"KliveLLM ledger: the indexes for a lane's and the failed calls could not be built ({ex.Message}); those lists walk the whole window until a later start."); }
        }

        // ── the request path ──

        public long NewId() => Interlocked.Increment(ref nextId);

        public LlmCallTrace Begin(LlmCaller caller, string kind)
        {
            var trace = new LlmCallTrace(NewId(), caller, kind);
            inFlight[trace.Id] = trace;
            return trace;
        }

        public void End(LlmCallTrace trace, LlmCallRecord record)
        {
            // Once the ledger is closing, a call that is no longer listed has been recorded by DisposeAsync.
            if (!inFlight.TryRemove(trace.Id, out _) && closing) return;
            Enqueue(record);
        }

        public void Abandon(LlmCallTrace trace) => inFlight.TryRemove(trace.Id, out _);

        public void Enqueue(LlmCallRecord record)
        {
            if (record.Id == 0) record.Id = NewId();
            // Here and not in the writer: a budget must hold however far behind the database is.
            CountUsage(record);
            if (!record.Has(LlmCallFlags.Imported)) AddRecent(record);
            if (channel.Writer.TryWrite(record)) Interlocked.Increment(ref enqueued);
            else Interlocked.Increment(ref dropped);
        }

        public void AddMark(string kind, string title, string? detail)
            => pendingMarks.Enqueue((DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), kind, title, detail));

        public IReadOnlyList<LlmCallTrace> InFlight() => inFlight.Values.OrderBy(t => t.StartedUtc).ToList();

        public IReadOnlyList<LlmCallRecord> Recent(int limit = 100)
        {
            lock (recentLock) return recent.Take(Math.Clamp(limit, 1, options.RecentCalls)).ToList();
        }

        private void AddRecent(LlmCallRecord record)
        {
            lock (recentLock)
            {
                recent.AddFirst(record);
                while (recent.Count > options.RecentCalls) recent.RemoveLast();
            }
        }

        /// <summary>What a service ("Demiurge") or lane ("Demiurge/commander") has spent today and this month.</summary>
        public LlmUsageSnapshot Usage(string key)
            => usage.TryGetValue(key, out var counter) ? counter.Snapshot(DateTime.UtcNow, prices(), AssumedPrice) : LlmUsageSnapshot.Zero;

        public object Stats() => new
        {
            running = Running,
            queued = channel.Reader.Count,
            inFlight = inFlight.Count,
            enqueued = Interlocked.Read(ref enqueued),
            written = Interlocked.Read(ref written),
            dropped = Interlocked.Read(ref dropped),
            writeFailures = Interlocked.Read(ref writeFailures),
            unwritten = backlog,
            dbBytes = Db.FileBytes,
            contentBytes = Content?.FileBytes ?? 0,
            startedUtc = StartedUtc,
            firstLiveMs = FirstLiveMs,
        };

        /// <summary>Waits until everything enqueued before the call has been written (tests, shutdown).</summary>
        public async Task FlushAsync(TimeSpan? timeout = null)
        {
            long target = Interlocked.Read(ref enqueued);
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
            while (Interlocked.Read(ref processed) < target && DateTime.UtcNow < deadline && Running)
                await Task.Delay(20).ConfigureAwait(false);
            // One more pass so aggregates of the last batch are on disk too.
            await Task.Delay(options.FlushInterval < TimeSpan.FromMilliseconds(50) ? options.FlushInterval : TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
        }

        // ── the writer ──

        private async Task WriteLoopAsync()
        {
            var reader = channel.Reader;
            var batch = new List<LlmCallRecord>(1024);
            // What the last run could not write goes in first.
            Process(recovered);
            recovered = new();
            while (!stop.IsCancellationRequested)
            {
                bool ok = false;
                try
                {
                    using (var wait = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
                    {
                        wait.CancelAfter(options.FlushInterval);
                        try { await reader.WaitToReadAsync(wait.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
                    }
                    batch.Clear();
                    while (batch.Count < 2000 && reader.TryRead(out var record)) batch.Add(record);
                    ok = Process(batch);
                    Interlocked.Add(ref processed, batch.Count);
                    Maintain();
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
                catch (Exception ex) { LogRateLimited($"KliveLLM ledger writer error: {ex.Message}"); }
                if (!ok) try { await Task.Delay(1000, stop.Token).ConfigureAwait(false); } catch { }
            }
            // Drain what is left so a clean shutdown loses nothing.
            batch.Clear();
            while (reader.TryRead(out var record)) batch.Add(record);
            bool more = Process(batch);
            batch.Clear();
            while (more && backlog > 0) more = Process(batch);
        }

        /// <summary>
        /// Takes new calls in and writes what is outstanding. False when the database would not be read or
        /// written: every call not written yet is then saved in the spool for a later pass.
        /// </summary>
        private bool Process(List<LlmCallRecord> records)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var write = new LlmTelemetryDb.Batch();
            foreach (var record in records) unapplied.Enqueue(record);
            try
            {
                foreach (var record in records)
                {
                    if (!record.Has(LlmCallFlags.Imported)) Health.NoteAttempts(record);
                    if (record.Has(LlmCallFlags.ContentKept) && Content != null)
                    {
                        try { Content.Write(record); }
                        catch (Exception ex) { LogRateLimited($"KliveLLM kept text could not be written: {ex.Message}"); }
                    }
                }

                while (unwritten.Count < Held && unapplied.TryPeek(out var record))
                {
                    try { Apply(record, now); }
                    // Not the database but this row's stored aggregate: waiting would hold up every later call.
                    catch (Exception ex) when (ex is not SqliteException) { LogRateLimited($"KliveLLM ledger: call {record.Id} could not be added to its totals ({ex.Message}); its row is kept."); }
                    unapplied.Dequeue();
                    unwritten.Add(record);
                }

                unwrittenRouters.AddRange(Health.Roll(now, (ts, router) => Db.ReadRouterRow("router_1h", ts, router)));
                write.Calls.AddRange(unwritten);
                write.Routers.AddRange(unwrittenRouters);
                while (pendingMarks.TryDequeue(out var mark)) write.Marks.Add(mark);
                foreach (var key in dirty) write.Aggregates.Add((key, buckets[key]));
                foreach (var key in dirtySubjects) write.Subjects.Add((key, subjects[key]));
                Db.Write(write);

                Interlocked.Add(ref written, write.Calls.Count);
                unwritten.Clear();
                unwrittenRouters.Clear();
                dirty.Clear();
                dirtySubjects.Clear();
                bool ok = true;
                if (unapplied.Count == 0)
                {
                    if (onDisk.Count == 0) ClearSpool();
                    else ok = Reload();
                }
                backlog = unapplied.Count + onDisk.Count;
                Evict(now);
                return ok;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref writeFailures);
                foreach (var mark in write.Marks) pendingMarks.Enqueue(mark);
                if (unwrittenRouters.Count > 10_000) unwrittenRouters.RemoveRange(0, unwrittenRouters.Count - 10_000);
                Spool();
                Shed();
                backlog = unapplied.Count + unwritten.Count + onDisk.Count;
                LogRateLimited($"KliveLLM ledger write failed ({ex.Message}); {backlog} calls kept for the next attempt.");
                return false;
            }
        }

        // ── calls the database would not take ──

        private string SpoolPath => Db.Path + ".unwritten.jsonl";
        private int Held => Math.Max(1, options.HeldCalls);

        /// <summary>Adds the outstanding calls to the spool, which a killed process leaves for its next start.</summary>
        private void Spool()
        {
            try
            {
                var add = unwritten.Concat(unapplied).Where(r => !spooled.Contains(r.Id)).ToList();
                if (add.Count == 0) return;
                spoolInUse = true;
                // The leading new line ends any line that an earlier failure cut short.
                File.AppendAllText(SpoolPath, Environment.NewLine + string.Concat(add.Select(r =>
                    JsonConvert.SerializeObject(r, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }) + Environment.NewLine)));
                foreach (var record in add) spooled.Add(record.Id);
            }
            catch (Exception ex) { LogRateLimited($"KliveLLM ledger: calls waiting to be written could not be saved to a file either ({ex.Message})."); }
        }

        /// <summary>Keeps memory bounded during a long fault: calls that are safe in the spool are let go of. Only
        /// when the spool could not be written either (a full disk) are calls dropped, and counted as dropped.</summary>
        private void Shed()
        {
            while (unapplied.Count > 0 && unapplied.Count + unwritten.Count > Held)
            {
                long id = unapplied.Peek().Id;
                if (spooled.Contains(id)) onDisk.Add(id);
                else if (unapplied.Count + unwritten.Count > Held + options.Capacity) Interlocked.Increment(ref dropped);
                else break;
                unapplied.Dequeue();
            }
        }

        /// <summary>Takes the next calls that wait only in the spool back into memory.</summary>
        private bool Reload()
        {
            try
            {
                foreach (var record in SpooledCalls())
                {
                    if (onDisk.Remove(record.Id)) unapplied.Enqueue(record);
                    if (unapplied.Count >= Held || onDisk.Count == 0) return true;
                }
                Interlocked.Add(ref dropped, onDisk.Count);
                log($"KliveLLM ledger: {onDisk.Count:N0} calls waiting in {Path.GetFileName(SpoolPath)} are no longer in it.");
                onDisk.Clear();
                return true;
            }
            catch (Exception ex)
            {
                LogRateLimited($"KliveLLM ledger: calls waiting in {Path.GetFileName(SpoolPath)} could not be read back yet ({ex.Message}).");
                return false;
            }
        }

        private IEnumerable<LlmCallRecord> SpooledCalls()
        {
            if (!File.Exists(SpoolPath)) yield break;
            foreach (string line in File.ReadLines(SpoolPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                LlmCallRecord? record = null;
                try { record = JsonConvert.DeserializeObject<LlmCallRecord>(line); }
                catch (JsonException) { /* a line the process was killed in the middle of */ }
                if (record is { Id: not 0 }) yield return record;
            }
        }

        private void ClearSpool()
        {
            if (!spoolInUse || !spoolReadable) return;
            try
            {
                File.Delete(SpoolPath);
                spooled.Clear();
                spoolInUse = false;
            }
            // Harmless: a start skips the calls in it that were written after all.
            catch (Exception ex) { LogRateLimited($"KliveLLM ledger: {Path.GetFileName(SpoolPath)} could not be removed ({ex.Message})."); }
        }

        private void ReadSpool()
        {
            try
            {
                if (!File.Exists(SpoolPath)) return;
                spoolInUse = true;
                var calls = new Dictionary<long, LlmCallRecord>();
                foreach (var record in SpooledCalls()) calls[record.Id] = record;
                var writtenAlready = Db.WrittenIds(calls.Keys);
                recovered = calls.Values.Where(r => !writtenAlready.Contains(r.Id)).ToList();
                foreach (var record in recovered) spooled.Add(record.Id);
                if (recovered.Count > 0) log($"KliveLLM ledger: {recovered.Count:N0} calls the last run could not write were recovered.");
            }
            catch (Exception ex)
            {
                spoolReadable = false;
                log($"KliveLLM ledger: the calls the last run could not write could not be read ({ex.Message}); they are left for the next start.");
            }
        }

        /// <summary>Prices a call and counts it towards its service's and lane's budgets.</summary>
        private void CountUsage(LlmCallRecord record)
        {
            record.EstimatedCostUsd ??= LlmCosting.CallCost(record, prices());
            var at = record.EndedMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(record.EndedMs).UtcDateTime : DateTime.UtcNow;
            double? cost = record.EstimatedCostUsd ?? record.CostUsd;
            var tokens = (record.PromptTokens, record.CachedTokens, record.CacheWriteTokens, record.CompletionTokens);
            foreach (string key in new[] { record.Service, record.Service + "/" + record.Lane })
            {
                var counter = usage.GetOrAdd(key, _ => new UsageCounter());
                counter.Add(at, cost ?? 0, record.PromptTokens + record.CompletionTokens);
                if (cost == null) counter.AddUnpriced(at, record.Router ?? "", record.Model, tokens);
            }
        }

        /// <summary>Adds a call to its aggregates: to all of them, or (when one cannot be read) to none.</summary>
        private void Apply(LlmCallRecord record, long now)
        {
            long ended = record.EndedMs > 0 ? record.EndedMs : now;
            string provider = record.Provider ?? "";
            string model = record.Model;
            var targets = new List<(LlmAggKey Key, LlmAggregate Agg)>(3);
            foreach (var tier in LlmTiers.All)
            {
                if (tier == LlmTier.M1 && ended < now - options.MinuteRetentionDays * 86_400_000L) continue;
                if (tier == LlmTier.H1 && ended < now - options.HourRetentionDays * 86_400_000L) continue;
                var key = new LlmAggKey(tier, LlmTiers.Align(ended, tier), record.Service, record.Lane, record.Router ?? "", provider, model, record.Kind);
                targets.Add((key, Bucket(key)));
            }
            if (!string.IsNullOrWhiteSpace(record.Subject))
            {
                var key = new LlmSubjectKey(LlmTiers.Align(ended, LlmTier.D1), record.Service, record.Lane, record.Subject!);
                if (!subjects.TryGetValue(key, out var agg))
                {
                    agg = Db.ReadSubject(key) ?? new LlmAggregate();
                    subjects[key] = agg;
                }
                agg.Add(record);
                dirtySubjects.Add(key);
            }
            foreach (var (key, agg) in targets)
            {
                agg.Add(record);
                dirty.Add(key);
            }
        }

        private LlmAggregate Bucket(LlmAggKey key)
        {
            if (buckets.TryGetValue(key, out var agg)) return agg;
            agg = Db.ReadAggregate(key) ?? new LlmAggregate();
            buckets[key] = agg;
            return agg;
        }

        private void Evict(long now)
        {
            if (buckets.Count < 2000 && subjects.Count < 2000) return;
            long minuteKeep = now - 3 * 3_600_000L, hourKeep = now - 50 * 3_600_000L, dayKeep = now - 3 * 86_400_000L;
            foreach (var key in buckets.Keys.ToList())
            {
                long keep = key.Tier switch { LlmTier.M1 => minuteKeep, LlmTier.H1 => hourKeep, _ => dayKeep };
                if (key.Ts < keep && !dirty.Contains(key)) buckets.Remove(key);
            }
            foreach (var key in subjects.Keys.ToList())
                if (key.Ts < dayKeep && !dirtySubjects.Contains(key)) subjects.Remove(key);
        }

        private void LoadUsageTotals()
        {
            var now = DateTime.UtcNow;
            var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            long from = new DateTimeOffset(monthStart).ToUnixTimeMilliseconds();
            long today = LlmTiers.Align(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), LlmTier.D1);
            var book = prices();
            // Budgets decide whether calls run: only what is stored counts.
            foreach (var row in Db.ReadAggregatesFromFile(LlmTier.D1, from, today + 86_400_000))
            {
                // Billing is not a dimension; the router's current billing decides what its rows cost.
                var billing = BillingOf?.Invoke(row.Router)
                    ?? (row.Router is LlmRouterIds.AIRouter or LlmRouterIds.OpenRouterFree or LlmRouterIds.Local ? LlmBilling.Flat : LlmBilling.PerToken);
                var (cost, _, unpriced) = LlmCosting.Price(row.Agg, row.Router, row.Model, billing, book);
                long tokens = row.Agg.TotalTokens;
                var at = DateTimeOffset.FromUnixTimeMilliseconds(row.Ts).UtcDateTime;
                foreach (string key in new[] { row.Service, row.Service + "/" + row.Lane })
                {
                    var counter = usage.GetOrAdd(key, _ => new UsageCounter());
                    counter.Add(at, cost, tokens);
                    if (unpriced > 0 && billing == LlmBilling.PerToken) counter.AddUnpriced(at, row.Router, row.Model, LlmCosting.Unreported(row.Agg));
                }
            }
        }

        // ── retention ──

        private void Maintain()
        {
            var now = DateTime.UtcNow;
            if (now - lastMaintenanceUtc < TimeSpan.FromHours(1)) return;
            lastMaintenanceUtc = now;
            long ms = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long Days(int d) => ms - d * 86_400_000L;
            try
            {
                int removed = 0;
                if (options.CallRetentionDays > 0) removed += Db.Prune("calls", "ended_ms", Days(options.CallRetentionDays));
                if (options.MinuteRetentionDays > 0) removed += Db.Prune("agg_1m", "ts", Days(options.MinuteRetentionDays));
                if (options.HourRetentionDays > 0) removed += Db.Prune("agg_1h", "ts", Days(options.HourRetentionDays));
                if (options.DayRetentionDays > 0) removed += Db.Prune("agg_1d", "ts", Days(options.DayRetentionDays));
                if (options.RouterMinuteRetentionDays > 0) removed += Db.Prune("router_1m", "ts", Days(options.RouterMinuteRetentionDays));
                if (options.RouterHourRetentionDays > 0) removed += Db.Prune("router_1h", "ts", Days(options.RouterHourRetentionDays));
                if (options.SubjectRetentionDays > 0) removed += Db.Prune("subject_1d", "ts", Days(options.SubjectRetentionDays));
                removed += Db.Prune("marks", "ts", Days(400));
                Content?.Prune();
                if (now - lastOptimizeUtc > TimeSpan.FromHours(24) || removed > 50_000)
                {
                    lastOptimizeUtc = now;
                    Db.Optimize();
                }
            }
            catch (Exception ex) { LogRateLimited($"KliveLLM ledger maintenance failed: {ex.Message}"); }
        }

        private void LogRateLimited(string message)
        {
            if (DateTime.UtcNow - lastErrorLogUtc < TimeSpan.FromMinutes(5)) return;
            lastErrorLogUtc = DateTime.UtcNow;
            try { log(message); } catch { }
        }

        /// <summary>For the end of the process only: records the calls still running as cancelled and writes
        /// everything outstanding. Safe to call twice.</summary>
        public async ValueTask DisposeAsync()
        {
            closing = true;
            foreach (var trace in inFlight.Values)
            {
                if (!inFlight.TryRemove(trace.Id, out _)) continue;
                var record = trace.Finish(LlmOutcome.Cancelled, trace.LastResponse);
                record.Error = "Omnipotent stopped before this call ended.";
                // No usage has come for it: what was sent and streamed so far is the best there is.
                if (trace.State is LlmCallState.AwaitingProvider or LlmCallState.Reasoning or LlmCallState.Streaming && trace.LastResponse == null)
                {
                    record.PromptTokens = trace.EstimatedPromptTokens;
                    record.CompletionTokens = trace.StreamedChars / 4;
                    record.Flags |= LlmCallFlags.Estimated;
                }
                Enqueue(record);
            }
            channel.Writer.TryComplete();
            stop.Cancel();
            if (writer != null)
            {
                try { await writer.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); } catch { }
            }
            if (derived != null)
            {
                try { await derived.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            }
            if (recentRows != null)
            {
                try { await recentRows.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            }
        }

        /// <summary>Today's and this month's spend and tokens for one key, rolling over at UTC midnight.</summary>
        private sealed class UsageCounter
        {
            private readonly object sync = new();
            private DateTime day;
            private DateTime month;
            private double dayCost, monthCost;
            private long dayTokens, monthTokens;
            // Kept by model, not as money, so a price added later counts them at once.
            private readonly Dictionary<(string Router, string Model), (long Prompt, long Cached, long CacheWrite, long Completion)> dayUnpriced = new(), monthUnpriced = new();

            private void Roll(DateTime nowUtc)
            {
                var d = nowUtc.Date;
                var m = new DateTime(nowUtc.Year, nowUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                if (d != day) { day = d; dayCost = 0; dayTokens = 0; dayUnpriced.Clear(); }
                if (m != month) { month = m; monthCost = 0; monthTokens = 0; monthUnpriced.Clear(); }
            }

            private (bool Today, bool ThisMonth) When(DateTime atUtc)
            {
                Roll(DateTime.UtcNow);
                return (atUtc.Date == day, atUtc.Year == month.Year && atUtc.Month == month.Month);
            }

            public void Add(DateTime atUtc, double cost, long tokens)
            {
                lock (sync)
                {
                    var (today, thisMonth) = When(atUtc);
                    if (today) { dayCost += cost; dayTokens += tokens; }
                    if (thisMonth) { monthCost += cost; monthTokens += tokens; }
                }
            }

            /// <summary>Notes which of the tokens just added have neither a reported cost nor a price.</summary>
            public void AddUnpriced(DateTime atUtc, string router, string model, (long Prompt, long Cached, long CacheWrite, long Completion) t)
            {
                if (t.Prompt + t.Completion <= 0) return;
                lock (sync)
                {
                    var (today, thisMonth) = When(atUtc);
                    foreach (var (counts, unpriced) in new[] { (today, dayUnpriced), (thisMonth, monthUnpriced) })
                    {
                        if (!counts) continue;
                        unpriced.TryGetValue((router, model), out var sum);
                        unpriced[(router, model)] = (sum.Prompt + t.Prompt, sum.Cached + t.Cached, sum.CacheWrite + t.CacheWrite, sum.Completion + t.Completion);
                    }
                }
            }

            public LlmUsageSnapshot Snapshot(DateTime nowUtc, LlmPriceBook? book, LlmPriceEntry assumed)
            {
                lock (sync)
                {
                    Roll(nowUtc);
                    var (dayPriced, dayAssumed, dayUnknown) = Price(dayUnpriced);
                    var (monthPriced, monthAssumed, monthUnknown) = Price(monthUnpriced);
                    return new LlmUsageSnapshot(dayCost + dayPriced + dayAssumed, monthCost + monthPriced + monthAssumed, dayTokens, monthTokens,
                        dayUnknown, monthUnknown, dayAssumed, monthAssumed);
                }

                (double Priced, double Assumed, long Tokens) Price(Dictionary<(string Router, string Model), (long Prompt, long Cached, long CacheWrite, long Completion)> unpriced)
                {
                    double priced = 0, guessed = 0;
                    long tokens = 0;
                    foreach (var ((router, model), t) in unpriced)
                    {
                        if (book?.Find(router, model) is { } price) { priced += price.Cost(t.Prompt, t.Cached, t.CacheWrite, t.Completion); continue; }
                        guessed += assumed.Cost(t.Prompt, t.Cached, t.CacheWrite, t.Completion);
                        tokens += t.Prompt + t.Completion;
                    }
                    return (priced, guessed, tokens);
                }
            }
        }
    }
}
