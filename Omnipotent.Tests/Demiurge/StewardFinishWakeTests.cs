using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

/// <summary>The end of a wake (success, trigger, lease) goes in one save and leaves the state that three saves left.</summary>
[Collection("DemiurgeSerial")]
public sealed class StewardFinishWakeTests : IDisposable
{
    private const string Pid = "finish";
    private const string Wake = "wake";
    private static readonly DateTime At = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-finish-wake", Guid.NewGuid().ToString("N"));

    private StewardRuntimeStateStore NewStore(string folder = "a") => new(_ => { }, Path.Combine(root, folder)) { HasLiveWake = _ => false };

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private static string FileOf(StewardRuntimeStateStore store) => File.ReadAllText(store.GetStatePath(Pid));

    /// <summary>A Steward with a failure behind it, two triggers and a running wake that claimed the first.</summary>
    private static long Fill(StewardRuntimeStateStore store, DateTime? circuitRetryAt = null)
    {
        store.QueueSteps(Pid, new[] { new StewardStep { Title = "first" } }, At);
        store.RecordDependencyHealth(Pid, StewardWakeRecovery.DependencyKey("commander"), false, "Down", "down", nowUtc: At);
        store.RecordDependencyHealth(Pid, StewardProviderFailure.DependencyKey, false, "Busy", "busy", nowUtc: At);
        store.RecordDependencyHealth(Pid, "desktop/commander", false, "Down", "down", nowUtc: At);
        store.EnqueueTrigger(Pid, new StewardWakeTrigger { TriggerID = "t1", Payload = "go", Priority = 5, CreatedAt = At }, nowUtc: At);
        store.EnqueueTrigger(Pid, new StewardWakeTrigger { TriggerID = "t2", Payload = "later", CreatedAt = At }, nowUtc: At);
        long generation = store.TryAcquireWakeLease(Pid, Wake, nowUtc: At).Lease!.Generation;
        Assert.Equal("t1", store.TryClaimNextTrigger(Pid, Wake, generation, nowUtc: At).Trigger!.TriggerID);
        store.RecordExecutionFailure(Pid, new StewardExecutionFailure { Code = "old", OccurredAt = At },
            openCircuit: circuitRetryAt.HasValue, circuitRetryAt: circuitRetryAt, nowUtc: At);
        return generation;
    }

    [Theory]
    [InlineData(true, 42L, "t1", true, Wake, null)]
    [InlineData(true, null, "t1", true, Wake, null)]
    [InlineData(true, 42L, null, true, Wake, null)]
    [InlineData(false, null, "t1", false, Wake, null)]      // a failed wake
    [InlineData(false, null, null, false, Wake, null)]
    [InlineData(false, null, "t1", true, Wake, null)]       // the progress could not be read
    [InlineData(true, 42L, "gone", true, Wake, null)]       // the trigger is no longer there
    [InlineData(true, 42L, "t2", true, Wake, null)]         // a trigger this wake did not claim
    [InlineData(true, 42L, "t1", true, "another", null)]    // the lease belongs to another wake
    [InlineData(false, null, "t1", false, "another", null)] // nothing to change
    [InlineData(true, 42L, "t1", true, Wake, -5)]           // the provider's pause is over
    [InlineData(true, 42L, "t1", true, Wake, 5)]            // the provider's pause still runs, and stays
    public void OneSave_LeavesTheStateThatThreeSavesLeft(bool success, long? progress, string? trigger, bool completed,
        string wake, int? circuitMinutes)
    {
        DateTime now = At.AddMinutes(30);
        var together = NewStore("a");
        var apart = NewStore("b");
        long generation = Fill(together, circuitMinutes is { } m ? now.AddMinutes(m) : null);
        File.Copy(together.GetStatePath(Pid), apart.GetStatePath(Pid));

        bool recorded = success
            && apart.RecordExecutionSuccess(Pid, progress, nowUtc: now, providerAgentID: "commander").Applied;
        bool acknowledged = trigger != null
            && apart.AcknowledgeTrigger(Pid, trigger, wake, generation, completed, nowUtc: now).Applied;
        bool released = apart.ReleaseWakeLease(Pid, wake, generation, nowUtc: now).Applied;

        var result = together.FinishWake(Pid, wake, generation, success, progress, trigger, completed, now);

        Assert.Equal(new StewardWakeFinishResult(recorded, acknowledged, released), result);
        Assert.Equal(wake == Wake, result.LeaseReleased);
        Assert.Equal(FileOf(apart), FileOf(together)); // every field, the revision included
        Assert.Equal(JsonConvert.SerializeObject(apart.Get(Pid)), JsonConvert.SerializeObject(NewStore("a").Get(Pid)));
        Assert.Equal(JsonConvert.SerializeObject(apart.GetSummary(Pid)), JsonConvert.SerializeObject(together.GetSummary(Pid)));
    }

