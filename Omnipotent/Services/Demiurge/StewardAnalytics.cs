using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.Demiurge;

/// <summary>
/// Read-only analytics over the Demiurge event log, budget ledger, council transcripts and
/// current agent roster. Lifetime totals come from the authoritative ledger; historical charts
/// use the per-wake/council attribution that is available in the append-only records.
/// </summary>
public sealed class StewardAnalyticsService
{
    // The overview polls once per minute and aborts its request after 12 seconds. A 30-second
    // bucket guaranteed a rebuild on every poll and could not even retain a cold build that crossed
    // a boundary. Five minutes bounds staleness while the explicit Refresh action remains exact.
    internal static readonly TimeSpan SnapshotTtl = TimeSpan.FromMinutes(5);

    private readonly StewardStore stewards;
    private readonly StewardBudgetLedger budgets;
    private readonly StewardEventLogStore events;
    private readonly StewardSubAgentManager agents;
    private readonly StewardCouncilStore councils;
    private readonly StewardTokenUsageStore? tokenUsage;
    private readonly Action<string> log;
    private readonly ConcurrentDictionary<string, CachedStewardSnapshot> cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> backgroundBuilds = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim backgroundBuildSlots = new(Math.Max(1, Math.Min(4, Environment.ProcessorCount)));
    // Fixed lock striping coalesces cold fills without retaining one lock forever for every
    // steward/range/date combination the process has ever seen.
    private readonly object[] cacheLocks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();

    private sealed record CachedStewardSnapshot(
        double TokenBudgetUsd,
        StewardStatus Status,
        StewardAnalyticsSnapshot Snapshot);

    public StewardAnalyticsService(
        StewardStore stewards,
        StewardBudgetLedger budgets,
        StewardEventLogStore events,
        StewardSubAgentManager agents,
        StewardCouncilStore councils,
        StewardTokenUsageStore? tokenUsage = null,
        Action<string>? log = null)
    {
        this.stewards = stewards;
        this.budgets = budgets;
        this.events = events;
        this.agents = agents;
        this.councils = councils;
        this.tokenUsage = tokenUsage;
        this.log = log ?? (_ => { });
    }

    public StewardAnalyticsSnapshot? GetSteward(
        string stewardID,
        string? rangeKey,
        DateTime? utcNow = null,
        bool forceRefresh = false,
        string? fromUtc = null, string? toUtc = null, string? bucket = null)
    {
        // Analytics is deliberately a five-minute snapshot. Manual refresh must bypass both the
        // internal snapshot and KliveAPI's outer response cache.
        if (forceRefresh) CacheDeps.MarkUncacheable("forced Steward analytics refresh");
        var steward = stewards.GetSteward(stewardID);
        if (steward == null) return null;

        DateTime now = (utcNow ?? DateTime.UtcNow).ToUniversalTime();
        var range = StewardAnalyticsCalculator.ResolveRange(rangeKey, steward.CreatedAt, now, fromUtc, toUtc, bucket);
        var snapshot = GetSteward(steward, range, now, forceRefresh, useWallClockCompletion: !utcNow.HasValue);
        // Anchor the outer cache after a potentially slow fill. If the build crosses a bucket
        // boundary, store-time validation still succeeds and the next request can reuse it.
        if (!forceRefresh) CacheDeps.NoteTimeBucket(SnapshotTtl);
        return snapshot;
    }

    // The roster only labels the figures; one that cannot be read must not cost the whole page.
    private List<StewardAgentRecord> RosterOrEmpty(string stewardID)
    {
        try { return agents.ListActive(stewardID); }
        catch { return new(); }
    }

    /// <summary>
    /// Returns only an already-built snapshot and schedules a cold/stale rebuild off the request
    /// thread. The Demiurge overview is an operational surface first: a multi-gigabyte JSONL history
    /// must never hold its live Steward list hostage after a process restart.
    /// </summary>
    public StewardAnalyticsSnapshot? GetCachedStewardOrQueue(
        string stewardID,
        string? rangeKey,
        DateTime utcNow,
        out bool building)
    {
        var steward = stewards.GetSteward(stewardID);
        if (steward == null)
        {
            building = false;
            return null;
        }

        DateTime now = utcNow.ToUniversalTime();
        var range = StewardAnalyticsCalculator.ResolveRange(rangeKey, steward.CreatedAt, now);
        string cacheKey = SnapshotCacheKey(stewardID, range);
        if (TryGetFresh(cacheKey, steward, now, out var cached))
        {
            building = false;
            return cached.Snapshot;
        }

        building = true;
        QueueBuild(cacheKey, steward, range, now);
        return null;
    }

    private void QueueBuild(string cacheKey, Steward steward, AnalyticsRange range, DateTime now)
    {
        if (!backgroundBuilds.TryAdd(cacheKey, 0)) return;

        // Do not flow KliveAPI's ambient response-cache dependency scope into work which outlives
        // the response that queued it. That would mutate a sealed request scope from another thread.
        var work = Omnipotent.Service_Manager.WorkMeter.Current;
        using (ExecutionContext.SuppressFlow())
        {
            _ = Task.Run(async () =>
            {
                Omnipotent.Service_Manager.WorkMeter.Enter(work);
                await backgroundBuildSlots.WaitAsync();
                try { GetSteward(steward, range, now, useWallClockCompletion: true); }
                catch (Exception ex)
                {
                    log($"Demiurge analytics background build failed for {steward.StewardID}: {ex.Message}");
                }
                finally
                {
                    backgroundBuildSlots.Release();
                    backgroundBuilds.TryRemove(cacheKey, out _);
                }
            });
        }
    }

    internal StewardAnalyticsSnapshot GetSteward(
        Steward steward,
        AnalyticsRange range,
        DateTime now,
        bool forceRefresh = false,
        bool useWallClockCompletion = true)
    {
        string stewardID = steward.StewardID;
        string cacheKey = SnapshotCacheKey(stewardID, range);

        // 'now' can be minutes old here (a wait for a build slot, a fleet report working through its
        // Stewards). A snapshot finished since then is stamped after it and answers the question; asking
        // only for "not after now" made every such caller scan the whole log again.
        DateTime? builtSince = useWallClockCompletion ? now : null;
        if (!forceRefresh && TryGetFresh(cacheKey, steward, now, out var cached, builtSince))
            return cached.Snapshot;

        // KliveAPI does not coalesce concurrent cache misses. Serialise a cold rebuild per
        // steward/range so the analytics page and dashboard cannot scan the same JSONL files twice.
        lock (CacheLock(cacheKey))
        {
            if (!forceRefresh && TryGetFresh(cacheKey, steward, now, out cached, builtSince))
                return cached.Snapshot;

            var ledger = budgets.GetLedger(stewardID);
            DateTime? usageCutoverUtc = tokenUsage?.GetCutoverUtc(stewardID);
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var snapshot = StewardAnalyticsCalculator.BuildSteward(
                steward,
                ledger,
                // Lifecycle reconstruction needs the status immediately before the selected range.
                // The log hands over the range's events plus the earlier transitions, without reading
                // the history in between.
                events.EnumerateForAnalytics(stewardID, range.FromUtc, range.ToUtc),
                RosterOrEmpty(stewardID),
                councils.ListForAnalytics(stewardID),
                range,
                now,
                tokenUsage?.EnumerateRange(stewardID, range.FromUtc, range.ToUtc),
                usageCutoverUtc);
            stopwatch.Stop();
            snapshot.BuildDurationMs = stopwatch.ElapsedMilliseconds;
            if (useWallClockCompletion) snapshot.GeneratedAt = DateTime.UtcNow;

            cache[cacheKey] = new CachedStewardSnapshot(
                steward.TokenBudgetUsd, steward.Status, snapshot);
            TrimCache(now);
            return snapshot;
        }
    }

    public PortfolioAnalyticsSnapshot GetPortfolio(
        string? rangeKey,
        DateTime? utcNow = null,
        bool forceRefresh = false,
        string? fromUtc = null, string? toUtc = null, string? bucket = null)
    {
        if (forceRefresh) CacheDeps.MarkUncacheable("forced portfolio analytics refresh");
        DateTime now = (utcNow ?? DateTime.UtcNow).ToUniversalTime();
        var allStewards = stewards.ListStewards();
        DateTime earliest = allStewards.Count == 0
            ? now.Date
            : allStewards.Min(p => p.CreatedAt).ToUniversalTime();
        var range = StewardAnalyticsCalculator.ResolveRange(rangeKey, earliest, now, fromUtc, toUtc, bucket);

        // Warm-path shortcut: a portfolio built moments ago for the SAME quantized question answers
        // instantly. Without this, every request re-walked every Steward (each potentially waiting on
        // its rebuild lock) even though fresh per-steward snapshots already existed -
        // /demiurge/analytics/all measured 12.8s on a warm repeat, always answering 202 pending.
        // Same TTL semantics as the per-steward cache (SnapshotTimeBucket), keyed by the question.
        string portfolioKey = (rangeKey ?? "") + "|" + (fromUtc ?? "") + "|" + (toUtc ?? "") + "|" + (bucket ?? "");
        if (!forceRefresh
            && portfolioCache.TryGetValue(portfolioKey, out var freshPortfolio)
            && StewardAnalyticsService.SnapshotTimeBucket(freshPortfolio.BuiltUtc) == SnapshotTimeBucket(now))
            return freshPortfolio.Snapshot;

        // Steward logs are independent files. Bound concurrency so a cold fleet report uses the
        // machine without turning one large Steward into head-of-line blocking for every other one.
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var snapshots = new StewardAnalyticsSnapshot[allStewards.Count];
        // Bounded, not unbounded: GetSteward blocks on its per-steward cache lock while a cold
        // rebuild scans that Steward's event log, so the 4-way fan-out multiplied the slot hold
        // time by however many Stewards were mid-rebuild (measured 12.8s cold, /demiurge/analytics/all).
        // A sequential walk lets warm per-steward snapshots return in microseconds and keeps the
        // background build slot held for one Steward's rebuild at a time.
        for (int index = 0; index < allStewards.Count; index++)
            snapshots[index] = GetSteward(
                allStewards[index], range, now, forceRefresh, useWallClockCompletion: !utcNow.HasValue);
        var portfolio = StewardAnalyticsCalculator.BuildPortfolio(snapshots, range, now);
        stopwatch.Stop();
        portfolio.BuildDurationMs = stopwatch.ElapsedMilliseconds;
        if (!utcNow.HasValue) portfolio.GeneratedAt = DateTime.UtcNow;
        if (!forceRefresh) CacheDeps.NoteTimeBucket(SnapshotTtl);
        if (!forceRefresh)
            portfolioCache[portfolioKey] = (portfolio, now);
            TrimPortfolioCache();
        return portfolio;
    }

    // ───────────────────────────── reads that never wait for a cold scan ─────────────────────────────

    // Warm whole-portfolio snapshots keyed by the quantized question, TTL'd by SnapshotTimeBucket
    // exactly like the per-steward cache; trimmed to the last 16 builds.
    private readonly ConcurrentDictionary<string, (PortfolioAnalyticsSnapshot Snapshot, DateTime BuiltUtc)> portfolioCache
        = new(StringComparer.Ordinal);
    private StaleWhileRebuilding<PortfolioAnalyticsSnapshot>? portfolioReads;
    private StaleWhileRebuilding<StewardAnalyticsSnapshot>? stewardReads;
    // Page reads share the overview's bounded build slots: each distinct question used to start its
    // own unbounded full-log scan.
    private StaleWhileRebuilding<PortfolioAnalyticsSnapshot> PortfolioReads => portfolioReads ??= new(log, slots: backgroundBuildSlots);
    private StaleWhileRebuilding<StewardAnalyticsSnapshot> StewardReads => stewardReads ??= new(log, slots: backgroundBuildSlots);

