using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

public class StewardOverviewMaterializerTests
{
    [Fact]
    public async Task LoadsSavedResponseWithoutBuildingOverviewOnRequest()
    {
        string directory = Path.Combine(Path.GetTempPath(), "overview_snapshot_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string body = "{\"liveAt\":\"" + DateTime.UtcNow.ToString("O") +
                "\",\"range\":{\"key\":\"24h\"},\"stewards\":[],\"series\":[],\"execution\":{}}";
            await File.WriteAllTextAsync(Path.Combine(directory, "overview-24h.json"), body);
            var materializer = new StewardOverviewMaterializer(new StewardOverviewService(null!),
                snapshotDirectory: directory);

            await materializer.LoadAsync();

            Assert.Equal(body, materializer.Get("24h"));
            Assert.Null(materializer.Get("1h"));
            Assert.Throws<ArgumentException>(() => materializer.Get("bogus"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task IgnoresStaleSavedResponse()
    {
        string directory = Path.Combine(Path.GetTempPath(), "overview_snapshot_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string body = "{\"liveAt\":\"" + DateTime.UtcNow.AddHours(-1).ToString("O") +
                "\",\"range\":{\"key\":\"24h\"},\"stewards\":[],\"series\":[],\"execution\":{}}";
            await File.WriteAllTextAsync(Path.Combine(directory, "overview-24h.json"), body);
            var materializer = new StewardOverviewMaterializer(new StewardOverviewService(null!),
                snapshotDirectory: directory);
            await materializer.LoadAsync();
            Assert.Null(materializer.Get("24h"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task APassPublishesEachRangeUnderItsOwnLiveAt_AndTheSavedCopyIsTheSameText()
    {
        string root = Path.Combine(Path.GetTempPath(), "overview_snapshot_" + Guid.NewGuid().ToString("N"));
        string directory = Path.Combine(root, "RouteSnapshots");
        using var cts = new CancellationTokenSource();
        try
        {
            var overview = OverviewOverOneSteward(root);
            var materializer = new StewardOverviewMaterializer(overview, snapshotDirectory: directory);
            DateTime before = DateTime.UtcNow;
            materializer.Start(cts.Token);
            // The ranges are built in this order, so the last one being there means all are.
            for (int attempt = 0; attempt < 500 && materializer.Get("7d") == null; attempt++) await Task.Delay(20);
            cts.Cancel();
            DateTime after = DateTime.UtcNow;

            var reloaded = new StewardOverviewMaterializer(new StewardOverviewService(null!), snapshotDirectory: directory);
            await reloaded.LoadAsync();
            foreach (string range in new[] { "1h", "24h", "7d" })
            {
                string? json = materializer.Get(range);
                Assert.NotNull(json);
                var body = JObject.Parse(json!);
                Assert.InRange(((DateTime)body["liveAt"]!).ToUniversalTime(), before, after);
                Assert.Equal(range, (string?)body["range"]!["key"]);
                Assert.Equal("Overview pass", (string?)body["stewards"]![0]!["name"]);
                Assert.Equal(json, await File.ReadAllTextAsync(Path.Combine(directory, $"overview-{range}.json")));
                Assert.Equal(json, reloaded.Get(range));
            }
        }
        finally
        {
            cts.Cancel();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task APassThatCannotBeSavedIsReportedAndNotPublished()
    {
        string root = Path.Combine(Path.GetTempPath(), "overview_snapshot_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string notADirectory = Path.Combine(root, "RouteSnapshots");
        await File.WriteAllTextAsync(notADirectory, "a file where the directory should be");
        using var cts = new CancellationTokenSource();
        try
        {
            var logged = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var materializer = new StewardOverviewMaterializer(OverviewOverOneSteward(root), logged.Enqueue, notADirectory);
            materializer.Start(cts.Token);
            for (int attempt = 0; attempt < 500 && logged.Count < 3; attempt++) await Task.Delay(20);
            cts.Cancel();

            Assert.Equal(3, logged.Count);
            Assert.Null(materializer.Get("1h"));
            Assert.Null(materializer.Get("24h"));
            Assert.Null(materializer.Get("7d"));
        }
        finally
        {
            cts.Cancel();
            Directory.Delete(root, recursive: true);
        }
    }

    private static StewardOverviewService OverviewOverOneSteward(string root)
    {
        var store = new StewardStore(_ => { }, Path.Combine(root, "stewards.json"));
        store.CreateSteward("Overview pass", "Outcome", 10, 0, 0, 1);
        var events = new StewardEventLogStore(_ => { });
        var budgets = new StewardBudgetLedger(store, events,
            new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { });
        var parent = new Omnipotent.Services.Demiurge.Demiurge();
        void Set(string property, object value) => parent.GetType().GetProperty(property)!.SetValue(parent, value);
        Set("Store", store);
        Set("Budget", budgets);
        Set("Analytics", new StewardAnalyticsService(store, budgets, events,
            new StewardSubAgentManager(store, events), new StewardCouncilStore(_ => { })));
        Set("Activity", new StewardAgentActivityTracker());
        Set("RuntimeState", new StewardRuntimeStateStore(_ => { }, Path.Combine(root, "runtime")));
        Set("Gates", new StewardGateManager(events, _ => { }));
        Set("Digests", new StewardDigestStore(_ => { }));
        Set("Observables", new StewardObservableStore(_ => { }));
        return new StewardOverviewService(parent);
    }
}
