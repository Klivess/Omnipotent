using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

/// <summary>What the runtime-state store hands out is the caller's own, although it is no longer cloned.</summary>
[Collection("DemiurgeSerial")]
public sealed class StewardRuntimeStateCopyTests : IDisposable
{
    private const string Pid = "copies";
    private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-runtime-copies", Guid.NewGuid().ToString("N"));

    private StewardRuntimeStateStore NewStore() => new(_ => { }, root) { HasLiveWake = _ => false };

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private static string Json(object? value) => JsonConvert.SerializeObject(value);

    private StewardRuntimeStateStore Filled()
    {
        var store = NewStore();
        store.QueueSteps(Pid, new[] { new StewardStep { Title = "first" }, new StewardStep { Title = "second" } });
        store.ActivateStep(Pid, "s1");
        store.UpsertVerifiedFact(Pid, new StewardVerifiedFact { Key = "k", Value = "2026-01-02T03:04:05Z" });
        store.RecordFailedApproach(Pid, new StewardFailedApproach { Key = "dead", Approach = "a", Outcome = "o" });
        for (int i = 0; i < 5; i++)
            store.RecordAttempt(Pid, "tool:x", "x", "call x", succeeded: false, "refused", "w", "commander");
        store.RecordDependencyHealth(Pid, "Desktop", false, "Down", "down");
        store.EnqueueTrigger(Pid, new StewardWakeTrigger { Payload = "go" });
        Assert.True(store.TryAcquireWakeLease(Pid, "wake").Acquired);
        Assert.True(store.TryAcquireAgentWakeLease(Pid, "worker", "agent-wake").Acquired);
        return store;
    }

    [Fact]
    public void Get_EqualsTheClonedCopyItUsedToReturn()
    {
        var state = Filled().Get(Pid);
        var cloned = JsonConvert.DeserializeObject<StewardRuntimeState>(Json(state))!;

        Assert.Equal(Json(cloned), Json(state));
        Assert.True(state.Health.Dependencies.ContainsKey("DESKTOP"));
        Assert.True(cloned.Health.Dependencies.ContainsKey("DESKTOP"));
        Assert.False(state.ActiveAgentWakeLeases.ContainsKey("WORKER"));
        Assert.Equal("2026-01-02T03:04:05Z", Assert.Single(state.Checkpoint.VerifiedFacts).Value);
    }

    [Fact]
    public void ChangingWhatAReadReturned_ChangesNothingStored()
    {
        var store = Filled();
        string before = Json(store.Get(Pid));

        var state = store.Get(Pid);
        state.Disposition = StewardExecutionDisposition.Archived;
        state.ActiveWakeLease = null;
        state.Checkpoint.Steps.Clear();
        state.Checkpoint.VerifiedFacts[0].Value = "changed";
        store.ListSteps(Pid)[0].Title = "changed";
        store.GetActiveStep(Pid)!.Title = "changed";
        store.GetAttempt(Pid, "tool:x")!.Count = 99;
        store.GetFreshVerifiedFacts(Pid)[0].Value = "changed";
        store.GetActiveFailedApproaches(Pid)[0].Outcome = "changed";
        store.GetRepeatedFailures(Pid).ForEach(x => x.Count = 99);
        store.ListPendingTriggers(Pid)[0].Payload = "changed";
        store.ListWithActiveWakeLeases().Single(x => x.StewardID == Pid).ActiveWakeLease!.WakeID = "changed";

        Assert.Equal(before, Json(store.Get(Pid)));
        Assert.Equal(StewardExecutionDisposition.Running, store.GetSummary(Pid).Disposition);
    }

    [Fact]
    public void ChangingWhatAWriteReturned_ChangesNothingStored_AndTheNextReadShowsTheWrite()
    {
        var store = NewStore();
        var lease = store.TryAcquireWakeLease(Pid, "wake");
        lease.Lease!.WakeID = "changed";
        Assert.Equal("wake", lease.State.ActiveWakeLease!.WakeID);
        lease.State.ActiveWakeLease = null;
        Assert.Equal("wake", store.Get(Pid).ActiveWakeLease!.WakeID);

        var milestones = store.SetActiveMilestones(Pid, 3, new[] { "m1" });
        Assert.Equal(Json(store.Get(Pid)), Json(milestones.State));
        milestones.State.Checkpoint.ActiveMilestoneIDs.Add("m2");
        Assert.Equal(new[] { "m1" }, store.Get(Pid).Checkpoint.ActiveMilestoneIDs);
        Assert.Equal(new[] { "m1" }, store.GetSummary(Pid).ActiveMilestoneIDs);
    }

    [Fact]
    public void TheEvidenceACallerPassed_IsNotTheOneInTheReturnedState()
    {
        var store = NewStore();
        store.QueueSteps(Pid, new[] { new StewardStep { Title = "first" } });
        var evidence = new StewardEvidenceReference { Reference = "event-1" };
        var closed = store.CloseStep(Pid, "s1", StewardStepStatus.Done, "done", new List<StewardEvidenceReference> { evidence });
        evidence.Reference = "changed";
        Assert.Equal("event-1", Assert.Single(closed.State.Checkpoint.Steps[0].Evidence).Reference);
    }

    [Fact]
    public void AnOutsideChange_ADamagedFileAndARestart_AreSeenByTheNextRead()
    {
        var store = Filled();
        string path = store.GetStatePath(Pid);
        Assert.Equal(Json(store.Get(Pid)), Json(NewStore().Get(Pid)));

        File.WriteAllText(path, File.ReadAllText(path).Replace("\"first\"", "\"FIRST\""));
        Assert.Equal("FIRST", store.GetActiveStep(Pid)!.Title);

        File.WriteAllText(path, "{ \"Disposition\": ");
        Assert.Empty(store.Get(Pid).Checkpoint.Steps);
        Assert.Single(Directory.GetFiles(root, "*.corrupt-*"));
    }

    [Fact]
    public async Task ReadersAndWritersAtOnce_LoseNoWriteAndSeeNoHalfState()
    {
        var store = NewStore();
        store.QueueSteps(Pid, new[] { new StewardStep { Title = "first" } });
        var writers = Enumerable.Range(0, 4).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < 10; i++)
                store.RecordAttempt(Pid, "tool:x", "x", "call x", succeeded: true, "ok", "w" + w, "commander");
        }));
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            long last = 0;
            for (int i = 0; i < 50; i++)
            {
                var state = store.Get(Pid);
                Assert.True(state.Revision >= last);
                last = state.Revision;
                Assert.Single(state.Checkpoint.Steps).Title = "changed";
            }
        }));
        await Task.WhenAll(writers.Concat(readers));
        Assert.Equal(40, store.GetAttempt(Pid, "tool:x")!.Count);
        Assert.Equal("first", store.ListSteps(Pid)[0].Title);
    }
}