    /// <summary>
    /// The fleet report for the analytics page. Live (30 d to 13 Nov 2026): 17 requests, p50 77 s,
    /// p95 732 s, 16 abandoned by the browser before an answer came, because every visit after a
    /// five-minute boundary rebuilt every Steward's snapshot from its event log on the request. Now
    /// the last report is answered at once (flagged stale while a single background build replaces
    /// it); with nothing built yet the request waits <paramref name="wait"/>, then says it is building.
    /// </summary>
    public Task<StaleWhileRebuilding<PortfolioAnalyticsSnapshot>.Read> ReadPortfolioAsync(
        string? rangeKey, bool forceRefresh, string? fromUtc, string? toUtc, string? bucket, TimeSpan wait)
        => PortfolioReads.ReadAsync($"{rangeKey}|{fromUtc}|{toUtc}|{bucket}",
            () => GetPortfolio(rangeKey, null, forceRefresh, fromUtc, toUtc, bucket), forceRefresh, wait);

    /// <summary>One Steward's report, read the same way (30 d to 13 Nov 2026: p95 183 s).</summary>
    public Task<StaleWhileRebuilding<StewardAnalyticsSnapshot>.Read> ReadStewardAsync(
        string stewardID, string? rangeKey, bool forceRefresh, string? fromUtc, string? toUtc, string? bucket, TimeSpan wait)
        => StewardReads.ReadAsync($"{stewardID}|{rangeKey}|{fromUtc}|{toUtc}|{bucket}",
            () => GetSteward(stewardID, rangeKey, null, forceRefresh, fromUtc, toUtc, bucket)
                ?? throw new ArgumentException("unknown stewardID"), forceRefresh, wait);

    internal static string SnapshotCacheKey(string stewardID, AnalyticsRange range)
        // ToUtc moves continuously and is intentionally quantized by SnapshotTtl, but FromUtc is
        // part of the question. It changes at UTC midnight for rolling windows and differs between
        // a direct Steward's all-time range and that Steward's slice inside a fleet-wide range.
        => stewardID + "|" + range.Key + "|"
            + (range.Key is "1h" or "6h" or "24h" ? SnapshotTimeBucket(range.FromUtc)
                : range.Key == "custom" ? CustomMinute(range.FromUtc) : range.FromUtc.ToUniversalTime().Ticks)
            + "|" + range.Bucket + (range.Key == "custom" ? "|" + CustomMinute(range.ToUtc) : "");

    // Custom bounds are free-form timestamps; to the minute, so seconds apart share one build.
    private static long CustomMinute(DateTime utc) => utc.ToUniversalTime().Ticks / TimeSpan.TicksPerMinute;

    private object CacheLock(string cacheKey)
    {
        uint hash = unchecked((uint)StringComparer.Ordinal.GetHashCode(cacheKey));
        return cacheLocks[(int)(hash % (uint)cacheLocks.Length)];
    }

    internal static long SnapshotTimeBucket(DateTime timestamp)
        => timestamp.ToUniversalTime().Ticks / SnapshotTtl.Ticks;

    private bool TryGetFresh(
        string cacheKey,
        Steward steward,
        DateTime now,
        out CachedStewardSnapshot cached,
        DateTime? builtSince = null)
    {
        DateTime generatedAt = cache.TryGetValue(cacheKey, out cached!)
            ? cached.Snapshot.GeneratedAt.ToUniversalTime()
            : default;
        if (cached != null
            && Math.Abs(cached.TokenBudgetUsd - steward.TokenBudgetUsd) < 0.0000001
            && cached.Status == steward.Status
            && (builtSince.HasValue && generatedAt >= builtSince.Value
                || generatedAt <= now && SnapshotTimeBucket(generatedAt) == SnapshotTimeBucket(now)))
            return true;

        cached = null!;
        return false;
    }

    private void TrimCache(DateTime now)
    {
        if (cache.Count <= 512) return;

        DateTime staleBefore = now.AddMinutes(-2);
        foreach (var entry in cache)
        {
            if (entry.Value.Snapshot.GeneratedAt < staleBefore)
                cache.TryRemove(entry.Key, out _);
        }

        int excess = cache.Count - 512;
        if (excess <= 0) return;
        foreach (string key in cache
            .OrderBy(entry => entry.Value.Snapshot.GeneratedAt)
            .Take(excess)
            .Select(entry => entry.Key))
            cache.TryRemove(key, out _);
    }
    private void TrimPortfolioCache()
    {
        if (portfolioCache.Count <= 16) return;
        int excess = portfolioCache.Count - 16;
        foreach (var entry in portfolioCache.OrderBy(pair => pair.Value.BuiltUtc).Take(excess).ToList())
            portfolioCache.TryRemove(entry.Key, out _);
    }

}

/// <summary>
/// Answers a question from the last result built for it: at once while that result is fresh (the
/// same five-minute bucket as <see cref="StewardAnalyticsService.SnapshotTtl"/>), at once but
/// flagged stale while one background build replaces it, and only for a question never answered
/// does a request wait, for a bounded time, before being told the result is still building.
/// </summary>
public sealed class StaleWhileRebuilding<T> where T : class
{
    public readonly record struct Read(T? Value, bool Stale, bool Building, DateTime? BuiltUtc);

    private readonly ConcurrentDictionary<string, (T Value, DateTime BuiltUtc)> last = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<T>>> builds = new(StringComparer.Ordinal);
    private readonly Action<string> log;
    private readonly Func<DateTime> clock;
    private readonly int keep;
    private readonly SemaphoreSlim? slots;

    /// <param name="slots">Bounds how many builds run at once; a build waits for a slot before it starts.</param>
    public StaleWhileRebuilding(Action<string> log, Func<DateTime>? clock = null, int keep = 64, SemaphoreSlim? slots = null)
    {
        this.log = log;
        this.clock = clock ?? (() => DateTime.UtcNow);
        this.keep = keep;
        this.slots = slots;
    }

    /// <summary>Builds running now (tests, diagnostics).</summary>
    internal int Running => builds.Count;

    public async Task<Read> ReadAsync(string question, Func<T> build, bool force, TimeSpan wait)
    {
        DateTime now = clock();
        bool known = last.TryGetValue(question, out var previous);
        if (known && !force && StewardAnalyticsService.SnapshotTimeBucket(previous.BuiltUtc) == StewardAnalyticsService.SnapshotTimeBucket(now))
            return new Read(previous.Value, false, false, previous.BuiltUtc);

        Task<T> running = Start(question, build);
        if (known) return new Read(previous.Value, true, true, previous.BuiltUtc);

        if (await Task.WhenAny(running, Task.Delay(wait)) != running) return new Read(null, false, true, null);
        T value = await running; // a failed first build surfaces to this caller; the next one tries again
        return new Read(value, false, false, last.TryGetValue(question, out var built) ? built.BuiltUtc : now);
    }

    private Task<T> Start(string question, Func<T> build)
        => builds.GetOrAdd(question, q => new Lazy<Task<T>>(() =>
        {
            // Nothing ambient (request trace, response-cache scope) may follow the build past the response.
            var work = Omnipotent.Service_Manager.WorkMeter.Current;
            using (ExecutionContext.SuppressFlow())
            {
                return Task.Run(async () =>
                {
                    Omnipotent.Service_Manager.WorkMeter.Enter(work);
                    bool holdsSlot = false;
                    try
                    {
                        if (slots != null)
                        {
                            await slots.WaitAsync();
                            holdsSlot = true;
                        }
                        T value = build();
                        last[q] = (value, clock());
                        Trim();
                        return value;
                    }
                    catch (Exception ex)
                    {
                        log($"Demiurge analytics build failed for {q}: {ex.Message}");
                        throw;
                    }
                    finally
                    {
                        if (holdsSlot) slots!.Release();
                        builds.TryRemove(q, out _);
                    }
                });
            }
        })).Value;

    private void Trim()
    {
        int excess = last.Count - keep;
        if (excess <= 0) return;
        foreach (string key in last.OrderBy(pair => pair.Value.BuiltUtc).Take(excess).Select(pair => pair.Key).ToList())
            last.TryRemove(key, out _);
    }
}

public sealed class AnalyticsRange
{
    public string Key { get; set; } = "30d";
    public string Label { get; set; } = "Last 30 days";
    public DateTime FromUtc { get; set; }
    public DateTime ToUtc { get; set; }
    public string Bucket { get; set; } = "day";
}

public sealed class StewardAnalyticsSnapshot
{
    public string Scope { get; set; } = "steward";
    public DateTime GeneratedAt { get; set; }
    public long BuildDurationMs { get; set; }
    public AnalyticsRange Range { get; set; } = new();
    public AnalyticsStewardIdentity Steward { get; set; } = new();
    public AnalyticsSummary Summary { get; set; } = new();
    public List<AnalyticsSeriesPoint> Series { get; set; } = new();
    public StewardExecutionAnalytics Execution { get; set; } = new();
    public List<AnalyticsCountItem> Outcomes { get; set; } = new();
    public List<AnalyticsModelMetric> Models { get; set; } = new();
    public List<AnalyticsAgentMetric> Agents { get; set; } = new();
    public List<AnalyticsCountItem> EventTypes { get; set; } = new();
    public List<AnalyticsHeatmapCell> Heatmap { get; set; } = new();
    public AnalyticsBudgetForecast Budget { get; set; } = new();
    public AnalyticsCoverage Coverage { get; set; } = new();
    public AnalyticsPromptCacheSnapshot PromptCache { get; set; } = new();
    [Newtonsoft.Json.JsonIgnore]
    public Dictionary<string, int> FullEventTypeCounts { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
    [Newtonsoft.Json.JsonIgnore]
    public List<string> ActiveDateKeys { get; set; } = new();
    [Newtonsoft.Json.JsonIgnore]
    public int WakeDurationSamples { get; set; }
}

public sealed class PortfolioAnalyticsSnapshot
{
    public string Scope { get; set; } = "all";
    public DateTime GeneratedAt { get; set; }
    public long BuildDurationMs { get; set; }
    public AnalyticsRange Range { get; set; } = new();
    public AnalyticsSummary Summary { get; set; } = new();
    public List<AnalyticsSeriesPoint> Series { get; set; } = new();
    public StewardExecutionAnalytics Execution { get; set; } = new();
    public List<AnalyticsCountItem> Outcomes { get; set; } = new();
    public List<AnalyticsModelMetric> Models { get; set; } = new();
    public List<AnalyticsCountItem> EventTypes { get; set; } = new();
    public List<AnalyticsHeatmapCell> Heatmap { get; set; } = new();
    public List<AnalyticsStewardRow> Stewards { get; set; } = new();
    public List<AnalyticsCountItem> Statuses { get; set; } = new();
    public AnalyticsBudgetForecast Budget { get; set; } = new();
    public AnalyticsCoverage Coverage { get; set; } = new();
    public AnalyticsPromptCacheSnapshot PromptCache { get; set; } = new();
}

public sealed class AnalyticsStewardIdentity
{
    public string StewardID { get; set; } = "";
    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public sealed class AnalyticsSummary
{
    public int CompletedSteps { get; set; }
    public int StewardCount { get; set; }
    public int ActiveStewards { get; set; }
    public double LifetimeSpendUsd { get; set; }
    public double RangeSpendUsd { get; set; }
    public double TokenBudgetUsd { get; set; }
    public double TotalBudgetUsd { get; set; }
    public double RemainingBudgetUsd { get; set; }
    public double BudgetUsedPct { get; set; }
    public double LifetimeMoneySpendUsd { get; set; }
    public double RangeMoneySpendUsd { get; set; }
    public double MoneyBudgetUsd { get; set; }
    public double RemainingMoneyBudgetUsd { get; set; }
    public double MoneyBudgetUsedPct { get; set; }
    public long LifetimeTokens { get; set; }
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public long RangeTokens { get; set; }
    public long RangePromptTokens { get; set; }
    public long RangeCompletionTokens { get; set; }
    public long RangeUnclassifiedTokens { get; set; }
    public int Events { get; set; }
    public int Wakes { get; set; }
    public int SuccessfulWakes { get; set; }
    public int FailedWakes { get; set; }
    public int DeferredWakes { get; set; }
    public int CancelledWakes { get; set; }
    public double SuccessRate { get; set; }
    public int ActiveDays { get; set; }
    /// <summary>
    /// Steward-time represented by the selected range. For a portfolio this is the sum of each
    /// Steward's eligible duration (Steward-hours), not wall-clock duration.
    /// </summary>
    public double RangeTrackedDurationMs { get; set; }
    /// <summary>Time in Active or Planning during the selected range.</summary>
    public double RangeActiveDurationMs { get; set; }
    /// <summary>Time in Paused or BudgetPaused during the selected range.</summary>
    public double RangePausedDurationMs { get; set; }
    /// <summary>Blocked, archived or completed time in the range, excluding paused time.</summary>
    public double RangeInactiveDurationMs { get; set; }
    public double RangeAvailabilityPct { get; set; }
    /// <summary>Distinct paused intervals intersecting the selected range.</summary>
    public int PauseCount { get; set; }
    /// <summary>Portfolio-only count of Stewards currently Paused or BudgetPaused.</summary>
    public int PausedStewards { get; set; }
    public DateTime? CurrentPauseStartedAt { get; set; }
    public double AvgWakeDurationMs { get; set; }
    public double AvgCostPerWake { get; set; }
    public int Tools { get; set; }
    public int ProductiveActions { get; set; }
    public int Artifacts { get; set; }
    public int Councils { get; set; }
    public double CouncilSpendUsd { get; set; }
    /// <summary>Non-retired agent records attached to the Steward, whether or not it is running.</summary>
    public int RosterAgents { get; set; }
    /// <summary>Roster agents whose Steward is currently Active or Planning.</summary>
    public int ActiveAgents { get; set; }
    public DateTime? LastActivityAt { get; set; }
}

public sealed class AnalyticsSeriesPoint
{
    public int CompletedSteps { get; set; }
    public StewardExecutionAnalytics Execution { get; set; } = new();
    public string Date { get; set; } = "";
    public double SpendUsd { get; set; }
    public double CumulativeSpendUsd { get; set; }
    public double MoneySpendUsd { get; set; }
    public long TotalTokens { get; set; }
    public long PromptTokens { get; set; }
    public long CompletionTokens { get; set; }
    public long UnclassifiedTokens { get; set; }
    public int Events { get; set; }
    public int Wakes { get; set; }
    public int SuccessfulWakes { get; set; }
    public int FailedWakes { get; set; }
    public int DeferredWakes { get; set; }
    public int CancelledWakes { get; set; }
    public int ToolCalls { get; set; }
    public int ProductiveActions { get; set; }
    public double ActiveDurationMs { get; set; }
    public double PausedDurationMs { get; set; }
    public double InactiveDurationMs { get; set; }
    public double AvailabilityPct { get; set; }
}

public sealed class AnalyticsCountItem
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public int Count { get; set; }
}

public sealed class AnalyticsModelMetric
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>Historical wake aggregates attributed to this model.</summary>
    public int Wakes { get; set; }
    /// <summary>Structured or council model turns attributed to this model.</summary>
    public int Calls { get; set; }
    public long Tokens { get; set; }
    public double CostUsd { get; set; }
}

