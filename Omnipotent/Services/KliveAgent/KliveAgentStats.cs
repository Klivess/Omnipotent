using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAgent.Models;
using System.Collections.Concurrent;
using System.Globalization;

namespace Omnipotent.Services.KliveAgent
{
    public partial class KliveAgentStats
    {
        private readonly object _lock = new();
        private readonly object _saveScheduleLock = new();
        private readonly string persistencePath;
        private CancellationTokenSource? pendingSaveTokenSource;

        // Rough cost estimate (USD per 1,000,000 tokens). Real pricing is model/provider specific;
        // this is a deliberately approximate yardstick surfaced as "estimatedCostUsd".
        private const double PromptCostPerMillion = 3.0;
        private const double CompletionCostPerMillion = 15.0;

        /// <summary>Optional sink for persistence failures — wired to the service log by KliveAgent so
        /// a failed stats save is surfaced instead of silently swallowed.</summary>
        public Action<Exception, string>? ErrorLogger { get; set; }

        public KliveAgentStats(string persistencePath)
        {
            this.persistencePath = persistencePath;
        }

        public long TotalMessages { get; private set; }
        public long TotalIterations { get; private set; }
        public long TotalPromptTokens { get; private set; }
        public long TotalCompletionTokens { get; private set; }
        /// <summary>The share of the totals above that was served by a flat-fee router and therefore
        /// carries no per-token charge. Subtracted before the cost estimate — see <see cref="EstimateCost"/>.</summary>
        public long TotalFlatFeePromptTokens { get; private set; }
        public long TotalFlatFeeCompletionTokens { get; private set; }
        public long TotalScriptsRun { get; private set; }
        public long TotalScriptFailures { get; private set; }
        public long TotalCapabilityCalls { get; private set; }
        public long TotalCapabilityFailures { get; private set; }
        public long TotalCapabilityConfirmationBlocks { get; private set; }
        public long TotalCapabilityDurationMs { get; private set; }
        public long TotalApiMessages { get; private set; }
        public long TotalDiscordMessages { get; private set; }
        public long TotalLatencyMs { get; private set; }
        public long MaxLatencyMs { get; private set; }
        public long TotalMemorySaves { get; private set; }
        public long TotalMemoryRecalls { get; private set; }

        private readonly ConcurrentDictionary<string, DayBucket> _days = new();
        private readonly ConcurrentDictionary<string, WeekBucket> _weeks = new();
        private readonly ConcurrentDictionary<string, MonthBucket> _months = new();
        private readonly ConcurrentDictionary<string, CapabilityBucket> _capabilities = new(StringComparer.OrdinalIgnoreCase);
        // Failure category (CS-code / "Runtime:<Type>" / coarse fallback) -> count. Powers BuildScriptFailureBreakdown().
        private readonly ConcurrentDictionary<string, long> _scriptErrorCodes = new(StringComparer.Ordinal);
        private readonly object _performanceLock = new();
        private readonly Dictionary<string, PerformanceStage> _performanceStages = new(StringComparer.Ordinal);
        private readonly List<PerformanceRunSnapshot> _recentPerformance = new();
        private long _performanceRuns;
        private long _performanceTotalMs;
        private long _performanceMaxMs;
        private long _performanceSucceeded;
        private long _performanceStopped;

        // Set when the stats file exists but could not be loaded and could not be copied aside either:
        // saving then would overwrite the only copy of the history with the empty in-memory state.
        private volatile bool savesBlocked;

