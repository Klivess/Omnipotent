using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Benchmarks;

/// <summary>
/// One background pass of the fleet overview: all three ranges built, serialised, saved and published.
/// The pass has no entry point of its own, so each iteration starts a materializer and waits for its last
/// range; the short waits between looks add CPU time (the same before and after), so compare time and allocation.
/// </summary>
public sealed class OverviewPassBenchmark : IBenchmark
{
    private const int Stewards = 40, Metrics = 12, Samples = 200;
    private static readonly string[] Ranges = ["1h", "24h", "7d"];
    private StewardOverviewService overview = null!;
    private StewardOverviewMaterializer last = null!;
    private string work = "";

    public string Name => "data/demiurge/overview-pass";
    public string DataSize => $"{Stewards} Stewards, {Metrics} observables of {Samples} samples each, three ranges";
    public int WarmIterations => 20;

    public async Task SetupAsync(string workDirectory)
    {
        work = workDirectory;
        OmniPaths.GlobalPaths.DemiurgeDirectory = workDirectory;
        var store = new StewardStore(_ => { });
        var events = new StewardEventLogStore(_ => { });
        var budgets = new StewardBudgetLedger(store, events,
            new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { });
        var parent = new Demiurge();
        void Set(string property, object value) => typeof(Demiurge).GetProperty(property)!.SetValue(parent, value);
        Set("Store", store);
        Set("Budget", budgets);
        Set("Analytics", new StewardAnalyticsService(store, budgets, events,
            new StewardSubAgentManager(store, events), new StewardCouncilStore(_ => { })));
        Set("Activity", new StewardAgentActivityTracker());
        Set("RuntimeState", new StewardRuntimeStateStore(_ => { }, Path.Combine(workDirectory, "RuntimeState")));
        Set("Gates", new StewardGateManager(events, _ => { }));
        Set("Digests", new StewardDigestStore(_ => { }));
        Set("Observables", new StewardObservableStore(_ => { }));

        // Samples sit 10 minutes off every range's edge, so none crosses one while the benchmark runs.
        DateTime now = DateTime.UtcNow;
        for (int s = 0; s < Stewards; s++)
        {
            string id = $"bench{s:00}";
            store.CreateSteward($"Steward {s}", new string('g', 600), 100, 10, 0, 6, id);
            var observables = Enumerable.Range(0, Metrics).Select(m => new StewardObservable
            {
                ObservableID = $"metric{m}", StewardID = id, Name = $"Metric {m}", NumericValue = m, ObservedAt = now,
                Validity = ObservableValidity.Valid, SourceKind = ObservableSourceKind.System,
                History = Enumerable.Range(0, Samples).Select(i => new ObservableSample
                    { Timestamp = now.AddMinutes(-10 - 60 * (Samples - 1 - i)), NumericValue = i, UpdatedBy = "commander" }).ToList(),
            }).ToList();
            await File.WriteAllTextAsync(Path.Combine(workDirectory, "Observables", id + ".observables.json"),
                JsonConvert.SerializeObject(observables));
            store.SetResultSelection(id, new StewardResultSelection
                { ObservableID = "metric0", Direction = "higher", Rationale = "Goal outcome" }, userPin: false);
        }

        overview = new StewardOverviewService(parent);
        // The historical part is built in the background; a normal pass finds it ready.
        DateTime giveUp = DateTime.UtcNow.AddSeconds(45);
        while (Ranges.Any(range => overview.Get(range).HistoricalLoading))
        {
            if (DateTime.UtcNow > giveUp) throw new TimeoutException("The overview's historical part was not built in time.");
            await Task.Delay(100);
        }
    }

    public async Task RunAsync(int iteration)
    {
        using var stop = new CancellationTokenSource();
        last = new StewardOverviewMaterializer(overview, message => throw new InvalidOperationException(message),
            Path.Combine(work, "RouteSnapshots", iteration.ToString()));
        last.Start(stop.Token);
        long started = Environment.TickCount64;
        await Task.Run(() =>
        {
            while (last.Get("7d") == null) // the last range of a pass
            {
                if (Environment.TickCount64 - started > 30_000) throw new TimeoutException("The overview pass did not finish.");
                Thread.SpinWait(5_000);
            }
        });
        stop.Cancel();
    }

    /// <summary>Everything the pages show except the times, which move with the clock.</summary>
    public Task<string> OutputDigestAsync()
    {
        var text = new StringBuilder();
        foreach (string range in Ranges)
        {
            var body = JObject.Parse(last.Get(range)!);
            foreach (JProperty property in body.Properties()) text.Append(property.Name).Append(',');
            foreach (JToken row in body["stewards"]!)
                text.Append(row["stewardID"]).Append('|').Append(row["name"]).Append('|').Append(row["result"]!["value"]).Append('|')
                    .Append(row["result"]!["history"]!.Count()).Append('|').Append(row["resultOptions"]!.Count()).Append(';');
        }
        return Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(text.ToString())));
    }

    public Task CleanupAsync() => Task.CompletedTask;
}