public sealed class AnalyticsAgentMetric
{
    public string AgentID { get; set; } = "";
    public string Label { get; set; } = "";
    public int Wakes { get; set; }
    public int SuccessfulWakes { get; set; }
    public double SuccessRate { get; set; }
    public long Tokens { get; set; }
    public double CostUsd { get; set; }
    public int ToolCalls { get; set; }
    public int ProductiveActions { get; set; }
    public double AvgDurationMs { get; set; }
}

public sealed class AnalyticsHeatmapCell
{
    /// <summary>Monday = 0, Sunday = 6.</summary>
    public int Day { get; set; }
    public int Hour { get; set; }
    public int Count { get; set; }
}

public sealed class AnalyticsBudgetForecast
{
    public double SpentUsd { get; set; }
    public double BudgetUsd { get; set; }
    public double RemainingUsd { get; set; }
    public double UsedPct { get; set; }
    /// <summary>Spend per 24 hours of Active/Planning time.</summary>
    public double AverageDailySpendUsd { get; set; }
    /// <summary>Spend divided by all eligible wall-clock time, including pauses.</summary>
    public double CalendarAverageDailySpendUsd { get; set; }
    /// <summary>
    /// Current burn contribution. Zero while this Steward is not Active/Planning; for a portfolio
    /// it is the sum of currently active Stewards' active-time-normalized rates.
    /// </summary>
    public double CurrentActiveDailySpendUsd { get; set; }
    public bool CurrentlyPaused { get; set; }
    public bool CurrentlyActive { get; set; }
    public double? EstimatedDaysRemaining { get; set; }
    public DateTime? EstimatedExhaustionAt { get; set; }
}

public sealed class AnalyticsCoverage
{
    public double RangeTrackedSpendUsd { get; set; }
    public long RangeTrackedTokens { get; set; }
    public long RangeDetailedTokens { get; set; }
    public long RangeUnclassifiedTokens { get; set; }
    public double DetailedTokenPct { get; set; }
    public DateTime? StructuredUsageCutoverAt { get; set; }
    public DateTime? LatestStructuredUsageCutoverAt { get; set; }
    public int JournalledStewardCount { get; set; }
    public int StructuredWakeRecords { get; set; }
    public int StructuredUsageRecords { get; set; }
    public int ReconciliationRecords { get; set; }
    public int UtilityUsageRecords { get; set; }
    public int LegacyWakeRecords { get; set; }
    public int PostCutoverUsageGaps { get; set; }
    public int PostCutoverCouncilUsageGaps { get; set; }
    public int ProvisionalCostRecords { get; set; }
    public double? LifetimeUnattributedSpendUsd { get; set; }
    public long? LifetimeUnattributedTokens { get; set; }
    public string Note { get; set; } =
        "Lifetime totals are authoritative from the ledger. The structured usage journal powers new range attribution; historical wake/council records fill earlier gaps and older totals remain visibly unclassified.";
}

public sealed class AnalyticsStewardRow
{
    public string StewardID { get; set; } = "";
    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public double TokenSpendUsd { get; set; }
    public double BudgetUsd { get; set; }
    public double BudgetUsedPct { get; set; }
    public double MoneySpendUsd { get; set; }
    public double MoneyBudgetUsd { get; set; }
    public double MoneyBudgetUsedPct { get; set; }
    public double RangeSpendUsd { get; set; }
    public long LifetimeTokens { get; set; }
    public long RangeTokens { get; set; }
    public int Events { get; set; }
    public int Wakes { get; set; }
    public double SuccessRate { get; set; }
    public int ActiveAgents { get; set; }
    public int RosterAgents { get; set; }
    public DateTime? LastActivityAt { get; set; }
    public double RangeTrackedDurationMs { get; set; }
    public double RangeActiveDurationMs { get; set; }
    public double RangePausedDurationMs { get; set; }
    public double RangeInactiveDurationMs { get; set; }
    public double RangeAvailabilityPct { get; set; }
    public int PauseCount { get; set; }
    public DateTime? CurrentPauseStartedAt { get; set; }
    public double AverageDailySpendUsd { get; set; }
    public double? EstimatedDaysRemaining { get; set; }
    public DateTime? EstimatedExhaustionAt { get; set; }
}

