using System.Reflection;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Benchmarks;

/// <summary>What the Commander writes down around one successful tool call: the call, the new success with its
/// attempt, and the result. The tool itself does nothing.</summary>
public sealed class ToolCallBookkeepingBenchmark : IBenchmark
{
    private const string Steward = "bench";
    private static readonly DateTime At = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    // Both records in one save where the code has that, as two saves where it has not.
    private static readonly MethodInfo? Together = typeof(StewardWorkProgress).GetMethod("RecordOutcome");
    private StewardRuntimeStateStore states = null!;
    private StewardEventLogStore events = null!;
    private int calls;

    public string Name => "demiurge/tool-call-bookkeeping";
    public string DataSize => "one state file of about 600 KB, 90 attempts, 40 steps, 3 x 128 fingerprints; event log on disk";
    public int WarmIterations => 60;

    public Task SetupAsync(string workDirectory)
    {
        OmniPaths.GlobalPaths.DemiurgeDirectory = workDirectory;
        events = new StewardEventLogStore(_ => { });
        states = new StewardRuntimeStateStore(_ => { }, Path.Combine(workDirectory, "RuntimeState"));
        var full = new StewardRuntimeState { StewardID = Steward, Revision = 1, UpdatedAt = At };
        full.Checkpoint.UpdatedAt = At;
        for (int i = 0; i < 90; i++)
            full.Checkpoint.Attempts.Add(new StewardAttempt
            {
                AttemptKey = "tool:" + i, ToolName = "tool", Summary = new string('s', 100), Count = 2,
                FirstAt = At, LastAt = At.AddMinutes(i), LastOutcome = new string('o', 180), LastSucceeded = true,
            });
        for (int i = 0; i < 40; i++)
            full.Checkpoint.Steps.Add(new StewardStep
            {
                StepID = "s" + i, Title = "Step " + i, Order = i, CreatedAt = At, UpdatedAt = At,
                Status = i == 0 ? StewardStepStatus.Active : StewardStepStatus.Queued,
            });
        for (int i = 0; i < 250; i++)
            full.Checkpoint.VerifiedFacts.Add(new StewardVerifiedFact
            {
                FactID = "f" + i, Key = "fact." + i, Value = new string('v', 1_700), VerifiedAt = At,
                Evidence = { new StewardEvidenceReference { Reference = "event-" + i, ObservedAt = At } },
            });
        foreach (string actor in new[] { "commander", "worker-1", "worker-2" })
            full.Checkpoint.RecentSuccessfulFingerprints[actor] =
                Enumerable.Range(0, 128).Select(i => i.ToString("x64")).ToList();
        return File.WriteAllTextAsync(states.GetStatePath(Steward), JsonConvert.SerializeObject(full, Formatting.Indented));
    }

    public Task RunAsync(int iteration)
    {
        int n = calls++;
        string args = $"{{\"command\":\"step {n}\"}}";
        var result = new CommanderToolResult("line " + n + "\n" + new string('r', 2_000));
        Append(StewardEventTypes.ToolCall, "calls run_shell", args, n);
        if (Together != null)
            Together.Invoke(null, [states, Steward, "commander", "run_shell", args, result, "run_shell(step)", result.ResultText, "wake"]);
        else
        {
            StewardWorkProgress.RecordIfNovel(states, Steward, "commander", "run_shell", args, result);
            states.RecordAttempt(Steward, StewardAttemptKey.For("run_shell", args), "run_shell", "run_shell(step)",
                result.Succeeded, result.ResultText, "wake", "commander");
        }
        Append(StewardEventTypes.ToolResult, result.ResultText, "{\"succeeded\":true}", n);
        return Task.CompletedTask;
    }

    private void Append(string type, string text, string payload, int n) => events.Append(new StewardEvent
    {
        StewardID = Steward, WakeID = "wake", AgentID = "commander", Author = "commander", Type = type,
        Text = text, ToolName = "run_shell", ToolCallId = "call-" + n, PayloadJson = payload,
    });

    public Task<string> OutputDigestAsync()
    {
        var state = states.Get(Steward);
        return Task.FromResult(StateFleet.Digest(new
        {
            state.Revision,
            Checkpoint = state.Checkpoint.Revision,
            state.Checkpoint.RecentSuccessfulFingerprints,
            LastSuccess = state.Checkpoint.LastSuccessfulAction?.Summary,
            Attempts = state.Checkpoint.Attempts.Select(x => new { x.AttemptKey, x.Summary, x.Count, x.FailureCount, x.LastOutcome }),
            Steps = state.Checkpoint.Steps.Select(x => new { x.StepID, x.Attempts, x.LastAttemptOutcome }),
            Events = events.GetLastSequence(Steward),
        }));
    }

    public Task CleanupAsync() => Task.CompletedTask;
}
