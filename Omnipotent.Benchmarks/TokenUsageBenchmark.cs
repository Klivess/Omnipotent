using System.Text;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Benchmarks;

/// <summary>The last hour of a Steward's model spend, as the overview and analytics pages ask for it.</summary>
public sealed class TokenUsageLastHourBenchmark(bool fresh = false, bool all = false) : IBenchmark
{
    private const int Records = 100_000;
    private static readonly DateTime End = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private StewardTokenUsageStore store = null!;
    private string json = "";

    public string Name => "data/demiurge/token-usage-" + (fresh ? "first-read-" : "") + (all ? "all" : "last-hour");
    public string DataSize => $"{Records:N0} journalled turns, one a minute";
    public int WarmIterations => 15;

    public async Task SetupAsync(string workDirectory)
    {
        OmniPaths.GlobalPaths.DemiurgeDirectory = workDirectory;
        store = new StewardTokenUsageStore(_ => { });
        var text = new StringBuilder();
        for (int i = 0; i < Records; i++)
            text.Append(JsonConvert.SerializeObject(new StewardTokenUsageRecord
            {
                Sequence = i + 1, UsageID = i.ToString("x32"), StewardID = "bench", WakeID = (i / 40).ToString("x32"),
                OccurredAt = End.AddMinutes(i - Records), RecordedAt = End.AddMinutes(i - Records), AgentID = "commander",
                Source = "commander", Operation = "turn", Model = "bench/model", PromptTokens = 120_000, CompletionTokens = 800,
                CachedPromptTokens = 110_000, CacheMetricsAvailable = true, CostUsd = 0.01, CostBasis = "provisional",
            })).Append('\n');
        await File.WriteAllTextAsync(Path.Combine(workDirectory, "AnalyticsUsage", "bench.usage.jsonl"), text.ToString());
    }

    public Task RunAsync(int iteration)
    {
        if (fresh) store = new StewardTokenUsageStore(_ => { }); // as after a restart
        json = JsonConvert.SerializeObject(store.EnumerateRange("bench", all ? End.AddMinutes(-Records) : End.AddHours(-1), all ? DateTime.UtcNow.AddYears(1) : End));
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(json)));
    public Task CleanupAsync() => Task.CompletedTask;
}