internal static class StewardAnalyticsCalculator
{
    private static readonly Regex WakeSpendPattern = new(
        @"this wake:\s*~\$(?<cost>[0-9]+(?:\.[0-9]+)?),\s*(?<tokens>[\d,]+)\s+tokens",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex SpawnPattern = new(
        @"Spawned\s+.+?\s+agent\s+'(?<role>[^']+)'\s+\((?<id>[^)]+)\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex MoneySpendPattern = new(
        @"Real-money\s+spend\s+\$(?<cost>[0-9]+(?:\.[0-9]+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> WakeOutcomeTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        StewardEventTypes.WakeCompleted,
        StewardEventTypes.WakeFailed,
        StewardEventTypes.WakeDeferred,
        StewardEventTypes.WakeCancelled,
    };

    internal static AnalyticsRange ResolveRange(string? rawKey, DateTime earliestUtc, DateTime nowUtc,
        string? fromUtc = null, string? toUtc = null, string? bucket = null) =>
        StewardAnalyticsRange.Resolve(rawKey, earliestUtc, nowUtc, fromUtc, toUtc, bucket);

    internal static StewardAnalyticsSnapshot BuildSteward(
        Steward steward,
        StewardBudgetLedger.Ledger ledger,
        IEnumerable<StewardEvent> sourceEvents,
        IEnumerable<StewardAgentRecord> activeAgents,
        IEnumerable<CouncilSession> sourceCouncils,
        AnalyticsRange range,
        DateTime nowUtc,
        IEnumerable<StewardTokenUsageRecord>? sourceUsage = null,
        DateTime? usageCutoverUtc = null)
    {
        // The service adds the lifecycle transitions before the range so its start state can be seeded.
        // Retain only lifecycle transitions before the requested window; old ordinary activity
        // must not turn a long-lived Steward's analytics request into an unbounded allocation.
        var eventList = new List<StewardEvent>();
        var lifecycleEventList = new List<StewardEvent>();
        foreach (var evt in sourceEvents)
        {
            DateTime timestamp = evt.Timestamp.ToUniversalTime();
            if (timestamp > range.ToUtc) continue;
            if (timestamp >= range.FromUtc) eventList.Add(evt);
            if (StewardLifecycleEvents.TryReadToStatus(evt, out _))
                lifecycleEventList.Add(evt);
        }
        eventList = eventList
            .OrderBy(e => e.Timestamp)
            .ThenBy(e => e.Sequence)
            .ToList();
        lifecycleEventList = lifecycleEventList
            .OrderBy(e => e.Timestamp)
            .ThenBy(e => e.Sequence)
            .ToList();
        var councilList = sourceCouncils
            .Where(c => c.CreatedAt.ToUniversalTime() <= range.ToUtc
                && (c.CompletedAt ?? c.CreatedAt).ToUniversalTime() >= range.FromUtc)
            .ToList();
        var usageList = (sourceUsage ?? Array.Empty<StewardTokenUsageRecord>())
            .Where(u => u.OccurredAt.ToUniversalTime() >= range.FromUtc
                && u.OccurredAt.ToUniversalTime() <= range.ToUtc)
            .OrderBy(u => u.OccurredAt)
            .ThenBy(u => u.Sequence)
            .ToList();
        DateTime? cutoverUtc = usageCutoverUtc?.ToUniversalTime()
            ?? usageList
                .Where(usage => usage.PromptTokens > 0 || usage.CompletionTokens > 0)
                .Select(usage => (DateTime?)usage.OccurredAt.ToUniversalTime())
                .OrderBy(timestamp => timestamp)
                .FirstOrDefault();
        var roster = activeAgents.ToList();

        var series = CreateSeries(range);
        var lifecycle = BuildLifecycle(steward, lifecycleEventList, range);
        ApplyLifecycleToSeries(series, lifecycle.Intervals, range);
        var seriesByKey = series.ToDictionary(p => p.Date, StringComparer.Ordinal);
        var eventTypeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var heatmapCounts = new int[7, 24];
        var activeDates = new HashSet<DateOnly>();
        var agentLabels = roster.ToDictionary(
            a => a.AgentID,
            a => string.Equals(a.AgentID, "commander", StringComparison.OrdinalIgnoreCase)
                ? "Commander"
                : string.IsNullOrWhiteSpace(a.Role) ? a.AgentID : a.Role,
            StringComparer.OrdinalIgnoreCase);
        agentLabels["commander"] = "Commander";

        DateTime? lastActivityAt = null;
        int artifacts = 0;
        var completedStepIDs = new HashSet<string>(StringComparer.Ordinal);
        double rangeMoneySpend = 0;
        foreach (var evt in eventList)
        {
            DateTime timestamp = evt.Timestamp.ToUniversalTime();
            lastActivityAt = !lastActivityAt.HasValue || timestamp > lastActivityAt ? timestamp : lastActivityAt;
            activeDates.Add(DateOnly.FromDateTime(timestamp));
            heatmapCounts[MondayBasedDay(timestamp.DayOfWeek), timestamp.Hour]++;

            string type = string.IsNullOrWhiteSpace(evt.Type) ? "unknown" : evt.Type;
            eventTypeCounts[type] = eventTypeCounts.GetValueOrDefault(type) + 1;
            if (seriesByKey.TryGetValue(BucketKey(timestamp, range.Bucket), out var point))
            {
                var completedStep = StewardOverviewService.CompletedStepID(evt);
                if (completedStep != null && completedStepIDs.Add(completedStep)) point.CompletedSteps++;
                point.Events++;
                if (type == StewardEventTypes.ToolCall) point.ToolCalls++;
                if (type == StewardEventTypes.MoneySpent)
                {
                    double moneyAmount = ReadMoneySpend(evt);
                    point.MoneySpendUsd += moneyAmount;
                    rangeMoneySpend += moneyAmount;
                }
            }

            if (type is StewardEventTypes.ArtifactAdded or StewardEventTypes.StewardFileChanged)
                artifacts++;

            if (type == StewardEventTypes.AgentSpawned && !string.IsNullOrWhiteSpace(evt.Text))
            {
                var match = SpawnPattern.Match(evt.Text);
                if (match.Success)
                    agentLabels[match.Groups["id"].Value] = match.Groups["role"].Value;
            }
        }

        var wakes = BuildWakeMetrics(eventList);
        var outcomeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var modelMetrics = new Dictionary<string, AnalyticsModelMetric>(StringComparer.OrdinalIgnoreCase);
        var agentMetrics = new Dictionary<string, AgentAccumulator>(StringComparer.OrdinalIgnoreCase);
        var directJournalWakeIDs = usageList
            .Where(IsDirectWakeUsage)
            .Select(u => u.WakeID)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reconciledUsageIDs = usageList
            .Select(u => u.ReconcilesUsageID)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        long rangePrompt = 0, rangeCompletion = 0, rangeUnclassified = 0;
        double rangeSpend = 0;
        double councilSpend = 0;
        var execution = new StewardExecutionAnalytics();
        int successful = 0, failed = 0, deferred = 0, cancelled = 0;
        long elapsedTotal = 0;
        int elapsedCount = 0;
        int productiveActions = 0;
        int structuredWakeRecords = 0;
        int structuredUsageRecords = 0;
        int reconciliationRecords = 0;
        int utilityUsageRecords = 0;
        int legacyWakeRecords = 0;
        int postCutoverUsageGaps = 0;
        int postCutoverCouncilUsageGaps = 0;
        int provisionalCostRecords = 0;

        foreach (var usage in usageList)
        {
            long promptTokens = Math.Max(0, usage.PromptTokens);
            long completionTokens = Math.Max(0, usage.CompletionTokens);
            long totalTokens = promptTokens + completionTokens;
            double costUsd = double.IsFinite(usage.CostUsd) ? usage.CostUsd : 0;
            DateTime timestamp = usage.OccurredAt.ToUniversalTime();
            bool isReconciliation =
                string.Equals(usage.RecordKind, "cost-adjustment", StringComparison.OrdinalIgnoreCase)
                || string.Equals(usage.CostBasis, "reconciliation", StringComparison.OrdinalIgnoreCase);

            if (isReconciliation) reconciliationRecords++;
            else if (totalTokens > 0) structuredUsageRecords++;
            if (!isReconciliation
                && string.Equals(usage.Source, "utility", StringComparison.OrdinalIgnoreCase))
                utilityUsageRecords++;
            if (string.Equals(usage.Source, "council", StringComparison.OrdinalIgnoreCase))
                councilSpend += costUsd;
            if (string.Equals(usage.CostBasis, "provisional", StringComparison.OrdinalIgnoreCase)
                && !reconciledUsageIDs.Contains(usage.UsageID)
                && costUsd > 0)
                provisionalCostRecords++;

            rangePrompt += promptTokens;
            rangeCompletion += completionTokens;
            rangeSpend += costUsd;
            if (seriesByKey.TryGetValue(BucketKey(timestamp, range.Bucket), out var usagePoint))
            {
                usagePoint.SpendUsd += costUsd;
                usagePoint.TotalTokens += totalTokens;
                usagePoint.PromptTokens += promptTokens;
                usagePoint.CompletionTokens += completionTokens;
            }

            string model = string.IsNullOrWhiteSpace(usage.Model) ? "unknown" : usage.Model;
            if (!modelMetrics.TryGetValue(model, out var usageModelMetric))
            {
                usageModelMetric = new AnalyticsModelMetric { Key = model, Label = model };
                modelMetrics[model] = usageModelMetric;
            }
            if (!isReconciliation && totalTokens > 0) usageModelMetric.Calls++;
            usageModelMetric.Tokens += totalTokens;
            usageModelMetric.CostUsd += costUsd;

            string agentID = string.IsNullOrWhiteSpace(usage.AgentID) ? "system" : usage.AgentID;
            if (!agentMetrics.TryGetValue(agentID, out var usageAgentMetric))
            {
                usageAgentMetric = new AgentAccumulator { AgentID = agentID };
                agentMetrics[agentID] = usageAgentMetric;
            }
            usageAgentMetric.Tokens += totalTokens;
            usageAgentMetric.CostUsd += costUsd;
        }

        foreach (var wake in wakes)
        {
            bool postJournalCutover = cutoverUtc.HasValue
                && wake.Timestamp.ToUniversalTime() >= cutoverUtc.Value;
            bool hasDirectJournalUsage = directJournalWakeIDs.Contains(wake.WakeID);
            bool journalBacked = postJournalCutover || hasDirectJournalUsage;
            if (hasDirectJournalUsage || !postJournalCutover && wake.DetailedUsage)
                structuredWakeRecords++;
            else if (!postJournalCutover && (wake.TotalTokens > 0 || wake.CostUsd > 0))
                legacyWakeRecords++;
            else if (postJournalCutover && (wake.TotalTokens > 0 || wake.CostUsd > 0))
                postCutoverUsageGaps++;
            if (!journalBacked
                && wake.CostBasis.Contains("provisional", StringComparison.OrdinalIgnoreCase)
                && wake.CostUsd > 0)
                provisionalCostRecords++;
            execution.Record(wake.Outcome, wake.HasExecutionTelemetry, wake.ActiveExecution, wake.ProductiveActions,
                wake.ProviderRetries, wake.ProviderWaitMs, wake.LoopTrips, wake.InterruptionReason);
            outcomeCounts[wake.Outcome] = outcomeCounts.GetValueOrDefault(wake.Outcome) + 1;
            switch (wake.Outcome)
            {
                case StewardEventTypes.WakeCompleted: successful++; break;
                case StewardEventTypes.WakeFailed: failed++; break;
                case StewardEventTypes.WakeDeferred: deferred++; break;
                case StewardEventTypes.WakeCancelled: cancelled++; break;
            }

            if (!journalBacked)
            {
                rangePrompt += wake.PromptTokens;
                rangeCompletion += wake.CompletionTokens;
                rangeUnclassified += wake.UnclassifiedTokens;
                rangeSpend += wake.CostUsd;
            }
            productiveActions += wake.ProductiveActions;
            if (wake.ElapsedMs.HasValue)
            {
                elapsedTotal += wake.ElapsedMs.Value;
                elapsedCount++;
            }

            if (seriesByKey.TryGetValue(BucketKey(wake.Timestamp, range.Bucket), out var point))
            {
                point.Wakes++;
                point.Execution.Record(wake.Outcome, wake.HasExecutionTelemetry, wake.ActiveExecution, wake.ProductiveActions,
                    wake.ProviderRetries, wake.ProviderWaitMs, wake.LoopTrips, wake.InterruptionReason);
                if (!journalBacked)
                {
                    point.SpendUsd += wake.CostUsd;
                    point.TotalTokens += wake.TotalTokens;
                    point.PromptTokens += wake.PromptTokens;
                    point.CompletionTokens += wake.CompletionTokens;
                    point.UnclassifiedTokens += wake.UnclassifiedTokens;
                }
                point.ProductiveActions += wake.ProductiveActions;
                switch (wake.Outcome)
                {
                    case StewardEventTypes.WakeCompleted: point.SuccessfulWakes++; break;
                    case StewardEventTypes.WakeFailed: point.FailedWakes++; break;
                    case StewardEventTypes.WakeDeferred: point.DeferredWakes++; break;
                    case StewardEventTypes.WakeCancelled: point.CancelledWakes++; break;
                }
            }

            if (!journalBacked)
            {
                string model = string.IsNullOrWhiteSpace(wake.Model) ? "unknown" : wake.Model;
                if (!modelMetrics.TryGetValue(model, out var modelMetric))
                {
                    modelMetric = new AnalyticsModelMetric { Key = model, Label = model };
                    modelMetrics[model] = modelMetric;
                }
                modelMetric.Wakes++;
                modelMetric.Tokens += wake.TotalTokens;
                modelMetric.CostUsd += wake.CostUsd;
            }

            string agentID = string.IsNullOrWhiteSpace(wake.AgentID) ? "commander" : wake.AgentID;
            if (!agentMetrics.TryGetValue(agentID, out var agentMetric))
            {
                agentMetric = new AgentAccumulator { AgentID = agentID };
                agentMetrics[agentID] = agentMetric;
            }
            agentMetric.Wakes++;
            if (wake.Outcome == StewardEventTypes.WakeCompleted) agentMetric.SuccessfulWakes++;
            if (!journalBacked)
            {
                agentMetric.Tokens += wake.TotalTokens;
                agentMetric.CostUsd += wake.CostUsd;
            }
            agentMetric.ToolCalls += wake.DispatchedToolCalls;
            agentMetric.ProductiveActions += wake.ProductiveActions;
            if (wake.ElapsedMs.HasValue)
            {
                agentMetric.DurationTotalMs += wake.ElapsedMs.Value;
                agentMetric.DurationCount++;
            }
        }

        int councilCount = 0;
        var consumedCouncilUsage = new HashSet<string>(StringComparer.Ordinal);
        var councilUsageByReference = usageList
            .Where(usage => string.Equals(usage.Source, "council", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(usage.SourceReference)
                && !string.Equals(usage.RecordKind, "cost-adjustment", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(usage.CostBasis, "reconciliation", StringComparison.OrdinalIgnoreCase))
            .GroupBy(usage => usage.SourceReference!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var council in councilList)
        {
            bool counted = false;
            foreach (var statement in council.Statements)
            {
                DateTime timestamp = statement.Timestamp.ToUniversalTime();
                if (timestamp < range.FromUtc || timestamp > range.ToUtc) continue;
                counted = true;
                string statementReference =
                    $"{council.CouncilID}:{statement.Round}:{UsageSlug(statement.Role)}";
                StewardTokenUsageRecord? FindCandidate(string reference)
                    => councilUsageByReference.TryGetValue(reference, out var candidates)
                        ? candidates.FirstOrDefault(usage =>
                            !consumedCouncilUsage.Contains(UsageIdentity(usage))
                            && usage.PromptTokens == statement.PromptTokens
                            && usage.CompletionTokens == statement.CompletionTokens
                            && Math.Abs((usage.OccurredAt.ToUniversalTime() - timestamp).TotalSeconds) < 1)
                        : null;
                var journalStatement = FindCandidate(statementReference)
                    ?? FindCandidate(council.CouncilID);
                bool journalBackedStatement = journalStatement != null;
                if (journalStatement != null)
                    consumedCouncilUsage.Add(UsageIdentity(journalStatement));
                if (cutoverUtc.HasValue && timestamp >= cutoverUtc.Value)
                {
                    if (!journalBackedStatement
                        && (statement.PromptTokens > 0
                            || statement.CompletionTokens > 0
                            || statement.CostUsd > 0))
                        postCutoverCouncilUsageGaps++;
                    continue;
                }
                if (journalBackedStatement) continue;

                long statementTokens = Math.Max(0, statement.PromptTokens) + Math.Max(0, statement.CompletionTokens);
                double statementCost = Math.Max(0, statement.CostUsd);
                rangePrompt += Math.Max(0, statement.PromptTokens);
                rangeCompletion += Math.Max(0, statement.CompletionTokens);
                rangeSpend += statementCost;
                councilSpend += statementCost;

                if (seriesByKey.TryGetValue(BucketKey(timestamp, range.Bucket), out var point))
                {
                    point.SpendUsd += statementCost;
                    point.TotalTokens += statementTokens;
                    point.PromptTokens += Math.Max(0, statement.PromptTokens);
                    point.CompletionTokens += Math.Max(0, statement.CompletionTokens);
                }

                string model = string.IsNullOrWhiteSpace(council.Model) ? "council / unknown" : council.Model;
                if (!modelMetrics.TryGetValue(model, out var modelMetric))
                {
                    modelMetric = new AnalyticsModelMetric { Key = model, Label = model };
                    modelMetrics[model] = modelMetric;
                }
                modelMetric.Calls++;
                modelMetric.Tokens += statementTokens;
                modelMetric.CostUsd += statementCost;
            }
            if (counted || council.CreatedAt.ToUniversalTime() >= range.FromUtc) councilCount++;
        }

        long rangeTokens = rangePrompt + rangeCompletion + rangeUnclassified;
        int totalOutcomes = successful + failed + deferred + cancelled;
        double successRate = totalOutcomes > 0 ? successful * 100.0 / totalOutcomes : 0;
        int toolCalls = eventList.Count(e => e.Type == StewardEventTypes.ToolCall);
        double lifetimeSpend = Math.Max(0, ledger.TokenSpendUsd);
        double budget = Math.Max(0, steward.TokenBudgetUsd);
        double remaining = Math.Max(0, budget - lifetimeSpend);
        double usedPct = budget > 0 ? lifetimeSpend * 100.0 / budget : 0;
        double moneySpend = Math.Max(0, ledger.MoneySpendUsd);
        double moneyBudget = Math.Max(0, steward.MoneyBudgetUsd);
        double moneyRemaining = Math.Max(0, moneyBudget - moneySpend);
        double moneyUsedPct = moneyBudget > 0 ? moneySpend * 100.0 / moneyBudget : 0;
        double trackedDays = lifecycle.TrackedDuration.TotalDays;
        double activeDays = lifecycle.ActiveDuration.TotalDays;
        double calendarDailySpend = trackedDays > 0 ? rangeSpend / trackedDays : 0;
        double activeDailySpend = activeDays > 0 ? rangeSpend / activeDays : 0;
        bool currentlyActive = IsRunnableStatus(steward.Status);
        bool currentlyPaused = IsPausedStatus(steward.Status);
        double currentActiveDailySpend = currentlyActive ? activeDailySpend : 0;
        double? daysRemaining = activeDailySpend > 0 && remaining > 0
            ? remaining / activeDailySpend
            : null;

        double cumulative = 0;
        foreach (var point in series)
        {
            cumulative += point.SpendUsd;
            point.CumulativeSpendUsd = cumulative;
        }

        var summary = new AnalyticsSummary
        {
            StewardCount = 1,
            ActiveStewards = currentlyActive ? 1 : 0,
            LifetimeSpendUsd = RoundMoney(lifetimeSpend),
            RangeSpendUsd = RoundMoney(rangeSpend),
            TokenBudgetUsd = RoundMoney(budget),
            TotalBudgetUsd = RoundMoney(budget),
            RemainingBudgetUsd = RoundMoney(remaining),
            BudgetUsedPct = Math.Round(usedPct, 2),
            LifetimeMoneySpendUsd = RoundMoney(moneySpend),
            RangeMoneySpendUsd = RoundMoney(Math.Max(0, rangeMoneySpend)),
            MoneyBudgetUsd = RoundMoney(moneyBudget),
            RemainingMoneyBudgetUsd = RoundMoney(moneyRemaining),
            MoneyBudgetUsedPct = Math.Round(moneyUsedPct, 2),
            LifetimeTokens = Math.Max(0, ledger.PromptTokens) + Math.Max(0, ledger.CompletionTokens),
            PromptTokens = Math.Max(0, ledger.PromptTokens),
            CompletionTokens = Math.Max(0, ledger.CompletionTokens),
            RangeTokens = rangeTokens,
            RangePromptTokens = rangePrompt,
            RangeCompletionTokens = rangeCompletion,
            RangeUnclassifiedTokens = rangeUnclassified,
            Events = eventList.Count,
            Wakes = wakes.Count,
            SuccessfulWakes = successful,
            FailedWakes = failed,
            DeferredWakes = deferred,
            CancelledWakes = cancelled,
            SuccessRate = Math.Round(successRate, 1),
            ActiveDays = activeDates.Count,
            RangeTrackedDurationMs = lifecycle.TrackedDuration.TotalMilliseconds,
            RangeActiveDurationMs = lifecycle.ActiveDuration.TotalMilliseconds,
            RangePausedDurationMs = lifecycle.PausedDuration.TotalMilliseconds,
            RangeInactiveDurationMs = lifecycle.InactiveDuration.TotalMilliseconds,
            RangeAvailabilityPct = lifecycle.TrackedDuration > TimeSpan.Zero
                ? Math.Round(lifecycle.ActiveDuration.TotalMilliseconds * 100.0
                    / lifecycle.TrackedDuration.TotalMilliseconds, 1)
                : 0,
            PauseCount = lifecycle.PauseCount,
            PausedStewards = currentlyPaused ? 1 : 0,
            CurrentPauseStartedAt = currentlyPaused ? lifecycle.CurrentPauseStartedAt : null,
            AvgWakeDurationMs = elapsedCount > 0 ? Math.Round(elapsedTotal / (double)elapsedCount, 0) : 0,
            AvgCostPerWake = wakes.Count > 0 ? RoundMoney(rangeSpend / wakes.Count) : 0,
            Tools = toolCalls,
            ProductiveActions = productiveActions,
            CompletedSteps = completedStepIDs.Count,
            Artifacts = artifacts,
            Councils = councilCount,
            CouncilSpendUsd = RoundMoney(councilSpend),
            RosterAgents = roster.Count,
            ActiveAgents = currentlyActive ? roster.Count : 0,
            LastActivityAt = lastActivityAt,
        };

        return new StewardAnalyticsSnapshot
        {
            GeneratedAt = nowUtc,
            Range = CloneRange(range),
            Steward = new AnalyticsStewardIdentity
            {
                StewardID = steward.StewardID,
                Name = steward.Name,
                Status = steward.Status.ToString(),
                CreatedAt = steward.CreatedAt,
            },
            Summary = summary,
            Series = series,
            Execution = execution,
            Outcomes = OutcomeItems(outcomeCounts),
            Models = modelMetrics.Values
                .OrderByDescending(m => m.CostUsd)
                .ThenByDescending(m => m.Tokens)
                .Select(RoundModel)
                .ToList(),
            Agents = agentMetrics.Values
                .OrderByDescending(a => a.CostUsd)
                .ThenByDescending(a => a.Wakes)
                .Select(a => new AnalyticsAgentMetric
                {
                    AgentID = a.AgentID,
                    Label = agentLabels.GetValueOrDefault(a.AgentID)
                        ?? (a.AgentID.Length > 12 ? a.AgentID[..12] : a.AgentID),
                    Wakes = a.Wakes,
                    SuccessfulWakes = a.SuccessfulWakes,
                    SuccessRate = a.Wakes > 0 ? Math.Round(a.SuccessfulWakes * 100.0 / a.Wakes, 1) : 0,
                    Tokens = a.Tokens,
                    CostUsd = RoundMoney(a.CostUsd),
                    ToolCalls = a.ToolCalls,
                    ProductiveActions = a.ProductiveActions,
                    AvgDurationMs = a.DurationCount > 0
                        ? Math.Round(a.DurationTotalMs / (double)a.DurationCount, 0)
                        : 0,
                })
                .ToList(),
            EventTypes = eventTypeCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(14)
                .Select(kv => new AnalyticsCountItem
                {
                    Key = kv.Key,
                    Label = Humanize(kv.Key),
                    Count = kv.Value,
                })
                .ToList(),
            Heatmap = BuildHeatmap(heatmapCounts),
            Budget = new AnalyticsBudgetForecast
            {
                SpentUsd = RoundMoney(lifetimeSpend),
                BudgetUsd = RoundMoney(budget),
                RemainingUsd = RoundMoney(remaining),
                UsedPct = Math.Round(usedPct, 2),
                AverageDailySpendUsd = RoundMoney(activeDailySpend),
                CalendarAverageDailySpendUsd = RoundMoney(calendarDailySpend),
                CurrentActiveDailySpendUsd = RoundMoney(currentActiveDailySpend),
                CurrentlyPaused = currentlyPaused,
                CurrentlyActive = currentlyActive,
                EstimatedDaysRemaining = daysRemaining.HasValue ? Math.Round(daysRemaining.Value, 1) : null,
                EstimatedExhaustionAt = currentlyActive
                    && daysRemaining.HasValue && daysRemaining.Value < 36500
                    ? nowUtc.AddDays(daysRemaining.Value)
                    : null,
            },
            Coverage = new AnalyticsCoverage
            {
                RangeTrackedSpendUsd = RoundMoney(rangeSpend),
                RangeTrackedTokens = rangeTokens,
                RangeDetailedTokens = rangePrompt + rangeCompletion,
                RangeUnclassifiedTokens = rangeUnclassified,
                DetailedTokenPct = rangeTokens > 0
                    ? Math.Round((rangePrompt + rangeCompletion) * 100.0 / rangeTokens, 1)
                    : 0,
                StructuredUsageCutoverAt = cutoverUtc,
                LatestStructuredUsageCutoverAt = cutoverUtc,
                JournalledStewardCount = cutoverUtc.HasValue ? 1 : 0,
                StructuredWakeRecords = structuredWakeRecords,
                StructuredUsageRecords = structuredUsageRecords,
                ReconciliationRecords = reconciliationRecords,
                UtilityUsageRecords = utilityUsageRecords,
                LegacyWakeRecords = legacyWakeRecords,
                PostCutoverUsageGaps = postCutoverUsageGaps,
                PostCutoverCouncilUsageGaps = postCutoverCouncilUsageGaps,
                ProvisionalCostRecords = provisionalCostRecords,
                LifetimeUnattributedSpendUsd = range.Key == "all"
                    ? RoundMoney(Math.Max(0, lifetimeSpend - rangeSpend))
                    : null,
                LifetimeUnattributedTokens = range.Key == "all"
                    ? Math.Max(0, Math.Max(0, ledger.PromptTokens)
                        + Math.Max(0, ledger.CompletionTokens) - rangeTokens)
                    : null,
            },
            PromptCache = StewardPromptCacheAnalytics.Build(usageList, range),
            FullEventTypeCounts = new Dictionary<string, int>(
                eventTypeCounts, StringComparer.OrdinalIgnoreCase),
            ActiveDateKeys = activeDates
                .OrderBy(date => date)
                .Select(date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                .ToList(),
            WakeDurationSamples = elapsedCount,
        };
    }

    internal static PortfolioAnalyticsSnapshot BuildPortfolio(
        IReadOnlyList<StewardAnalyticsSnapshot> stewards,
        AnalyticsRange range,
        DateTime nowUtc)
    {
        var execution = new StewardExecutionAnalytics();
        foreach (var snapshot in stewards) execution.Add(snapshot.Execution);
        var series = CreateSeries(range);
        var seriesByKey = series.ToDictionary(p => p.Date, StringComparer.Ordinal);
        var outcomes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var eventTypes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var models = new Dictionary<string, AnalyticsModelMetric>(StringComparer.OrdinalIgnoreCase);
        var statuses = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var heatmap = new int[7, 24];

        foreach (var snapshot in stewards)
        {
            statuses[snapshot.Steward.Status] = statuses.GetValueOrDefault(snapshot.Steward.Status) + 1;
            foreach (var source in snapshot.Series)
            {
                if (!seriesByKey.TryGetValue(source.Date, out var target)) continue;
                target.SpendUsd += source.SpendUsd;
                target.MoneySpendUsd += source.MoneySpendUsd;
                target.TotalTokens += source.TotalTokens;
                target.PromptTokens += source.PromptTokens;
                target.CompletionTokens += source.CompletionTokens;
                target.UnclassifiedTokens += source.UnclassifiedTokens;
                target.Events += source.Events;
                target.Wakes += source.Wakes;
                target.SuccessfulWakes += source.SuccessfulWakes;
                target.FailedWakes += source.FailedWakes;
                target.Execution.Add(source.Execution);
                target.DeferredWakes += source.DeferredWakes;
                target.CancelledWakes += source.CancelledWakes;
                target.ToolCalls += source.ToolCalls;
                target.ProductiveActions += source.ProductiveActions;
                target.CompletedSteps += source.CompletedSteps;
                target.ActiveDurationMs += source.ActiveDurationMs;
                target.PausedDurationMs += source.PausedDurationMs;
                target.InactiveDurationMs += source.InactiveDurationMs;
            }
            foreach (var item in snapshot.Outcomes)
                outcomes[item.Key] = outcomes.GetValueOrDefault(item.Key) + item.Count;
            var sourceEventTypes = snapshot.FullEventTypeCounts.Count > 0
                ? snapshot.FullEventTypeCounts
                : snapshot.EventTypes.ToDictionary(
                    item => item.Key, item => item.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var item in sourceEventTypes)
                eventTypes[item.Key] = eventTypes.GetValueOrDefault(item.Key) + item.Value;
            foreach (var item in snapshot.Models)
            {
                if (!models.TryGetValue(item.Key, out var aggregate))
                {
                    aggregate = new AnalyticsModelMetric { Key = item.Key, Label = item.Label };
                    models[item.Key] = aggregate;
                }
                aggregate.Wakes += item.Wakes;
                aggregate.Calls += item.Calls;
                aggregate.Tokens += item.Tokens;
                aggregate.CostUsd += item.CostUsd;
            }
            foreach (var cell in snapshot.Heatmap)
                if (cell.Day is >= 0 and < 7 && cell.Hour is >= 0 and < 24)
                    heatmap[cell.Day, cell.Hour] += cell.Count;
        }

        double cumulative = 0;
        foreach (var point in series)
        {
            cumulative += point.SpendUsd;
            point.CumulativeSpendUsd = cumulative;
            double tracked = point.ActiveDurationMs
                + point.PausedDurationMs
                + point.InactiveDurationMs;
            point.AvailabilityPct = tracked > 0
                ? Math.Round(point.ActiveDurationMs * 100.0 / tracked, 1)
                : 0;
        }

        double lifetimeSpend = stewards.Sum(p => p.Summary.LifetimeSpendUsd);
        double totalBudget = stewards.Sum(p => p.Summary.TokenBudgetUsd);
        double remaining = Math.Max(0, totalBudget - lifetimeSpend);
        double moneySpend = stewards.Sum(p => p.Summary.LifetimeMoneySpendUsd);
        double rangeMoneySpend = stewards.Sum(p => p.Summary.RangeMoneySpendUsd);
        double moneyBudget = stewards.Sum(p => p.Summary.MoneyBudgetUsd);
        double moneyRemaining = Math.Max(0, moneyBudget - moneySpend);
        double rangeSpend = stewards.Sum(p => p.Summary.RangeSpendUsd);
        int wakes = stewards.Sum(p => p.Summary.Wakes);
        int successful = stewards.Sum(p => p.Summary.SuccessfulWakes);
        int failed = stewards.Sum(p => p.Summary.FailedWakes);
        int deferred = stewards.Sum(p => p.Summary.DeferredWakes);
        int cancelled = stewards.Sum(p => p.Summary.CancelledWakes);
        int outcomeCount = successful + failed + deferred + cancelled;
        double wallClockDays = Math.Max(
            0,
            (range.ToUtc.ToUniversalTime() - range.FromUtc.ToUniversalTime()).TotalDays);
        double calendarDailySpend = wallClockDays > 0 ? rangeSpend / wallClockDays : 0;
        double averageActiveDailySpend = stewards.Sum(p => p.Budget.AverageDailySpendUsd);
        double currentActiveDailySpend = stewards.Sum(p => p.Budget.CurrentActiveDailySpendUsd);
        double currentActiveRemaining = stewards
            .Where(p => p.Budget.CurrentlyActive)
            .Sum(p => p.Budget.RemainingUsd);
        double? daysRemaining = currentActiveDailySpend > 0 && currentActiveRemaining > 0
            ? currentActiveRemaining / currentActiveDailySpend
            : null;
        long durationWeight = stewards.Sum(p =>
            p.WakeDurationSamples > 0 ? p.WakeDurationSamples : p.Summary.Wakes);
        double weightedDuration = durationWeight > 0
            ? stewards.Sum(p => p.Summary.AvgWakeDurationMs
                * (p.WakeDurationSamples > 0 ? p.WakeDurationSamples : p.Summary.Wakes)) / durationWeight
            : 0;
        var portfolioActiveDates = stewards
            .SelectMany(steward => steward.ActiveDateKeys)
            .ToHashSet(StringComparer.Ordinal);

        var summary = new AnalyticsSummary
        {
            StewardCount = stewards.Count,
            ActiveStewards = stewards.Count(p => IsRunnableStatus(p.Steward.Status)),
            LifetimeSpendUsd = RoundMoney(lifetimeSpend),
            RangeSpendUsd = RoundMoney(rangeSpend),
            TokenBudgetUsd = RoundMoney(totalBudget),
            TotalBudgetUsd = RoundMoney(totalBudget),
            RemainingBudgetUsd = RoundMoney(remaining),
            BudgetUsedPct = totalBudget > 0 ? Math.Round(lifetimeSpend * 100.0 / totalBudget, 2) : 0,
            LifetimeMoneySpendUsd = RoundMoney(moneySpend),
            RangeMoneySpendUsd = RoundMoney(rangeMoneySpend),
            MoneyBudgetUsd = RoundMoney(moneyBudget),
            RemainingMoneyBudgetUsd = RoundMoney(moneyRemaining),
            MoneyBudgetUsedPct = moneyBudget > 0 ? Math.Round(moneySpend * 100.0 / moneyBudget, 2) : 0,
            LifetimeTokens = stewards.Sum(p => p.Summary.LifetimeTokens),
            PromptTokens = stewards.Sum(p => p.Summary.PromptTokens),
            CompletionTokens = stewards.Sum(p => p.Summary.CompletionTokens),
            RangeTokens = stewards.Sum(p => p.Summary.RangeTokens),
            RangePromptTokens = stewards.Sum(p => p.Summary.RangePromptTokens),
            RangeCompletionTokens = stewards.Sum(p => p.Summary.RangeCompletionTokens),
            RangeUnclassifiedTokens = stewards.Sum(p => p.Summary.RangeUnclassifiedTokens),
            Events = stewards.Sum(p => p.Summary.Events),
            Wakes = wakes,
            SuccessfulWakes = successful,
            FailedWakes = failed,
            DeferredWakes = deferred,
            CancelledWakes = cancelled,
            SuccessRate = outcomeCount > 0 ? Math.Round(successful * 100.0 / outcomeCount, 1) : 0,
            ActiveDays = portfolioActiveDates.Count > 0
                ? portfolioActiveDates.Count
                : series.Count(p => p.Events > 0),
            RangeTrackedDurationMs = stewards.Sum(p => p.Summary.RangeTrackedDurationMs),
            RangeActiveDurationMs = stewards.Sum(p => p.Summary.RangeActiveDurationMs),
            RangePausedDurationMs = stewards.Sum(p => p.Summary.RangePausedDurationMs),
            RangeInactiveDurationMs = stewards.Sum(p => p.Summary.RangeInactiveDurationMs),
            RangeAvailabilityPct = stewards.Sum(p => p.Summary.RangeTrackedDurationMs) > 0
                ? Math.Round(stewards.Sum(p => p.Summary.RangeActiveDurationMs) * 100.0
                    / stewards.Sum(p => p.Summary.RangeTrackedDurationMs), 1)
                : 0,
            PauseCount = stewards.Sum(p => p.Summary.PauseCount),
            PausedStewards = stewards.Count(p => IsPausedStatus(p.Steward.Status)),
            CurrentPauseStartedAt = stewards
                .Where(p => IsPausedStatus(p.Steward.Status))
                .Select(p => p.Summary.CurrentPauseStartedAt)
                .Where(timestamp => timestamp.HasValue)
                .Select(timestamp => timestamp!.Value)
                .DefaultIfEmpty()
                .Min() is var earliestPause && earliestPause != default
                    ? earliestPause
                    : null,
            AvgWakeDurationMs = Math.Round(weightedDuration, 0),
            AvgCostPerWake = wakes > 0 ? RoundMoney(rangeSpend / wakes) : 0,
            Tools = stewards.Sum(p => p.Summary.Tools),
            ProductiveActions = stewards.Sum(p => p.Summary.ProductiveActions),
            CompletedSteps = stewards.Sum(p => p.Summary.CompletedSteps),
            Artifacts = stewards.Sum(p => p.Summary.Artifacts),
            Councils = stewards.Sum(p => p.Summary.Councils),
            CouncilSpendUsd = RoundMoney(stewards.Sum(p => p.Summary.CouncilSpendUsd)),
            RosterAgents = stewards.Sum(p => p.Summary.RosterAgents),
            ActiveAgents = stewards.Sum(p => p.Summary.ActiveAgents),
            LastActivityAt = stewards.Select(p => p.Summary.LastActivityAt).Where(x => x.HasValue)
                .Select(x => x!.Value).DefaultIfEmpty().Max() is var latest && latest != default
                    ? latest
                    : null,
        };

        return new PortfolioAnalyticsSnapshot
        {
            GeneratedAt = nowUtc,
            Range = CloneRange(range),
            Summary = summary,
            Series = series,
            Execution = execution,
            Outcomes = OutcomeItems(outcomes),
            Models = models.Values.OrderByDescending(m => m.CostUsd).ThenByDescending(m => m.Tokens)
                .Select(RoundModel).ToList(),
            EventTypes = eventTypes.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Take(14)
                .Select(kv => new AnalyticsCountItem
                {
                    Key = kv.Key,
                    Label = Humanize(kv.Key),
                    Count = kv.Value,
                })
                .ToList(),
            Heatmap = BuildHeatmap(heatmap),
            Stewards = stewards
                .OrderByDescending(p => p.Summary.LifetimeSpendUsd)
                .Select(p => new AnalyticsStewardRow
                {
                    StewardID = p.Steward.StewardID,
                    Name = p.Steward.Name,
                    Status = p.Steward.Status,
                    CreatedAt = p.Steward.CreatedAt,
                    TokenSpendUsd = p.Summary.LifetimeSpendUsd,
                    BudgetUsd = p.Summary.TokenBudgetUsd,
                    BudgetUsedPct = p.Summary.BudgetUsedPct,
                    MoneySpendUsd = p.Summary.LifetimeMoneySpendUsd,
                    MoneyBudgetUsd = p.Summary.MoneyBudgetUsd,
                    MoneyBudgetUsedPct = p.Summary.MoneyBudgetUsedPct,
                    RangeSpendUsd = p.Summary.RangeSpendUsd,
                    LifetimeTokens = p.Summary.LifetimeTokens,
                    RangeTokens = p.Summary.RangeTokens,
                    Events = p.Summary.Events,
                    Wakes = p.Summary.Wakes,
                    SuccessRate = p.Summary.SuccessRate,
                    ActiveAgents = p.Summary.ActiveAgents,
                    RosterAgents = p.Summary.RosterAgents,
                    LastActivityAt = p.Summary.LastActivityAt,
                    RangeTrackedDurationMs = p.Summary.RangeTrackedDurationMs,
                    RangeActiveDurationMs = p.Summary.RangeActiveDurationMs,
                    RangePausedDurationMs = p.Summary.RangePausedDurationMs,
                    RangeInactiveDurationMs = p.Summary.RangeInactiveDurationMs,
                    RangeAvailabilityPct = p.Summary.RangeAvailabilityPct,
                    PauseCount = p.Summary.PauseCount,
                    CurrentPauseStartedAt = p.Summary.CurrentPauseStartedAt,
                    AverageDailySpendUsd = p.Budget.AverageDailySpendUsd,
                    EstimatedDaysRemaining = p.Budget.EstimatedDaysRemaining,
                    EstimatedExhaustionAt = p.Budget.EstimatedExhaustionAt,
                })
                .ToList(),
            Statuses = statuses.OrderByDescending(kv => kv.Value)
                .Select(kv => new AnalyticsCountItem
                {
                    Key = kv.Key,
                    Label = Humanize(kv.Key),
                    Count = kv.Value,
                })
                .ToList(),
            Budget = new AnalyticsBudgetForecast
            {
                SpentUsd = RoundMoney(lifetimeSpend),
                BudgetUsd = RoundMoney(totalBudget),
                RemainingUsd = RoundMoney(remaining),
                UsedPct = totalBudget > 0 ? Math.Round(lifetimeSpend * 100.0 / totalBudget, 2) : 0,
                AverageDailySpendUsd = RoundMoney(averageActiveDailySpend),
                CalendarAverageDailySpendUsd = RoundMoney(calendarDailySpend),
                CurrentActiveDailySpendUsd = RoundMoney(currentActiveDailySpend),
                CurrentlyPaused = stewards.Count > 0
                    && stewards.All(p => !p.Budget.CurrentlyActive)
                    && stewards.Any(p => p.Budget.CurrentlyPaused),
                CurrentlyActive = stewards.Any(p => p.Budget.CurrentlyActive),
                EstimatedDaysRemaining = daysRemaining.HasValue ? Math.Round(daysRemaining.Value, 1) : null,
                EstimatedExhaustionAt = daysRemaining.HasValue && daysRemaining.Value < 36500
                    ? nowUtc.AddDays(daysRemaining.Value)
                    : null,
            },
            Coverage = new AnalyticsCoverage
            {
                RangeTrackedSpendUsd = RoundMoney(stewards.Sum(p => p.Coverage.RangeTrackedSpendUsd)),
                RangeTrackedTokens = stewards.Sum(p => p.Coverage.RangeTrackedTokens),
                RangeDetailedTokens = stewards.Sum(p => p.Coverage.RangeDetailedTokens),
                RangeUnclassifiedTokens = stewards.Sum(p => p.Coverage.RangeUnclassifiedTokens),
                DetailedTokenPct = stewards.Sum(p => p.Coverage.RangeTrackedTokens) > 0
                    ? Math.Round(stewards.Sum(p => p.Coverage.RangeDetailedTokens) * 100.0
                        / stewards.Sum(p => p.Coverage.RangeTrackedTokens), 1)
                    : 0,
                StructuredUsageCutoverAt = stewards
                    .Select(p => p.Coverage.StructuredUsageCutoverAt)
                    .Where(timestamp => timestamp.HasValue)
                    .Select(timestamp => timestamp!.Value)
                    .DefaultIfEmpty()
                    .Min() is var earliestCutover && earliestCutover != default
                        ? earliestCutover
                        : null,
                LatestStructuredUsageCutoverAt = stewards
                    .Select(p => p.Coverage.StructuredUsageCutoverAt)
                    .Where(timestamp => timestamp.HasValue)
                    .Select(timestamp => timestamp!.Value)
                    .DefaultIfEmpty()
                    .Max() is var latestCutover && latestCutover != default
                        ? latestCutover
                        : null,
                JournalledStewardCount = stewards.Count(
                    p => p.Coverage.StructuredUsageCutoverAt.HasValue),
                StructuredWakeRecords = stewards.Sum(p => p.Coverage.StructuredWakeRecords),
                StructuredUsageRecords = stewards.Sum(p => p.Coverage.StructuredUsageRecords),
                ReconciliationRecords = stewards.Sum(p => p.Coverage.ReconciliationRecords),
                UtilityUsageRecords = stewards.Sum(p => p.Coverage.UtilityUsageRecords),
                LegacyWakeRecords = stewards.Sum(p => p.Coverage.LegacyWakeRecords),
                PostCutoverUsageGaps = stewards.Sum(p => p.Coverage.PostCutoverUsageGaps),
                PostCutoverCouncilUsageGaps = stewards.Sum(
                    p => p.Coverage.PostCutoverCouncilUsageGaps),
                ProvisionalCostRecords = stewards.Sum(p => p.Coverage.ProvisionalCostRecords),
                LifetimeUnattributedSpendUsd = range.Key == "all"
                    ? RoundMoney(stewards.Sum(
                        p => p.Coverage.LifetimeUnattributedSpendUsd ?? 0))
                    : null,
                LifetimeUnattributedTokens = range.Key == "all"
                    ? stewards.Sum(p => p.Coverage.LifetimeUnattributedTokens ?? 0)
                    : null,
            },
            PromptCache = StewardPromptCacheAnalytics.Aggregate(
                stewards.Select(steward => steward.PromptCache), range),
        };
    }

    private static List<WakeMetric> BuildWakeMetrics(IReadOnlyList<StewardEvent> events)
    {
        var byWake = new Dictionary<string, WakeMetric>(StringComparer.OrdinalIgnoreCase);
        foreach (var evt in events)
        {
            if (!WakeOutcomeTypes.Contains(evt.Type)) continue;
            string key = string.IsNullOrWhiteSpace(evt.WakeID) ? "event:" + evt.EventID : evt.WakeID;
            var wake = byWake.GetValueOrDefault(key) ?? new WakeMetric { WakeID = key };
            wake.Timestamp = evt.Timestamp.ToUniversalTime();
            wake.AgentID = string.IsNullOrWhiteSpace(evt.AgentID) ? wake.AgentID : evt.AgentID;
            wake.Outcome = evt.Type;
            wake.InterruptionReason = InterruptionReason(evt);
            ParseLegacyWakeSpend(evt.Text, wake);
            byWake[key] = wake;
        }

        foreach (var evt in events.Where(e => e.Type == StewardEventTypes.WakeDiagnostic))
        {
            string key = string.IsNullOrWhiteSpace(evt.WakeID) ? "event:" + evt.EventID : evt.WakeID;
            var wake = byWake.GetValueOrDefault(key) ?? new WakeMetric
            {
                WakeID = key,
                Timestamp = evt.Timestamp.ToUniversalTime(),
            };
            wake.AgentID = string.IsNullOrWhiteSpace(evt.AgentID) ? wake.AgentID : evt.AgentID;
            wake.Timestamp = wake.Timestamp == default ? evt.Timestamp.ToUniversalTime() : wake.Timestamp;

            JObject? payload = null;
            try { if (!string.IsNullOrWhiteSpace(evt.PayloadJson)) payload = JObject.Parse(evt.PayloadJson); }
            catch { }

            string? outcome = ReadString(payload, "outcome");
            if (!string.IsNullOrWhiteSpace(outcome)) wake.Outcome = outcome;
            wake.HasExecutionTelemetry = ReadLong(payload, "modelResponses").HasValue
                || ReadLong(payload, "dispatchedToolCalls").HasValue;
            wake.ModelResponses = (int)(ReadLong(payload, "modelResponses") ?? 0);
            wake.ProviderRetries = (int)(ReadLong(payload, "providerRetries") ?? 0);
            wake.ProviderWaitMs = ReadLong(payload, "providerWaitMs") ?? 0;
            wake.LoopTrips = (int)(ReadLong(payload, "loopTrips") ?? 0);
            wake.ElapsedMs = ReadLong(payload, "elapsedMs") ?? wake.ElapsedMs;
            wake.DispatchedToolCalls = (int)(ReadLong(payload, "dispatchedToolCalls") ?? wake.DispatchedToolCalls);
            wake.ProductiveActions = (int)(ReadLong(payload, "productiveActions") ?? wake.ProductiveActions);
            wake.Model = ReadString(payload, "finalModel") ?? ReadString(payload, "initialModel") ?? wake.Model;
            wake.CostBasis = ReadString(payload, "costBasis") ?? wake.CostBasis;

            long? prompt = ReadLong(payload, "promptTokens");
            long? completion = ReadLong(payload, "completionTokens");
            long? total = ReadLong(payload, "totalTokens");
            double? cost = ReadDouble(payload, "costUsd");
            if (prompt.HasValue || completion.HasValue)
            {
                wake.DetailedUsage = true;
                wake.PromptTokens = Math.Max(0, prompt ?? 0);
                wake.CompletionTokens = Math.Max(0, completion ?? 0);
                wake.TotalTokens = Math.Max(wake.PromptTokens + wake.CompletionTokens, total ?? 0);
                wake.UnclassifiedTokens = Math.Max(0, wake.TotalTokens - wake.PromptTokens - wake.CompletionTokens);
            }
            else if (total.HasValue)
            {
                wake.TotalTokens = Math.Max(0, total.Value);
                wake.UnclassifiedTokens = wake.TotalTokens;
            }
            if (cost.HasValue) wake.CostUsd = Math.Max(0, cost.Value);
            byWake[key] = wake;
        }

        foreach (var wake in byWake.Values)
        {
            if (string.IsNullOrWhiteSpace(wake.Outcome)) wake.Outcome = "unknown";
            if (wake.TotalTokens <= 0)
                wake.TotalTokens = wake.PromptTokens + wake.CompletionTokens + wake.UnclassifiedTokens;
            if (wake.UnclassifiedTokens <= 0 && wake.TotalTokens > wake.PromptTokens + wake.CompletionTokens)
                wake.UnclassifiedTokens = wake.TotalTokens - wake.PromptTokens - wake.CompletionTokens;
        }
        return byWake.Values.OrderBy(w => w.Timestamp).ToList();
    }

    private static string InterruptionReason(StewardEvent evt)
    {
        try
        {
            var payload = string.IsNullOrWhiteSpace(evt.PayloadJson) ? null : JObject.Parse(evt.PayloadJson);
            string? code = ReadString(payload, "kind") ?? ReadString(payload, "code");
            if (Enum.TryParse<KliveLLM.RemoteLLMFailureKind>(code, true, out var kind)) return kind.ToString();
            if (code == "OpenRouterCreditExhausted") return "InsufficientProviderCredit";
        }
        catch { }
        string text = evt.Text ?? "";
        if (text.Contains("budget", StringComparison.OrdinalIgnoreCase)) return "Budget";
        if (text.Contains("circuit", StringComparison.OrdinalIgnoreCase)) return "ProviderCircuit";
        if (text.Contains("restart", StringComparison.OrdinalIgnoreCase)) return "ProcessRestart";
        if (evt.Type == StewardEventTypes.WakeCancelled) return "Cancellation";
        return "Unknown";
    }

    private static void ParseLegacyWakeSpend(string? text, WakeMetric wake)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var match = WakeSpendPattern.Match(text);
        if (!match.Success) return;
        if (double.TryParse(match.Groups["cost"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double cost))
            wake.CostUsd = Math.Max(0, cost);
        if (long.TryParse(match.Groups["tokens"].Value.Replace(",", ""),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out long tokens))
        {
            wake.TotalTokens = Math.Max(0, tokens);
            wake.UnclassifiedTokens = wake.TotalTokens;
        }
    }

    private static double ReadMoneySpend(StewardEvent evt)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(evt.PayloadJson))
            {
                var payload = JObject.Parse(evt.PayloadJson);
                double? amount = ReadDouble(payload, "amountUsd");
                if (amount.HasValue && double.IsFinite(amount.Value))
                    return amount.Value; // negative when a charge was taken back
            }
        }
        catch { }

        if (string.IsNullOrWhiteSpace(evt.Text)) return 0;
        var match = MoneySpendPattern.Match(evt.Text);
        return match.Success
            && double.TryParse(
                match.Groups["cost"].Value,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out double cost)
            && double.IsFinite(cost)
                ? Math.Max(0, cost)
                : 0;
    }

    private static LifecycleMetrics BuildLifecycle(
        Steward steward,
        IReadOnlyList<StewardEvent> events,
        AnalyticsRange range)
    {
        DateTime createdAt = steward.CreatedAt.ToUniversalTime();
        DateTime rangeStart = range.FromUtc.ToUniversalTime();
        DateTime rangeEnd = range.ToUtc.ToUniversalTime();
        DateTime trackedStart = createdAt > rangeStart ? createdAt : rangeStart;
        if (trackedStart >= rangeEnd)
            return new LifecycleMetrics();

        var transitions = events
            .Select(evt => new
            {
                Event = evt,
                Timestamp = evt.Timestamp.ToUniversalTime(),
                HasStatus = StewardLifecycleEvents.TryReadToStatus(evt, out StewardStatus status),
                Status = status,
            })
            .Where(item => item.HasStatus
                && item.Timestamp >= createdAt
                && item.Timestamp <= rangeEnd)
            .OrderBy(item => item.Timestamp)
            .ThenBy(item => item.Event.Sequence)
            .ToList();

        // Stewards have always begun in a runnable phase (historically Active, now Planning).
        // The distinction does not affect availability; durable transitions refine it from there.
        AvailabilityState state = AvailabilityState.Active;
        DateTime stateStartedAt = createdAt;
        var intervals = new List<LifecycleInterval>();

        void AddInterval(DateTime from, DateTime to, AvailabilityState intervalState)
        {
            DateTime clampedFrom = from > trackedStart ? from : trackedStart;
            DateTime clampedTo = to < rangeEnd ? to : rangeEnd;
            if (clampedTo <= clampedFrom) return;
            intervals.Add(new LifecycleInterval(clampedFrom, clampedTo, intervalState));
        }

        foreach (var transition in transitions)
        {
            AvailabilityState next = AvailabilityFor(transition.Status);
            if (next == state) continue; // repeated pause/status writes do not restart intervals
            AddInterval(stateStartedAt, transition.Timestamp, state);
            state = next;
            stateStartedAt = transition.Timestamp;
        }
        AddInterval(stateStartedAt, rangeEnd, state);

        TimeSpan tracked = rangeEnd - trackedStart;
        TimeSpan active = SumDuration(intervals, AvailabilityState.Active);
        TimeSpan paused = SumDuration(intervals, AvailabilityState.Paused);
        TimeSpan inactive = SumDuration(intervals, AvailabilityState.Inactive);
        int pauseCount = intervals.Count(interval => interval.State == AvailabilityState.Paused);

        DateTime? currentPauseStartedAt = IsPausedStatus(steward.Status)
            && state == AvailabilityState.Paused
                ? stateStartedAt
                : null;

        return new LifecycleMetrics
        {
            Intervals = intervals,
            TrackedDuration = tracked,
            ActiveDuration = active,
            PausedDuration = paused,
            InactiveDuration = inactive,
            PauseCount = pauseCount,
            CurrentPauseStartedAt = currentPauseStartedAt,
        };
    }

    private static TimeSpan SumDuration(
        IEnumerable<LifecycleInterval> intervals,
        AvailabilityState state)
        => TimeSpan.FromTicks(intervals
            .Where(interval => interval.State == state)
            .Sum(interval => (interval.ToUtc - interval.FromUtc).Ticks));

    private static void ApplyLifecycleToSeries(
        IReadOnlyList<AnalyticsSeriesPoint> series,
        IReadOnlyList<LifecycleInterval> intervals,
        AnalyticsRange range)
    {
        foreach (var point in series)
        {
            DateTime bucketStart = DateTime.Parse(point.Date, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            DateTime bucketEnd = StewardAnalyticsRange.Next(bucketStart, range.Bucket);

            foreach (var interval in intervals)
            {
                DateTime overlapStart = interval.FromUtc > bucketStart
                    ? interval.FromUtc
                    : bucketStart;
                DateTime overlapEnd = interval.ToUtc < bucketEnd
                    ? interval.ToUtc
                    : bucketEnd;
                if (overlapEnd <= overlapStart) continue;
                double milliseconds = (overlapEnd - overlapStart).TotalMilliseconds;
                switch (interval.State)
                {
                    case AvailabilityState.Active:
                        point.ActiveDurationMs += milliseconds;
                        break;
                    case AvailabilityState.Paused:
                        point.PausedDurationMs += milliseconds;
                        break;
                    default:
                        point.InactiveDurationMs += milliseconds;
                        break;
                }
            }

            double tracked = point.ActiveDurationMs
                + point.PausedDurationMs
                + point.InactiveDurationMs;
            point.AvailabilityPct = tracked > 0
                ? Math.Round(point.ActiveDurationMs * 100.0 / tracked, 1)
                : 0;
        }
    }

    private static List<AnalyticsSeriesPoint> CreateSeries(AnalyticsRange range)
    {
        var result = new List<AnalyticsSeriesPoint>();
        DateTime cursor = BucketStart(range.FromUtc, range.Bucket);
        DateTime end = BucketStart(range.ToUtc, range.Bucket);
        while (cursor <= end)
        {
            result.Add(new AnalyticsSeriesPoint { Date = BucketKey(cursor, range.Bucket) });
            if (result.Count > StewardAnalyticsRange.MaxBuckets)
                throw new ArgumentException("Too many analytics chart points.");
            cursor = StewardAnalyticsRange.Next(cursor, range.Bucket);
        }
        return result;
    }

    private static DateTime BucketStart(DateTime timestamp, string bucket) => StewardAnalyticsRange.Start(timestamp, bucket);

    private static string BucketKey(DateTime timestamp, string bucket) => StewardAnalyticsRange.Key(timestamp, bucket);

    private static int MondayBasedDay(DayOfWeek day) => ((int)day + 6) % 7;

    private static bool IsDirectWakeUsage(StewardTokenUsageRecord usage)
        => !string.IsNullOrWhiteSpace(usage.WakeID)
            && (string.Equals(usage.Source, "commander", StringComparison.OrdinalIgnoreCase)
                || string.Equals(usage.Source, "subagent", StringComparison.OrdinalIgnoreCase));

    private static string UsageIdentity(StewardTokenUsageRecord usage)
        => string.IsNullOrWhiteSpace(usage.UsageID)
            ? "sequence:" + usage.Sequence.ToString(CultureInfo.InvariantCulture)
            : usage.UsageID;

    private static string UsageSlug(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "unknown";
        var chars = value.Trim().ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '-')
            .ToArray();
        return new string(chars).Trim('-');
    }

    private static List<AnalyticsHeatmapCell> BuildHeatmap(int[,] counts)
    {
        var result = new List<AnalyticsHeatmapCell>(7 * 24);
        for (int day = 0; day < 7; day++)
        for (int hour = 0; hour < 24; hour++)
            result.Add(new AnalyticsHeatmapCell { Day = day, Hour = hour, Count = counts[day, hour] });
        return result;
    }

    private static List<AnalyticsCountItem> OutcomeItems(IReadOnlyDictionary<string, int> counts)
    {
        string[] order =
        {
            StewardEventTypes.WakeCompleted,
            StewardEventTypes.WakeFailed,
            StewardEventTypes.WakeDeferred,
            StewardEventTypes.WakeCancelled,
        };
        var result = order.Select(key => new AnalyticsCountItem
        {
            Key = key,
            Label = Humanize(key.Replace("wake-", "")),
            Count = counts.GetValueOrDefault(key),
        }).ToList();
        foreach (var extra in counts.Where(kv => !order.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)))
            result.Add(new AnalyticsCountItem { Key = extra.Key, Label = Humanize(extra.Key), Count = extra.Value });
        return result;
    }

