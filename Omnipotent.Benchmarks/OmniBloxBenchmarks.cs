using System.Text;
using Omnipotent.Services.OmniBlox;
using Omnipotent.Services.OmniBlox.Agents;
using Omnipotent.Services.OmniBlox.Assets;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Insights;
using Omnipotent.Services.OmniBlox.Marketing;
using Omnipotent.Services.OmniBlox.Pipeline;
using Omnipotent.Services.OmniBlox.Roblox;

namespace Omnipotent.Benchmarks;

/// <summary>What the OmniBlox page asks for on every poll: the overview body, built and serialized.</summary>
public sealed class OmniBloxOverviewBenchmark : IBenchmark
{
    private static readonly DateTime At = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private StudioContext ctx = null!;
    private string body = "";

    public string Name => "data/omniblox/overview";
    public string DataSize => "12 games with full histories (80 cycles, 80 decisions, 40 facts each), 400 owner tasks";
    public int WarmIterations => 50;

    public Task SetupAsync(string workDirectory)
    {
        var store = new OmniBloxStore(workDirectory);
        store.Load();
        var library = new AssetLibrary(Path.Combine(workDirectory, "assets"));
        library.Open();
        Func<DateTime> clock = () => At;
        // Nothing here calls out: there is no key, no session and no model.
        var http = new RobloxHttp(new HttpClient(), clock);
        var publicApi = new RobloxPublicClient(http);
        var cloud = new RobloxCloudClient(http, () => null);
        var llm = new KliveLlmBridge(() => null);
        ctx = new StudioContext
        {
            Store = store,
            Library = library,
            Public = publicApi,
            Cloud = cloud,
            Llm = llm,
            Runner = new AgentCycleRunner(llm, clock),
            Playbook = new Playbook(store, clock),
            Telemetry = new TelemetryStore(Path.Combine(workDirectory, "telemetry.db")),
            Analytics = new AnalyticsSync(cloud, store, clock),
            Marketing = new MarketingStudio(null),
            Harvester = new AssetHarvester(library, publicApi, cloud, new AssetLabeler(llm), llm, store, clock, _ => { }),
            Web = new KliveRagWebResearch(() => null),
            Clock = clock,
            Log = _ => { },
        };
        store.Mutate(s =>
        {
            for (int i = 0; i < 12; i++) s.Games["g" + i] = Game(i);
            for (int i = 0; i < 400; i++)
                s.Studio.OwnerTasks.Add(new OwnerTask { TaskId = "t" + i, Title = Text(60, i), Detail = Text(400, i), DedupeKey = "k" + i, CreatedUtc = At.AddHours(-i), Status = i < 5 ? OwnerTaskStatus.Open : OwnerTaskStatus.Done });
        });
        return Task.CompletedTask;
    }

    private static string Text(int length, int seed)
    {
        var sb = new StringBuilder();
        while (sb.Length < length) sb.Append("step ").Append(seed + sb.Length).Append(" of the build; ");
        return sb.ToString(0, length);
    }

    private static List<string> Lines(int count, int length) => Enumerable.Range(0, count).Select(i => Text(length, i)).ToList();

    private static GameDossier Game(int n) => new()
    {
        GameId = "g" + n,
        WorkingTitle = "Game " + n,
        Stage = (GameStage)(n % 7),
        CreatedUtc = At.AddDays(-n),
        UpdatedUtc = At,
        Milestones = Enumerable.Range(0, 10).Select(i => new Milestone { MilestoneId = "m" + i, Title = Text(80, i), Done = i < 6 }).ToList(),
        Build = new BuildState { Revision = 40, LastBuildOk = true, Warnings = Lines(10, 120), MapFindings = Lines(10, 120) },
        Cycles = Enumerable.Range(0, 80).Select(i => new CycleReport
        {
            CycleId = "c" + i, Utc = At.AddHours(i - 80), Role = "builder", Outcome = "finished", Done = Text(500, i),
            Decisions = Lines(3, 150), Problems = Lines(2, 150), NextSteps = Lines(4, 120),
        }).ToList(),
        Decisions = Enumerable.Range(0, 80).Select(i => new Decision { Utc = At, What = Text(150, i), Why = Text(150, i) }).ToList(),
        KeyFacts = Enumerable.Range(0, 40).Select(i => new KeyFact { Key = "fact " + i, Text = Text(400, i), Utc = At }).ToList(),
        Stats = new LiveStats { Daily = Enumerable.Range(0, 60).Select(i => new DailyMetrics { Date = At.AddDays(i - 60), DailyActiveUsers = i, RevenueRobux = i * 3 }).ToList() },
    };

    public Task RunAsync(int iteration)
    {
        body = OmniBloxViews.Serialize(OmniBloxViews.Overview(ctx, new StudioStatus("idle", null, true, null, null, null)));
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(body)));

    public Task CleanupAsync()
    {
        ctx.Library.Dispose();
        ctx.Telemetry.Dispose();
        return Task.CompletedTask;
    }
}
