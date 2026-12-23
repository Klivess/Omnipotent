using System.Text;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Benchmarks;

/// <summary>Seven Active Stewards with state files of 50 to 890 KB, the sizes on the live server.</summary>
internal static class StateFleet
{
    internal static readonly DateTime At = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly int[] Kilobytes = [50, 420, 490, 590, 630, 780, 890];
    internal static readonly string[] Ids = Kilobytes.Select(kb => $"state{kb:000}").ToArray();
    internal const string Size = "7 Stewards, state files of 50, 420, 490, 590, 630, 780 and 890 KB, 40 steps each, up to 300 queued triggers";

    /// <summary>A service with what the overview and the schedule read, and nothing running.</summary>
    internal static async Task<Demiurge> CreateAsync(string work)
    {
        OmniPaths.GlobalPaths.DemiurgeDirectory = work;
        var store = new StewardStore(_ => { });
        var events = new StewardEventLogStore(_ => { });
        var agents = new StewardSubAgentManager(store, events);
        var budgets = new StewardBudgetLedger(store, events,
            new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { });
        var states = new StewardRuntimeStateStore(_ => { }, Path.Combine(work, "RuntimeState"));
        var parent = new Demiurge();
        void Set(string property, object value) => typeof(Demiurge).GetProperty(property)!.SetValue(parent, value);
        Set("Store", store);
        Set("EventLog", events);
        Set("SubAgents", agents);
        Set("Budget", budgets);
        Set("RuntimeState", states);
        Set("Analytics", new StewardAnalyticsService(store, budgets, events, agents, new StewardCouncilStore(_ => { })));
        Set("Activity", new StewardAgentActivityTracker());
        Set("Gates", new StewardGateManager(events, _ => { }));
        Set("Digests", new StewardDigestStore(_ => { }));
        Set("Observables", new StewardObservableStore(_ => { }));
        Set("Settings", new StewardSettingsStore(_ => { }));
        Set("GrandPlans", new StewardGrandPlanStore(_ => { }));
        Set("Artifacts", new StewardArtifactStore(_ => { }, Path.Combine(work, "Artifacts")));
        Set("Files", new StewardFileStore(new StewardFileStoreOptions
        {
            VolumesRoot = Path.Combine(work, "Volumes"), MetadataRoot = Path.Combine(work, "FileMetadata"), MinimumFreeDiskBytes = 0,
        }));
        Set("WakeAdmission", new StewardWakeAdmission(() => 4));
        Set("CommanderRunner", new StewardCommanderRunner(parent));
        Set("SubAgentRunner", new StewardSubAgentRunner(parent));
        Set("Stories", new StewardStoryStore(directory: Path.Combine(work, "Stories")));
        Set("Story", new StewardStoryService(parent));

        for (int i = 0; i < Ids.Length; i++)
        {
            var steward = store.CreateSteward("Steward " + i, new string('g', 600), 100, 10, 0, 6, Ids[i]);
            steward.Status = StewardStatus.Active;
            store.SaveSteward(steward);
            string path = states.GetStatePath(Ids[i]);
            await File.WriteAllTextAsync(path, Document(Ids[i], Kilobytes[i] * 1024));
            // As a file that has been there for a while, not one changed a moment ago.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        }
        return parent;
    }

    private static string Document(string id, int bytes)
    {
        bool small = bytes < 100 * 1024;
        var state = new StewardRuntimeState { StewardID = id, Revision = 1, UpdatedAt = At };
        state.Checkpoint.UpdatedAt = At;
        state.Checkpoint.Revision = 7;
        for (int i = 0; i < 40; i++)
            state.Checkpoint.Steps.Add(new StewardStep
            {
                StepID = "s" + i, Title = "Step " + i, Order = i, CreatedAt = At, UpdatedAt = At,
                Status = i == 0 ? StewardStepStatus.Active : i < 20 ? StewardStepStatus.Queued : StewardStepStatus.Done,
                NextConcreteAction = i < 20 ? new string('n', 120) : null,
            });
        for (int i = 0; i < (small ? 5 : bytes / 3000); i++)
            state.PendingTriggers.Add(new StewardWakeTrigger
            {
                TriggerID = "t" + i, Kind = StewardWakeTriggerKind.Stimulus, Payload = new string('p', 150), CreatedAt = At, NotBefore = At.AddMinutes(5),
            });
        for (int i = 0; i < (small ? 5 : 100); i++)
            state.Checkpoint.Attempts.Add(new StewardAttempt
            {
                AttemptKey = "tool:" + i, ToolName = "tool", Summary = new string('s', 100), Count = 2,
                FirstAt = At, LastAt = At, LastOutcome = new string('o', 180), LastSucceeded = true,
            });
        int facts = small ? 10 : 250;
        for (int i = 0; i < facts; i++)
            state.Checkpoint.VerifiedFacts.Add(new StewardVerifiedFact
            {
                FactID = "f" + i, Key = "fact." + i, VerifiedAt = At,
                Evidence = { new StewardEvidenceReference { Reference = "event-" + i, ObservedAt = At } },
            });
        // The facts take up whatever is left, as they do on the server.
        int each = Math.Max(0, (bytes - JsonConvert.SerializeObject(state, Formatting.Indented).Length) / facts);
        foreach (var fact in state.Checkpoint.VerifiedFacts) fact.Value = new string('v', each);
        return JsonConvert.SerializeObject(state, Formatting.Indented);
    }

    internal static string Digest(object? value) => Harness.Digest(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value)));
}