    private static AnalyticsRange CloneRange(AnalyticsRange range) => new()
    {
        Key = range.Key,
        Label = range.Label,
        FromUtc = range.FromUtc,
        ToUtc = range.ToUtc,
        Bucket = range.Bucket,
    };

    private static AnalyticsModelMetric RoundModel(AnalyticsModelMetric model) => new()
    {
        Key = model.Key,
        Label = model.Label,
        Wakes = model.Wakes,
        Calls = model.Calls,
        Tokens = model.Tokens,
        CostUsd = RoundMoney(model.CostUsd),
    };

    private static bool IsRunnableStatus(StewardStatus status)
        => status is StewardStatus.Active or StewardStatus.Planning;

    private static bool IsRunnableStatus(string status)
        => string.Equals(status, StewardStatus.Active.ToString(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, StewardStatus.Planning.ToString(), StringComparison.OrdinalIgnoreCase);

    private static bool IsPausedStatus(StewardStatus status)
        => status is StewardStatus.Paused or StewardStatus.BudgetPaused;

    private static bool IsPausedStatus(string status)
        => string.Equals(status, StewardStatus.Paused.ToString(), StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, StewardStatus.BudgetPaused.ToString(), StringComparison.OrdinalIgnoreCase);

    private static AvailabilityState AvailabilityFor(StewardStatus status)
        => IsRunnableStatus(status)
            ? AvailabilityState.Active
            : IsPausedStatus(status)
                ? AvailabilityState.Paused
                : AvailabilityState.Inactive;

    private enum AvailabilityState
    {
        Active,
        Paused,
        Inactive,
    }

    private sealed record LifecycleInterval(
        DateTime FromUtc,
        DateTime ToUtc,
        AvailabilityState State);

    private sealed class LifecycleMetrics
    {
        public List<LifecycleInterval> Intervals { get; set; } = new();
        public TimeSpan TrackedDuration { get; set; }
        public TimeSpan ActiveDuration { get; set; }
        public TimeSpan PausedDuration { get; set; }
        public TimeSpan InactiveDuration { get; set; }
        public int PauseCount { get; set; }
        public DateTime? CurrentPauseStartedAt { get; set; }
    }

    private static string Humanize(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Unknown";
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(
            value.Replace('-', ' ').Replace('_', ' ').ToLowerInvariant());
    }

    private static long? ReadLong(JObject? obj, string name)
    {
        var token = obj?.GetValue(name, StringComparison.OrdinalIgnoreCase);
        return token == null || token.Type == JTokenType.Null ? null : token.Value<long?>();
    }

    private static double? ReadDouble(JObject? obj, string name)
    {
        var token = obj?.GetValue(name, StringComparison.OrdinalIgnoreCase);
        return token == null || token.Type == JTokenType.Null ? null : token.Value<double?>();
    }

    private static string? ReadString(JObject? obj, string name)
    {
        var token = obj?.GetValue(name, StringComparison.OrdinalIgnoreCase);
        return token == null || token.Type == JTokenType.Null ? null : token.Value<string>();
    }

    private static double RoundMoney(double value) => Math.Round(Math.Max(0, value), 6);

    private sealed class WakeMetric
    {
        public bool HasExecutionTelemetry { get; set; }
        public int ModelResponses { get; set; }
        public int ProviderRetries { get; set; }
        public long ProviderWaitMs { get; set; }
        public int LoopTrips { get; set; }
        public string? InterruptionReason { get; set; }
        public bool ActiveExecution => ModelResponses > 0 || DispatchedToolCalls > 0 || CompletionTokens > 0;
        public string WakeID { get; set; } = "";
        public DateTime Timestamp { get; set; }
        public string AgentID { get; set; } = "commander";
        public string Outcome { get; set; } = "";
        public string Model { get; set; } = "unknown";
        public long PromptTokens { get; set; }
        public long CompletionTokens { get; set; }
        public long UnclassifiedTokens { get; set; }
        public long TotalTokens { get; set; }
        public double CostUsd { get; set; }
        public long? ElapsedMs { get; set; }
        public int DispatchedToolCalls { get; set; }
        public int ProductiveActions { get; set; }
        public bool DetailedUsage { get; set; }
        public string CostBasis { get; set; } = "unknown";
    }

    private sealed class AgentAccumulator
    {
        public string AgentID { get; set; } = "";
        public int Wakes { get; set; }
        public int SuccessfulWakes { get; set; }
        public long Tokens { get; set; }
        public double CostUsd { get; set; }
        public int ToolCalls { get; set; }
        public int ProductiveActions { get; set; }
        public long DurationTotalMs { get; set; }
        public int DurationCount { get; set; }
    }
}