    [Fact]
    public void AFailedSave_ChangesNothing_AndTheNextTryFinishesTheWake()
    {
        var store = NewStore();
        long generation = Fill(store);
        string before = FileOf(store);
        // Held open like this, the file can be read but not replaced: the save stops just before its rename.
        using (new FileStream(store.GetStatePath(Pid), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var thrown = Record.Exception(() => { store.FinishWake(Pid, Wake, generation, true, 42, "t1", completed: true); });
            Assert.True(thrown is IOException or UnauthorizedAccessException, thrown?.ToString() ?? "nothing thrown");
        }
        Assert.Equal(before, FileOf(store));

        // As after a kill at that moment: the wake still holds its lease and its trigger, which is what recovery looks for.
        var restarted = NewStore();
        var state = restarted.Get(Pid);
        Assert.Equal(Wake, state.ActiveWakeLease!.WakeID);
        Assert.Equal(Wake, state.PendingTriggers.Single(t => t.TriggerID == "t1").ClaimedByWakeID);
        Assert.Equal("old", state.Health.LastFailure!.Code);

        // A failure that came in meanwhile survives the second try, which leaves the success out.
        restarted.RecordExecutionFailure(Pid, new StewardExecutionFailure { Code = "newer" });
        Assert.Equal(new StewardWakeFinishResult(false, true, true),
            restarted.FinishWake(Pid, Wake, generation, false, 42, "t1", completed: true));
        state = restarted.Get(Pid);
        Assert.Null(state.ActiveWakeLease);
        Assert.Equal("t2", Assert.Single(state.PendingTriggers).TriggerID);
        Assert.Equal("newer", state.Health.LastFailure!.Code);
        Assert.Null(state.Health.LastVerifiedProgressSequence);
    }

    [Fact]
    public void ALateTry_LeavesTheNextWakeAlone()
    {
        var store = NewStore();
        long generation = Fill(store);
        store.FinishWake(Pid, Wake, generation, true, 42, "t1", completed: false);
        long next = store.TryAcquireWakeLease(Pid, "wake-2").Lease!.Generation;
        Assert.Equal("t1", store.TryClaimNextTrigger(Pid, "wake-2", next).Trigger!.TriggerID);
        string before = FileOf(store);

        Assert.Equal(new StewardWakeFinishResult(false, false, false),
            store.FinishWake(Pid, Wake, generation, false, null, "t1", completed: true));

        Assert.Equal(before, FileOf(store));
    }

    [Fact]
    public async Task OtherChangesAtTheSameTime_AreKept()
    {
        var store = NewStore();
        long generation = Fill(store);
        await Task.WhenAll(
            Task.Run(() => Assert.True(store.FinishWake(Pid, Wake, generation, true, 42, "t1", completed: true).LeaseReleased)),
            Task.Run(() =>
            {
                for (int i = 0; i < 10; i++) store.EnqueueTrigger(Pid, new StewardWakeTrigger { TriggerID = "n" + i, Payload = "new " + i });
            }));
        var state = store.Get(Pid);
        Assert.Null(state.ActiveWakeLease);
        Assert.DoesNotContain(state.PendingTriggers, t => t.TriggerID == "t1");
        Assert.Equal(10, state.PendingTriggers.Count(t => t.TriggerID.StartsWith('n')));
    }
}
