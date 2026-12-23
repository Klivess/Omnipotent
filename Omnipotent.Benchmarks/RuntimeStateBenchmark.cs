using System.Text;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Benchmarks;

/// <summary>One read of a Steward's runtime state, as the runners make several times in every model turn.</summary>
public sealed class RuntimeStateGetBenchmark : IBenchmark
{
    private static readonly DateTime At = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private StewardRuntimeStateStore store = null!;
    private StewardRuntimeState state = null!;

    public string Name => "data/demiurge/runtime-state-get";
    public string DataSize => "one state file: 120 facts, 120 attempts, 40 steps, 40 dead ends, 3 x 128 fingerprints";
    public int WarmIterations => 300;

    public Task SetupAsync(string workDirectory)
    {
        store = new StewardRuntimeStateStore(_ => { }, workDirectory);
        var full = new StewardRuntimeState { StewardID = "bench", Revision = 1, UpdatedAt = At };
        full.Checkpoint.UpdatedAt = At;
        for (int i = 0; i < 120; i++)
        {
            full.Checkpoint.VerifiedFacts.Add(new StewardVerifiedFact
            {
                FactID = "f" + i, Key = "fact." + i, Value = new string('v', 120), VerifiedAt = At,
                Evidence = { new StewardEvidenceReference { Reference = "event-" + i, ObservedAt = At } },
            });
            full.Checkpoint.Attempts.Add(new StewardAttempt
            {
                AttemptKey = "tool:" + i, ToolName = "tool", Summary = new string('s', 100), Count = 2,
                FirstAt = At, LastAt = At, LastOutcome = new string('o', 180), LastSucceeded = true,
            });
        }
        for (int i = 0; i < 40; i++)
        {
            full.Checkpoint.Steps.Add(new StewardStep
            {
                StepID = "s" + i, Title = "Step " + i, Order = i, CreatedAt = At, UpdatedAt = At,
                Status = i == 0 ? StewardStepStatus.Active : StewardStepStatus.Queued,
            });
            full.Checkpoint.FailedApproaches.Add(new StewardFailedApproach
            {
                ApproachID = "a" + i, Key = "dead." + i, Approach = new string('a', 100), Outcome = new string('o', 200),
                AttemptCount = 1, FirstAttemptedAt = At, LastAttemptedAt = At,
            });
        }
        foreach (string actor in new[] { "commander", "worker-1", "worker-2" })
            full.Checkpoint.RecentSuccessfulFingerprints[actor] =
                Enumerable.Range(0, 128).Select(i => i.ToString("x64")).ToList();
        return File.WriteAllTextAsync(store.GetStatePath("bench"), JsonConvert.SerializeObject(full, Formatting.Indented));
    }

    public Task RunAsync(int iteration)
    {
        state = store.Get("bench");
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync() =>
        Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(state))));
    public Task CleanupAsync() => Task.CompletedTask;
}