        public async Task InitializeAsync()
        {
            try
            {
                if (!File.Exists(persistencePath))
                {
                    return;
                }

                string json = await ReadWithRetryAsync(persistencePath);
                var snapshot = JsonConvert.DeserializeObject<StatsSnapshot>(json)
                    ?? throw new InvalidDataException("The stats file holds no snapshot.");

                lock (_lock)
                {
                    TotalMessages = snapshot.TotalMessages;
                    TotalIterations = snapshot.TotalIterations;
                    TotalPromptTokens = snapshot.TotalPromptTokens;
                    TotalCompletionTokens = snapshot.TotalCompletionTokens;
                    TotalFlatFeePromptTokens = snapshot.TotalFlatFeePromptTokens;
                    TotalFlatFeeCompletionTokens = snapshot.TotalFlatFeeCompletionTokens;
                    TotalScriptsRun = snapshot.TotalScriptsRun;
                    TotalScriptFailures = snapshot.TotalScriptFailures;
                    TotalCapabilityCalls = snapshot.TotalCapabilityCalls;
                    TotalCapabilityFailures = snapshot.TotalCapabilityFailures;
                    TotalCapabilityConfirmationBlocks = snapshot.TotalCapabilityConfirmationBlocks;
                    TotalCapabilityDurationMs = snapshot.TotalCapabilityDurationMs;
                    TotalApiMessages = snapshot.TotalApiMessages;
                    TotalDiscordMessages = snapshot.TotalDiscordMessages;
                    TotalLatencyMs = snapshot.TotalLatencyMs;
                    MaxLatencyMs = snapshot.MaxLatencyMs;
                    TotalMemorySaves = snapshot.TotalMemorySaves;
                    TotalMemoryRecalls = snapshot.TotalMemoryRecalls;
                }

                foreach (var bucket in snapshot.Days ?? new List<DayBucket>())
                {
                    if (!string.IsNullOrWhiteSpace(bucket.Date)) _days[bucket.Date] = bucket;
                }
                foreach (var bucket in snapshot.Weeks ?? new List<WeekBucket>())
                {
                    if (!string.IsNullOrWhiteSpace(bucket.Week)) _weeks[bucket.Week] = bucket;
                }
                foreach (var bucket in snapshot.Months ?? new List<MonthBucket>())
                {
                    if (!string.IsNullOrWhiteSpace(bucket.Month)) _months[bucket.Month] = bucket;
                }
                foreach (var capability in snapshot.Capabilities ?? new List<CapabilityBucket>())
                {
                    if (!string.IsNullOrWhiteSpace(capability.Name)) _capabilities[capability.Name] = capability;
                }
                foreach (var kv in snapshot.ScriptErrorCodes ?? new Dictionary<string, long>())
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key)) _scriptErrorCodes[kv.Key] = kv.Value;
                }
                foreach (var day in snapshot.ScriptHealth ?? new List<ScriptHealthDay>())
                {
                    if (string.IsNullOrWhiteSpace(day.Date)) continue;
                    day.ColdHistogram = FitHistogram(day.ColdHistogram);
                    day.WarmHistogram = FitHistogram(day.WarmHistogram);
                    _scriptHealth[day.Date] = day;
                }
                foreach (var kv in snapshot.RepairKinds ?? new Dictionary<string, long>())
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key)) _repairKinds[kv.Key] = kv.Value;
                }
                lock (_scriptHealthLock)
                {
                    _recentScriptFailures.AddRange((snapshot.RecentScriptFailures ?? new()).TakeLast(RecentFailuresKept));
                    _slowTools.AddRange((snapshot.SlowTools ?? new()).TakeLast(SlowToolsKept));
                }
                RestoreWatch(snapshot.WatchScripts, snapshot.WatchScriptAlertAt, snapshot.WatchProviderAlertAt);
                lock (_performanceLock)
                {
                    _performanceRuns = snapshot.PerformanceRuns;
                    _performanceTotalMs = snapshot.PerformanceTotalMs;
                    _performanceMaxMs = snapshot.PerformanceMaxMs;
                    _performanceSucceeded = snapshot.PerformanceSucceeded;
                    _performanceStopped = snapshot.PerformanceStopped;
                    foreach (var kv in snapshot.PerformanceStages ?? new())
                        _performanceStages[kv.Key] = kv.Value;
                    _recentPerformance.AddRange((snapshot.RecentPerformance ?? new()).TakeLast(100));
                }
            }
            catch (Exception ex)
            {
                // The file was there but did not load. Keep it: copy it aside before any save replaces it,
                // and if even that fails, save nothing this process rather than write empty stats over it.
                if (!File.Exists(persistencePath)) return;
                string aside = $"{persistencePath}.unreadable-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
                try
                {
                    File.Copy(persistencePath, aside, overwrite: false);
                    ErrorLogger?.Invoke(ex, $"[KliveAgent] Stats did not load; the file was kept as {aside} and counting starts again.");
                }
                catch (Exception copyEx)
                {
                    savesBlocked = true;
                    ErrorLogger?.Invoke(ex, $"[KliveAgent] Stats did not load and could not be copied aside ({copyEx.Message}); stats will not be saved until a restart loads them.");
                }
            }
        }

        /// <summary>Reads the stats file, waiting out a brief lock (antivirus, backup) at start.</summary>
        private static async Task<string> ReadWithRetryAsync(string path)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return await File.ReadAllTextAsync(path);
                }
                catch (IOException) when (attempt < 4 && File.Exists(path))
                {
                    await Task.Delay(500 * attempt);
                }
            }
        }

        // ── Period keys ──
        private static string DayKey(DateTime utc) => utc.ToString("yyyy-MM-dd");
        private static string MonthKey(DateTime utc) => utc.ToString("yyyy-MM");
        private static string WeekKey(DateTime utc) =>
            $"{ISOWeek.GetYear(utc):D4}-W{ISOWeek.GetWeekOfYear(utc):D2}";

        /// <param name="flatFee">True when this turn was served by a flat-fee router (AIRouter), whose
        /// tokens are real telemetry but carry no per-token charge. Recorded alongside the ordinary
        /// counts so <c>estimatedCostUsd</c> can exclude them without distorting the token history —
        /// and, crucially, without retroactively rewriting spend that WAS billed per token.</param>
        public void Record(int promptTokens, int completionTokens, int iterations, int scripts, int scriptFailures,
            long latencyMs = 0, AgentSourceChannel channel = AgentSourceChannel.API, bool flatFee = false)
        {
            lock (_lock)
            {
                TotalMessages++;
                TotalIterations += iterations;
                TotalPromptTokens += promptTokens;
                TotalCompletionTokens += completionTokens;
                if (flatFee)
                {
                    TotalFlatFeePromptTokens += promptTokens;
                    TotalFlatFeeCompletionTokens += completionTokens;
                }
                TotalScriptsRun += scripts;
                TotalScriptFailures += scriptFailures;
                TotalLatencyMs += latencyMs;
                if (latencyMs > MaxLatencyMs) MaxLatencyMs = latencyMs;
                if (channel == AgentSourceChannel.Discord) TotalDiscordMessages++; else TotalApiMessages++;
            }

            var now = DateTime.UtcNow;
            AccumulateMessage(_days.GetOrAdd(DayKey(now), k => new DayBucket { Date = k }),
                promptTokens, completionTokens, iterations, scripts, scriptFailures, latencyMs, channel, flatFee);
            AccumulateMessage(_weeks.GetOrAdd(WeekKey(now), k => new WeekBucket { Week = k }),
                promptTokens, completionTokens, iterations, scripts, scriptFailures, latencyMs, channel, flatFee);
            AccumulateMessage(_months.GetOrAdd(MonthKey(now), k => new MonthBucket { Month = k }),
                promptTokens, completionTokens, iterations, scripts, scriptFailures, latencyMs, channel, flatFee);

            QueueSave();
        }

        private static void AccumulateMessage(MetricBucket b, int promptTokens, int completionTokens, int iterations,
            int scripts, int scriptFailures, long latencyMs, AgentSourceChannel channel, bool flatFee)
        {
            lock (b)
            {
                b.Messages++;
                b.PromptTokens += promptTokens;
                b.CompletionTokens += completionTokens;
                if (flatFee)
                {
                    b.FlatFeePromptTokens += promptTokens;
                    b.FlatFeeCompletionTokens += completionTokens;
                }
                b.Iterations += iterations;
                b.Scripts += scripts;
                b.ScriptFailures += scriptFailures;
                b.TotalLatencyMs += latencyMs;
                if (latencyMs > b.MaxLatencyMs) b.MaxLatencyMs = latencyMs;
                if (channel == AgentSourceChannel.Discord) b.DiscordMessages++; else b.ApiMessages++;
            }
        }

        public void RecordCapability(string capabilityName, bool success, bool confirmationBlocked = false, long durationMs = 0)
        {
            capabilityName = string.IsNullOrWhiteSpace(capabilityName) ? "unknown" : capabilityName.Trim();

            lock (_lock)
            {
                TotalCapabilityCalls++;
                if (!success) TotalCapabilityFailures++;
                if (confirmationBlocked) TotalCapabilityConfirmationBlocks++;
                TotalCapabilityDurationMs += durationMs;
            }

            var now = DateTime.UtcNow;
            AccumulateCapability(_days.GetOrAdd(DayKey(now), k => new DayBucket { Date = k }), success, confirmationBlocked);
            AccumulateCapability(_weeks.GetOrAdd(WeekKey(now), k => new WeekBucket { Week = k }), success, confirmationBlocked);
            AccumulateCapability(_months.GetOrAdd(MonthKey(now), k => new MonthBucket { Month = k }), success, confirmationBlocked);

            var capabilityBucket = _capabilities.GetOrAdd(capabilityName, name => new CapabilityBucket { Name = name });
            lock (capabilityBucket)
            {
                capabilityBucket.Executions++;
                if (!success) capabilityBucket.Failures++;
                if (confirmationBlocked) capabilityBucket.ConfirmationBlocks++;
                capabilityBucket.TotalDurationMs += durationMs;
                capabilityBucket.LastExecutedAt = DateTime.UtcNow;
            }

            QueueSave();
        }

        private static void AccumulateCapability(MetricBucket b, bool success, bool confirmationBlocked)
        {
            lock (b)
            {
                b.CapabilityCalls++;
                if (!success) b.CapabilityFailures++;
                if (confirmationBlocked) b.CapabilityConfirmationBlocks++;
            }
        }

        /// <summary>Records memory activity (saves / recalls) so it shows up in the time-series.
        /// Called from the memory tools the agent invokes inside scripts.</summary>
        public void RecordMemoryActivity(int saves, int recalls)
        {
            if (saves <= 0 && recalls <= 0) return;

            lock (_lock)
            {
                TotalMemorySaves += saves;
                TotalMemoryRecalls += recalls;
            }

            var now = DateTime.UtcNow;
            AccumulateMemory(_days.GetOrAdd(DayKey(now), k => new DayBucket { Date = k }), saves, recalls);
            AccumulateMemory(_weeks.GetOrAdd(WeekKey(now), k => new WeekBucket { Week = k }), saves, recalls);
            AccumulateMemory(_months.GetOrAdd(MonthKey(now), k => new MonthBucket { Month = k }), saves, recalls);

            QueueSave();
        }

        private static void AccumulateMemory(MetricBucket b, int saves, int recalls)
        {
            lock (b)
            {
                b.MemorySaves += saves;
                b.MemoryRecalls += recalls;
            }
        }

        /// <summary>Records a failed script's error category (a Roslyn id like "CS1061", "Runtime:&lt;Type&gt;",
        /// or a coarse fallback). Cheap and in-memory; persisted with the rest of the stats snapshot.
        /// Powers the agent's own GetScriptFailureBreakdown().</summary>
        public void RecordScriptError(string? category)
        {
            category = string.IsNullOrWhiteSpace(category) ? "Unknown" : category.Trim();
            _scriptErrorCodes.AddOrUpdate(category, 1, (_, c) => c + 1);
            QueueSave();
        }

        /// <summary>Stores bounded, content-free latency traces and lifetime stage totals.</summary>
        public void RecordPerformance(PerformanceRunSnapshot run)
        {
            lock (_performanceLock)
            {
                _performanceRuns++;
                _performanceTotalMs += run.DurationMs;
                _performanceMaxMs = Math.Max(_performanceMaxMs, run.DurationMs);
                if (run.Outcome == "completed") _performanceSucceeded++;
                if (run.Outcome == "stopped") _performanceStopped++;
                foreach (var (name, stage) in run.Stages)
                {
                    if (!_performanceStages.TryGetValue(name, out var total))
                        _performanceStages[name] = total = new PerformanceStage();
                    total.Count += stage.Count;
                    total.TotalMs += stage.TotalMs;
                    total.MaxMs = Math.Max(total.MaxMs, stage.MaxMs);
                }
                _recentPerformance.Add(run);
                if (_recentPerformance.Count > 100) _recentPerformance.RemoveRange(0, _recentPerformance.Count - 100);
            }
            QueueSave();
        }

        /// <summary>Adds one timing to the lifetime stage totals without counting a run: for latencies
        /// measured outside a run, such as how long a spoken turn took to start answering out loud.</summary>
        public void RecordStageSample(string stage, long durationMs)
        {
            if (string.IsNullOrWhiteSpace(stage)) return;
            lock (_performanceLock)
            {
                if (!_performanceStages.TryGetValue(stage, out var total))
                    _performanceStages[stage] = total = new PerformanceStage();
                total.Count++;
                total.TotalMs += Math.Max(0, durationMs);
                total.MaxMs = Math.Max(total.MaxMs, durationMs);
            }
            QueueSave();
        }

        public object GetPerformanceSummary()
        {
            lock (_performanceLock)
            {
                var recentDurations = _recentPerformance.Select(run => run.DurationMs).Order().ToArray();
                long Percentile(double p) => recentDurations.Length == 0 ? 0
                    : recentDurations[(int)Math.Ceiling(p * recentDurations.Length) - 1];
                return new
                {
                    measuredRuns = _performanceRuns,
                    completedRuns = _performanceSucceeded,
                    stoppedRuns = _performanceStopped,
                    failedRuns = _performanceRuns - _performanceSucceeded - _performanceStopped,
                    avgDurationMs = _performanceRuns > 0 ? Math.Round((double)_performanceTotalMs / _performanceRuns) : 0,
                    maxDurationMs = _performanceMaxMs,
                    recentP50DurationMs = Percentile(0.50),
                    recentP95DurationMs = Percentile(0.95),
                    stages = _performanceStages.OrderByDescending(kv => kv.Value.TotalMs).Select(kv => new
                    {
                        name = kv.Key, calls = kv.Value.Count, totalMs = kv.Value.TotalMs,
                        avgMs = kv.Value.Count > 0 ? Math.Round((double)kv.Value.TotalMs / kv.Value.Count) : 0,
                        maxMs = kv.Value.MaxMs
                    }).ToList(),
                    recent = _recentPerformance.AsEnumerable().Reverse().ToList()
                };
            }
        }

        private static bool IsCompileCode(string code) =>
            code == "Compile"
            || (code.Length >= 3 && code.StartsWith("CS", StringComparison.Ordinal) && char.IsDigit(code[2]));

        private void QueueSave()
        {
            lock (_saveScheduleLock)
            {
                pendingSaveTokenSource?.Cancel();
                pendingSaveTokenSource?.Dispose();
                pendingSaveTokenSource = new CancellationTokenSource();
                _ = SaveAfterDelayAsync(pendingSaveTokenSource.Token);
            }
        }

        private async Task SaveAfterDelayAsync(CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(500, cancellationToken);
                await PersistAsync();
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task PersistAsync()
        {
            if (savesBlocked) return;
            try
            {
                string? directory = Path.GetDirectoryName(persistencePath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var snapshot = new StatsSnapshot
                {
                    TotalMessages = TotalMessages,
                    TotalIterations = TotalIterations,
                    TotalPromptTokens = TotalPromptTokens,
                    TotalCompletionTokens = TotalCompletionTokens,
                    TotalFlatFeePromptTokens = TotalFlatFeePromptTokens,
                    TotalFlatFeeCompletionTokens = TotalFlatFeeCompletionTokens,
                    TotalScriptsRun = TotalScriptsRun,
                    TotalScriptFailures = TotalScriptFailures,
                    TotalCapabilityCalls = TotalCapabilityCalls,
                    TotalCapabilityFailures = TotalCapabilityFailures,
                    TotalCapabilityConfirmationBlocks = TotalCapabilityConfirmationBlocks,
                    TotalCapabilityDurationMs = TotalCapabilityDurationMs,
                    TotalApiMessages = TotalApiMessages,
                    TotalDiscordMessages = TotalDiscordMessages,
                    TotalLatencyMs = TotalLatencyMs,
                    MaxLatencyMs = MaxLatencyMs,
                    TotalMemorySaves = TotalMemorySaves,
                    TotalMemoryRecalls = TotalMemoryRecalls,
                    Days = _days.Values.OrderBy(bucket => bucket.Date).ToList(),
                    Weeks = _weeks.Values.OrderBy(bucket => bucket.Week).ToList(),
                    Months = _months.Values.OrderBy(bucket => bucket.Month).ToList(),
                    Capabilities = _capabilities.Values
                        .OrderByDescending(capability => capability.Executions)
                        .ThenBy(capability => capability.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    ScriptErrorCodes = _scriptErrorCodes.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
                    ScriptHealth = _scriptHealth.Values.OrderBy(day => day.Date, StringComparer.Ordinal).Select(Copy).ToList(),
                    RepairKinds = _repairKinds.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal)
                };
                lock (_scriptHealthLock)
                {
                    snapshot.RecentScriptFailures = _recentScriptFailures.ToList();
                    snapshot.SlowTools = _slowTools.ToList();
                }
                (snapshot.WatchScripts, snapshot.WatchScriptAlertAt, snapshot.WatchProviderAlertAt) = WatchState();
                lock (_performanceLock)
                {
                    snapshot.PerformanceRuns = _performanceRuns;
                    snapshot.PerformanceTotalMs = _performanceTotalMs;
                    snapshot.PerformanceMaxMs = _performanceMaxMs;
                    snapshot.PerformanceSucceeded = _performanceSucceeded;
                    snapshot.PerformanceStopped = _performanceStopped;
                    snapshot.PerformanceStages = _performanceStages.ToDictionary(kv => kv.Key, kv => kv.Value.Copy(), StringComparer.Ordinal);
                    snapshot.RecentPerformance = _recentPerformance.ToList();
                }

                string tempPath = persistencePath + ".tmp";
                string json = JsonConvert.SerializeObject(snapshot, Formatting.Indented);
                await File.WriteAllTextAsync(tempPath, json);

                if (File.Exists(persistencePath))
                {
                    File.Replace(tempPath, persistencePath, persistencePath + ".bak");
                }
                else
                {
                    File.Move(tempPath, persistencePath);
                }
            }
            catch (Exception ex)
            {
                ErrorLogger?.Invoke(ex, "[KliveAgent] Failed to persist stats.");
            }
        }

        /// <summary>The per-million yardstick, applied only to tokens that were actually billed that
        /// way. Flat-fee tokens are subtracted first: under a flat subscription they cost nothing
        /// marginal, so including them would invent spend that never happened.</summary>
        private static double EstimateCost(long promptTokens, long completionTokens,
            long flatFeePromptTokens = 0, long flatFeeCompletionTokens = 0)
            => Math.Max(0, promptTokens - flatFeePromptTokens) / 1_000_000.0 * PromptCostPerMillion
             + Math.Max(0, completionTokens - flatFeeCompletionTokens) / 1_000_000.0 * CompletionCostPerMillion;

        /// <summary>Projects a time bucket into the JSON shape the UI charts consume. The period key
        /// name varies (date/week/month) so day/week/month series each carry their own label.</summary>
        private static Dictionary<string, object?> ProjectBucket(string keyName, string keyValue, MetricBucket b)
        {
            return new Dictionary<string, object?>
            {
                [keyName] = keyValue,
                ["messages"] = b.Messages,
                ["promptTokens"] = b.PromptTokens,
                ["completionTokens"] = b.CompletionTokens,
                ["totalTokens"] = b.PromptTokens + b.CompletionTokens,
                ["iterations"] = b.Iterations,
                ["scripts"] = b.Scripts,
                ["scriptFailures"] = b.ScriptFailures,
                ["scriptFailureRatePct"] = b.Scripts > 0 ? Math.Round((double)b.ScriptFailures / b.Scripts * 100.0, 1) : 0.0,
                ["capabilityCalls"] = b.CapabilityCalls,
                ["capabilityFailures"] = b.CapabilityFailures,
                ["capabilityConfirmationBlocks"] = b.CapabilityConfirmationBlocks,
                ["apiMessages"] = b.ApiMessages,
                ["discordMessages"] = b.DiscordMessages,
                ["avgLatencyMs"] = b.Messages > 0 ? Math.Round((double)b.TotalLatencyMs / b.Messages, 0) : 0.0,
                ["maxLatencyMs"] = b.MaxLatencyMs,
                ["memorySaves"] = b.MemorySaves,
                ["memoryRecalls"] = b.MemoryRecalls,
                ["estimatedCostUsd"] = Math.Round(EstimateCost(b.PromptTokens, b.CompletionTokens,
                    b.FlatFeePromptTokens, b.FlatFeeCompletionTokens), 4)
            };
        }

        public object GetSummary()
        {
            long totalTokens = TotalPromptTokens + TotalCompletionTokens;
            double avgPromptPerMsg = TotalMessages > 0 ? (double)TotalPromptTokens / TotalMessages : 0;
            double avgCompletionPerMsg = TotalMessages > 0 ? (double)TotalCompletionTokens / TotalMessages : 0;
            double avgIterationsPerMsg = TotalMessages > 0 ? (double)TotalIterations / TotalMessages : 0;
            double avgLatencyMs = TotalMessages > 0 ? (double)TotalLatencyMs / TotalMessages : 0;
            double avgCapabilityDurationMs = TotalCapabilityCalls > 0 ? (double)TotalCapabilityDurationMs / TotalCapabilityCalls : 0;
            double scriptSuccessRate = TotalScriptsRun > 0 ? (double)(TotalScriptsRun - TotalScriptFailures) / TotalScriptsRun * 100 : 100;
            double capabilitySuccessRate = TotalCapabilityCalls > 0 ? (double)(TotalCapabilityCalls - TotalCapabilityFailures) / TotalCapabilityCalls * 100 : 100;

            var dailyHistory = _days.Values.OrderBy(d => d.Date)
                .Select(d => ProjectBucket("date", d.Date ?? "", d)).ToList();
            var weeklyHistory = _weeks.Values.OrderBy(w => w.Week)
                .Select(w => ProjectBucket("week", w.Week ?? "", w)).ToList();
            var monthlyHistory = _months.Values.OrderBy(m => m.Month)
                .Select(m => ProjectBucket("month", m.Month ?? "", m)).ToList();

            var topCapabilities = _capabilities.Values
                .OrderByDescending(capability => capability.Executions)
                .ThenBy(capability => capability.Name, StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .Select(capability => new
                {
                    name = capability.Name,
                    executions = capability.Executions,
                    failures = capability.Failures,
                    confirmationBlocks = capability.ConfirmationBlocks,
                    avgDurationMs = capability.Executions > 0 ? Math.Round((double)capability.TotalDurationMs / capability.Executions, 0) : 0.0,
                    lastExecutedAt = capability.LastExecutedAt
                })
                .ToList();

            var todayKey = DayKey(DateTime.UtcNow);
            _days.TryGetValue(todayKey, out var today);

            return new
            {
                lifetime = new
                {
                    messages = TotalMessages,
                    promptTokens = TotalPromptTokens,
                    completionTokens = TotalCompletionTokens,
                    totalTokens,
                    iterations = TotalIterations,
                    scripts = TotalScriptsRun,
                    scriptFailures = TotalScriptFailures,
                    capabilityCalls = TotalCapabilityCalls,
                    capabilityFailures = TotalCapabilityFailures,
                    capabilityConfirmationBlocks = TotalCapabilityConfirmationBlocks,
                    apiMessages = TotalApiMessages,
                    discordMessages = TotalDiscordMessages,
                    memorySaves = TotalMemorySaves,
                    memoryRecalls = TotalMemoryRecalls,
                    avgPromptTokensPerMessage = Math.Round(avgPromptPerMsg, 1),
                    avgCompletionTokensPerMessage = Math.Round(avgCompletionPerMsg, 1),
                    avgIterationsPerMessage = Math.Round(avgIterationsPerMsg, 2),
                    avgLatencyMs = Math.Round(avgLatencyMs, 0),
                    maxLatencyMs = MaxLatencyMs,
                    avgCapabilityDurationMs = Math.Round(avgCapabilityDurationMs, 0),
                    scriptSuccessRatePct = Math.Round(scriptSuccessRate, 1),
                    capabilitySuccessRatePct = Math.Round(capabilitySuccessRate, 1),
                    estimatedCostUsd = Math.Round(EstimateCost(TotalPromptTokens, TotalCompletionTokens,
                        TotalFlatFeePromptTokens, TotalFlatFeeCompletionTokens), 4)
                },
                today = today == null ? null : ProjectBucket("date", today.Date ?? todayKey, today),
                historyWindow = new
                {
                    firstDay = dailyHistory.FirstOrDefault()?.GetValueOrDefault("date"),
                    lastDay = dailyHistory.LastOrDefault()?.GetValueOrDefault("date"),
                    totalDays = dailyHistory.Count,
                    totalWeeks = weeklyHistory.Count,
                    totalMonths = monthlyHistory.Count
                },
                dailyHistory,
                weeklyHistory,
                monthlyHistory,
                topCapabilities,
                performance = GetPerformanceSummary()
            };
        }

        /// <summary>Flat, scalar-only stats snapshot for the agent's own consumption — safe to JSON-serialize
        /// at any depth (no nested anonymous objects / cycles). Backs ScriptGlobals.GetAgentStatsSummary().</summary>
        public AgentStatsSummary BuildFlatSummary()
        {
            var todayKey = DayKey(DateTime.UtcNow);
            _days.TryGetValue(todayKey, out var today);

            long lifeScripts = TotalScriptsRun;
            long lifeFailures = TotalScriptFailures;

            return new AgentStatsSummary
            {
                TodayUtcDate = todayKey,
                LifetimeScriptsRun = lifeScripts,
                LifetimeScriptFailures = lifeFailures,
                LifetimeScriptFailureRatePct = lifeScripts > 0 ? Math.Round((double)lifeFailures / lifeScripts * 100.0, 1) : 0.0,
                LifetimeScriptSuccessRatePct = lifeScripts > 0 ? Math.Round((double)(lifeScripts - lifeFailures) / lifeScripts * 100.0, 1) : 100.0,
                TodayScriptsRun = today?.Scripts ?? 0,
                TodayScriptFailures = today?.ScriptFailures ?? 0,
                TodayMessages = today?.Messages ?? 0,
                TodayPromptTokens = today?.PromptTokens ?? 0,
                TodayCompletionTokens = today?.CompletionTokens ?? 0,
                TodayTotalTokens = (today?.PromptTokens ?? 0) + (today?.CompletionTokens ?? 0),
                TodayIterations = today?.Iterations ?? 0,
                TodayEstimatedCostUsd = Math.Round(
                    EstimateCost(today?.PromptTokens ?? 0, today?.CompletionTokens ?? 0,
                        today?.FlatFeePromptTokens ?? 0, today?.FlatFeeCompletionTokens ?? 0), 4),
                LifetimeMessages = TotalMessages,
                LifetimeIterations = TotalIterations,
                AvgIterationsPerMessage = TotalMessages > 0 ? Math.Round((double)TotalIterations / TotalMessages, 2) : 0.0,
                LifetimePromptTokens = TotalPromptTokens,
                LifetimeCompletionTokens = TotalCompletionTokens,
                EstimatedCostUsd = Math.Round(EstimateCost(TotalPromptTokens, TotalCompletionTokens,
                    TotalFlatFeePromptTokens, TotalFlatFeeCompletionTokens), 4),
                CapabilityCalls = TotalCapabilityCalls,
                CapabilitySuccessRatePct = TotalCapabilityCalls > 0
                    ? Math.Round((double)(TotalCapabilityCalls - TotalCapabilityFailures) / TotalCapabilityCalls * 100.0, 1)
                    : 100.0,
                MemorySaves = TotalMemorySaves,
                MemoryRecalls = TotalMemoryRecalls
            };
        }

        /// <summary>Flat failure breakdown for the agent's own script runs (totals + compile/runtime split +
        /// top error codes). Scalars + a shallow list — safe to JSON-serialize. Backs
        /// ScriptGlobals.GetScriptFailureBreakdown().</summary>
        public AgentScriptFailureBreakdown BuildScriptFailureBreakdown()
        {
            var codes = _scriptErrorCodes.ToArray();
            long categorized = codes.Sum(kv => kv.Value);
            long compile = codes.Where(kv => IsCompileCode(kv.Key)).Sum(kv => kv.Value);

            // One source for the count and the rate: the per-turn totals. The error codes are written per
            // failure and the totals only when a turn ends, so they drift apart (a turn lost to an exception
            // or a restart); the split is fitted to the total, and failures without a code are shown as such.
            long total = TotalScriptFailures;
            if (categorized > total && categorized > 0)
            {
                compile = (long)Math.Round((double)compile * total / categorized);
                categorized = total;
            }

            return new AgentScriptFailureBreakdown
            {
                TotalScripts = TotalScriptsRun,
                TotalFailures = total,
                FailureRatePct = TotalScriptsRun > 0
                    ? Math.Round((double)total / TotalScriptsRun * 100.0, 1)
                    : 0.0,
                CompileFailures = compile,
                RuntimeFailures = categorized - compile,
                UncategorizedFailures = total - categorized,
                TopErrorCodes = codes
                    .OrderByDescending(kv => kv.Value)
                    .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                    .Take(10)
                    .Select(kv => new ErrorCodeCount { Code = kv.Key, Count = kv.Value })
                    .ToList()
            };
        }

        private sealed class StatsSnapshot
        {
            public long TotalMessages { get; set; }
            public long TotalIterations { get; set; }
            public long TotalPromptTokens { get; set; }
            public long TotalCompletionTokens { get; set; }
            public long TotalFlatFeePromptTokens { get; set; }
            public long TotalFlatFeeCompletionTokens { get; set; }
            public long TotalScriptsRun { get; set; }
            public long TotalScriptFailures { get; set; }
            public long TotalCapabilityCalls { get; set; }
            public long TotalCapabilityFailures { get; set; }
            public long TotalCapabilityConfirmationBlocks { get; set; }
            public long TotalCapabilityDurationMs { get; set; }
            public long TotalApiMessages { get; set; }
            public long TotalDiscordMessages { get; set; }
            public long TotalLatencyMs { get; set; }
            public long MaxLatencyMs { get; set; }
            public long TotalMemorySaves { get; set; }
            public long TotalMemoryRecalls { get; set; }
            public List<DayBucket> Days { get; set; } = new();
            public List<WeekBucket> Weeks { get; set; } = new();
            public List<MonthBucket> Months { get; set; } = new();
            public List<CapabilityBucket> Capabilities { get; set; } = new();
            public Dictionary<string, long> ScriptErrorCodes { get; set; } = new();
            public long PerformanceRuns { get; set; }
            public long PerformanceTotalMs { get; set; }
            public long PerformanceMaxMs { get; set; }
            public long PerformanceSucceeded { get; set; }
            public long PerformanceStopped { get; set; }
            public Dictionary<string, PerformanceStage> PerformanceStages { get; set; } = new();
            public List<PerformanceRunSnapshot> RecentPerformance { get; set; } = new();
            public List<ScriptHealthDay> ScriptHealth { get; set; } = new();
            public Dictionary<string, long> RepairKinds { get; set; } = new();
            public List<ScriptFailureExample> RecentScriptFailures { get; set; } = new();
            public List<SlowToolCall> SlowTools { get; set; } = new();
            public List<string> WatchScripts { get; set; } = new();
            public DateTime? WatchScriptAlertAt { get; set; }
            public DateTime? WatchProviderAlertAt { get; set; }
        }

        /// <summary>A stored histogram at today's bucket count, whatever length it was saved with.</summary>
        private static long[] FitHistogram(long[]? stored)
        {
            var fitted = new long[CompileBucketsMs.Length + 1];
            if (stored != null) Array.Copy(stored, fitted, Math.Min(stored.Length, fitted.Length));
            return fitted;
        }

        /// <summary>Shared metric fields for every time bucket (day/week/month). New fields default to
        /// 0 so older persisted snapshots deserialize cleanly.</summary>
        public abstract class MetricBucket
        {
            public long Messages { get; set; }
            public long PromptTokens { get; set; }
            public long CompletionTokens { get; set; }
            /// <summary>The subset of the token counts above that was served by a FLAT-FEE router
            /// (AIRouter), where tokens carry no per-token charge. Held separately rather than simply
            /// omitted so the token graphs stay complete while the cost estimate stays honest.</summary>
            public long FlatFeePromptTokens { get; set; }
            public long FlatFeeCompletionTokens { get; set; }
            public long Iterations { get; set; }
            public long Scripts { get; set; }
            public long ScriptFailures { get; set; }
            public long CapabilityCalls { get; set; }
            public long CapabilityFailures { get; set; }
            public long CapabilityConfirmationBlocks { get; set; }
            public long ApiMessages { get; set; }
            public long DiscordMessages { get; set; }
            public long TotalLatencyMs { get; set; }
            public long MaxLatencyMs { get; set; }
            public long MemorySaves { get; set; }
            public long MemoryRecalls { get; set; }
        }

        public class DayBucket : MetricBucket
        {
            public string? Date { get; set; }
        }

        public class WeekBucket : MetricBucket
        {
            public string? Week { get; set; }
        }

        public class MonthBucket : MetricBucket
        {
            public string? Month { get; set; }
        }

        public class CapabilityBucket
        {
            public string Name { get; set; } = string.Empty;
            public long Executions { get; set; }
            public long Failures { get; set; }
            public long ConfirmationBlocks { get; set; }
            public long TotalDurationMs { get; set; }
            public DateTime? LastExecutedAt { get; set; }
        }
    }
}