/// <summary>The active step of each Steward, as the overview, the story and the chat reply ask for it.</summary>
public sealed class StateActiveStepBenchmark : IBenchmark
{
    private Demiurge parent = null!;
    private readonly List<StewardStep?> steps = new();

    public string Name => "data/demiurge/state-active-step";
    public string DataSize => StateFleet.Size;
    public int WarmIterations => 100;
    public async Task SetupAsync(string workDirectory) => parent = await StateFleet.CreateAsync(workDirectory);

    public Task RunAsync(int iteration)
    {
        steps.Clear();
        foreach (string id in StateFleet.Ids) steps.Add(parent.RuntimeState.GetActiveStep(id));
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(StateFleet.Digest(steps));
    public Task CleanupAsync() => Task.CompletedTask;
}

/// <summary>/demiurge/schedule once for each Steward.</summary>
public sealed class StateScheduleBenchmark : IBenchmark
{
    private Demiurge parent = null!;
    private readonly List<StewardScheduleSnapshot> schedules = new();

    public string Name => "data/demiurge/state-schedule";
    public string DataSize => StateFleet.Size;
    public int WarmIterations => 50;
    public async Task SetupAsync(string workDirectory) => parent = await StateFleet.CreateAsync(workDirectory);

    public Task RunAsync(int iteration)
    {
        schedules.Clear();
        foreach (string id in StateFleet.Ids) schedules.Add(StewardSchedule.Describe(parent, id, StateFleet.At.AddMinutes(1)));
        return Task.CompletedTask;
    }

    /// <summary>Each agent's line; the router and capacity figures belong to the machine, not to the state.</summary>
    public Task<string> OutputDigestAsync() => Task.FromResult(StateFleet.Digest(schedules.Select(s => new { s.Now, s.Agents, s.WaitingForKlives })));
    public Task CleanupAsync() => Task.CompletedTask;
}

/// <summary>The fleet overview built for its three ranges with one shared pass, as the 10-second refresh does.</summary>
public sealed class StateOverviewBenchmark : IBenchmark
{
    private static readonly string[] Ranges = ["1h", "24h", "7d"];
    private StewardOverviewService overview = null!;
    private readonly List<StewardOverviewSnapshot> pages = new();

    public string Name => "data/demiurge/state-overview";
    public string DataSize => StateFleet.Size + ", three ranges";
    public int WarmIterations => 50;

    public async Task SetupAsync(string workDirectory)
    {
        overview = new StewardOverviewService(await StateFleet.CreateAsync(workDirectory));
        // The historical part is built in the background; a normal pass finds it ready.
        DateTime giveUp = DateTime.UtcNow.AddSeconds(45);
        while (Ranges.Any(range => overview.Get(range).HistoricalLoading))
        {
            if (DateTime.UtcNow > giveUp) throw new TimeoutException("The overview's historical part was not built in time.");
            await Task.Delay(100);
        }
    }

    public Task RunAsync(int iteration)
    {
        pages.Clear();
        var pass = new StewardOverviewService.LivePass();
        foreach (string range in Ranges) pages.Add(overview.Get(range, pass));
        return Task.CompletedTask;
    }

    /// <summary>What the pages show of each Steward's state.</summary>
    public Task<string> OutputDigestAsync() => Task.FromResult(StateFleet.Digest(pages.Select(page => page.Stewards
        .OrderBy(s => s.StewardID, StringComparer.Ordinal)
        .Select(s => new { s.StewardID, s.Status, s.ExecutionDisposition, s.ExecutionHealth, s.Blocker, s.CurrentWork, s.CurrentWorkSource, s.CurrentWorkAt }))));
    public Task CleanupAsync() => Task.CompletedTask;
}
