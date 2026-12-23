using System.Reflection;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;
using DemiurgeService = Omnipotent.Services.Demiurge.Demiurge;

namespace Omnipotent.Tests.Demiurge;

/// <summary>State that is only shown is answered from memory, and is always what the file says.</summary>
[Collection("DemiurgeSerial")]
public sealed class StewardRuntimeStateDisplayTests : IDisposable
{
    private const string Pid = "display";
    private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
    private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-runtime-display", Guid.NewGuid().ToString("N"));

    private StewardRuntimeStateStore NewStore(bool fromMemory = true, bool liveWake = false) =>
        new(_ => { }, root) { HasLiveWake = _ => liveWake, DisplayFromMemoryEnabled = fromMemory };

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private static string Json(object? value) => JsonConvert.SerializeObject(value);

    /// <summary>What the three display reads answer, and what they must answer: the same read off the file.</summary>
    private void AssertShowsTheFile(StewardRuntimeStateStore store, string after)
    {
        var full = store.Get(Pid);
        var shown = store.GetScheduleState(Pid);
        Assert.True(Json(full.Checkpoint.Steps.FirstOrDefault(x => x.Status == StewardStepStatus.Active)) == Json(store.GetActiveStep(Pid)), after);
        Assert.True(Json(full.Checkpoint.Steps.OrderBy(x => x.Order)) == Json(store.ListSteps(Pid)), after);
        Assert.True(Json(ScheduleParts(full)) == Json(ScheduleParts(shown)), after);
        foreach (var at in new[] { Now.AddDays(-1), Now, Now.AddMinutes(5), Now.AddDays(1) })
        {
            Assert.Equal(StewardWakeRecovery.BlockedUntil(full, "commander", at), StewardWakeRecovery.BlockedUntil(shown, "commander", at));
            Assert.Equal(full.PendingTriggers.Select(t => StewardRuntimeStateStore.EvaluateApplicability(t, full, at)),
                shown.PendingTriggers.Select(t => StewardRuntimeStateStore.EvaluateApplicability(t, shown, at)));
        }
    }

    private static object ScheduleParts(StewardRuntimeState s) => new
    {
        s.StewardID, s.Revision, s.Disposition, s.ActiveWakeLease, s.ActiveAgentWakeLeases, s.LastWakeLeaseGeneration, s.PendingTriggers, s.UpdatedAt,
        s.Health.Status, s.Health.ConsecutiveFailures, s.Health.LastSuccessAt, s.Health.LastVerifiedProgressAt,
        s.Health.LastVerifiedProgressSequence, s.Health.Circuit, s.Health.Dependencies,
        CheckpointRevision = s.Checkpoint.Revision, s.Checkpoint.GrandPlanVersion, s.Checkpoint.ActiveMilestoneIDs, CheckpointAt = s.Checkpoint.UpdatedAt,
    };

    private StewardRuntimeStateStore Filled()
    {
        var store = NewStore();
        store.QueueSteps(Pid, new[] { new StewardStep { Title = "first" }, new StewardStep { Title = "second" } });
        store.ActivateStep(Pid, "s1");
        return store;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AfterEveryChange_TheNextReadShowsIt(bool fromMemory)
    {
        var store = NewStore(fromMemory);
        Assert.Null(store.GetActiveStep(Pid));
        Assert.Empty(store.ListSteps(Pid));
        Assert.Empty(store.GetScheduleState(Pid).PendingTriggers);
        var evidence = new List<StewardEvidenceReference> { new() { Reference = "event-1", ObservedAt = Now } };
        long generation = 0;
        var changes = new (string Name, Action Do)[]
        {
            ("queue", () => store.QueueSteps(Pid, new[] { new StewardStep { Title = "one" }, new StewardStep { Title = "two" }, new StewardStep { Title = "three" } })),
            ("activate", () => store.ActivateStep(Pid, "s1")),
            ("update", () => store.UpdateStep(Pid, "s1", "open the page", "half done", "w1")),
            ("attempt", () => store.RecordAttempt(Pid, "tool:x", "x", "call x", succeeded: false, "refused", "w", "commander")),
            ("reorder", () => store.ReorderSteps(Pid, new List<string> { "s3", "s2" })),
            ("close", () => store.CloseStep(Pid, "s1", StewardStepStatus.Done, "done", evidence)),
            ("milestones", () => store.SetActiveMilestones(Pid, 3, new[] { "m1" })),
            ("dependency", () => store.RecordDependencyHealth(Pid, "Desktop", false, "Down", "down")),
            ("trigger", () => store.EnqueueTrigger(Pid, new StewardWakeTrigger { TriggerID = "t1", Payload = "later", NotBefore = DateTime.UtcNow.AddHours(1), ExpectedGrandPlanVersion = 3, RequiredActiveMilestoneIDs = { "m1" }, AllowedDispositions = { StewardExecutionDisposition.Running } })),
            ("local time", () => store.EnqueueTrigger(Pid, new StewardWakeTrigger { TriggerID = "t2", Payload = "go", CreatedAt = DateTime.Now, Priority = 5 })),
            ("lease", () => generation = store.TryAcquireWakeLease(Pid, "wake").Lease!.Generation),
            ("running", () => store.MarkWakeRunning(Pid, "wake", generation)),
            ("claim", () => Assert.True(store.TryClaimNextTrigger(Pid, "wake", generation).Claimed)),
            ("acknowledge", () => Assert.True(store.AcknowledgeTrigger(Pid, "t2", "wake", generation, succeeded: true).Applied)),
            ("agent lease", () => store.TryAcquireAgentWakeLease(Pid, "w1", "agent-wake")),
            ("release", () => store.ReleaseWakeLease(Pid, "wake", generation)),
            ("disposition", () => store.SetDisposition(Pid, StewardExecutionDisposition.Paused)),
            ("remove trigger", () => store.RemoveTrigger(Pid, "t1")),
            ("failure", () => store.RecordExecutionFailure(Pid, new StewardExecutionFailure(), openCircuit: true, circuitRetryAt: DateTime.UtcNow.AddMinutes(9))),
            ("failure fields", () => { var h = store.GetScheduleState(Pid).Health; Assert.Equal((1, StewardCircuitStatus.Open), (h.ConsecutiveFailures, h.Circuit.Status)); Assert.NotNull(h.Circuit.RetryAt); }),
            ("success", () => store.RecordExecutionSuccess(Pid, verifiedProgressSequence: 7)),
            ("success fields", () => { var h = store.GetScheduleState(Pid).Health; Assert.Equal((0, StewardCircuitStatus.Closed, 7L), (h.ConsecutiveFailures, h.Circuit.Status, h.LastVerifiedProgressSequence)); Assert.NotNull(h.LastSuccessAt); Assert.NotNull(h.LastVerifiedProgressAt); }),
        };
        foreach (var (name, change) in changes)
        {
            change();
            AssertShowsTheFile(store, name);
            AssertShowsTheFile(NewStore(fromMemory), name + ", second store");
        }
        Assert.Equal("event-1", Assert.Single(store.ListSteps(Pid).Single(x => x.StepID == "s1").Evidence).Reference);
    }

    [Fact]
    public void ChangingWhatWasReturned_OrWhatAChangeReturned_ChangesNothingShown()
    {
        var store = Filled();
        store.EnqueueTrigger(Pid, new StewardWakeTrigger { Payload = "go", RequiredActiveMilestoneIDs = { "m1" } });
        store.RecordDependencyHealth(Pid, "Desktop", false, "Down", "down");
        Assert.True(store.TryAcquireWakeLease(Pid, "wake").Acquired);
        var changed = store.CloseStep(Pid, "s1", StewardStepStatus.Done, "done",
            new List<StewardEvidenceReference> { new() { Reference = "event-1" } });
        changed.State.Checkpoint.Steps[0].Title = "changed";
        changed.State.Checkpoint.Steps[0].Evidence[0].Reference = "changed";
        changed.State.PendingTriggers[0].Payload = "changed";
        changed.State.PendingTriggers[0].RequiredActiveMilestoneIDs.Clear();
        changed.State.ActiveWakeLease!.WakeID = "changed";
        AssertShowsTheFile(store, "change result");

        store.ListSteps(Pid)[0].Evidence.Clear();
        store.ListSteps(Pid)[0].Title = "changed";
        var shown = store.GetScheduleState(Pid);
        shown.PendingTriggers[0].RequiredActiveMilestoneIDs.Clear();
        shown.PendingTriggers.Clear();
        shown.Health.Dependencies["Desktop"].Healthy = true;
        shown.Health.Circuit.Status = StewardCircuitStatus.Open;
        shown.ActiveWakeLease!.WakeID = "changed";
        shown.Checkpoint.ActiveMilestoneIDs.Add("changed");
        AssertShowsTheFile(store, "read result");
    }

    /// <summary>The copies are written by hand: a new list or object on these types needs a line in Copy.</summary>
    [Fact]
    public void CopiedTypes_HoldNoReferenceTheCopyWouldShare()
    {
        static string[] References(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite && !p.PropertyType.IsValueType && p.PropertyType != typeof(string)).Select(p => p.Name).Order().ToArray();
        Assert.Equal(new[] { nameof(StewardStep.Evidence) }, References(typeof(StewardStep)));
        Assert.Equal(new[] { nameof(StewardWakeTrigger.AllowedDispositions), nameof(StewardWakeTrigger.RequiredActiveMilestoneIDs) }, References(typeof(StewardWakeTrigger)));
        Assert.Empty(References(typeof(StewardEvidenceReference)));
        Assert.Empty(References(typeof(StewardWakeLease)));
        Assert.Empty(References(typeof(StewardCircuitBreakerState)));
        Assert.Empty(References(typeof(StewardDependencyHealth)));
    }

    [Fact]
    public void AnUnchangedFile_IsNotReadAgain()
    {
        var store = Filled();
        using (new FileStream(store.GetStatePath(Pid), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal("first", store.GetActiveStep(Pid)!.Title);
            // What decides about wakes, leases and plans still needs the file.
            Assert.Throws<InvalidDataException>(() => store.Get(Pid));
            Assert.Throws<InvalidDataException>(() => store.HasOpenSteps(Pid));
            Assert.Throws<InvalidDataException>(() => store.ListPendingTriggers(Pid));
        }
    }

    [Fact]
    public void AnOutsideChange_OfTheSameLength_IsShownAtOnce_AndASettledFileIsKept()
    {
        var store = Filled();
        string path = store.GetStatePath(Pid);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"first\"", "\"FIRST\""));
        Assert.Equal("FIRST", store.GetActiveStep(Pid)!.Title);
        // Within the settling time a second change is seen even with the same time and length.
        var time = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"FIRST\"", "\"fIRST\""));
        File.SetLastWriteTimeUtc(path, time);
        Assert.Equal("fIRST", store.GetActiveStep(Pid)!.Title);

        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        Assert.Equal("fIRST", store.GetActiveStep(Pid)!.Title);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal("fIRST", store.GetActiveStep(Pid)!.Title);

        File.Delete(path);
        Assert.Null(store.GetActiveStep(Pid));
        Assert.Empty(store.GetScheduleState(Pid).PendingTriggers);
    }

    [Fact]
    public void ADamagedFile_ThrowsWhileAWakeIsLive_AndIsRebuiltOtherwise_NeverAnsweredFromMemory()
    {
        var store = NewStore(liveWake: true);
        store.QueueSteps(Pid, new[] { new StewardStep { Title = "first" } });
        store.SetDisposition(Pid, StewardExecutionDisposition.Paused);
        Assert.Single(store.ListSteps(Pid));
        File.WriteAllText(store.GetStatePath(Pid), "{ \"Disposition\": ");
        Assert.Throws<InvalidDataException>(() => store.ListSteps(Pid));
        Assert.Throws<InvalidDataException>(() => store.GetScheduleState(Pid));
        Assert.Throws<InvalidDataException>(() => store.GetActiveStep(Pid));

        store.HasLiveWake = _ => false;
        Assert.Empty(store.ListSteps(Pid));
        // The fleet list's summary follows the rebuilt state too.
        Assert.Equal(StewardExecutionDisposition.Running, store.GetSummary(Pid).Disposition);
    }

    [Fact]
    public void ASalvagedState_IsShown_AndInvalidatesPagesCachedBefore()
    {
        var store = Filled();
        store.SetDisposition(Pid, StewardExecutionDisposition.Paused);
        var page = CacheFillProbe.Fill(() => store.GetSummary(Pid));
        string path = store.GetStatePath(Pid);
        var document = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path));
        document["Disposition"] = "NoSuchDisposition";
        File.WriteAllText(path, document.ToString());

        Assert.Equal("first", store.GetActiveStep(Pid)!.Title);
        Assert.Equal(store.Get(Pid).Disposition, store.GetSummary(Pid).Disposition);
        Assert.False(page.StillValid());
        AssertShowsTheFile(store, "salvaged");
    }

    [Fact]
    public void AFailedSave_LeavesTheOldStateShown()
    {
        var store = Filled();
        string path = store.GetStatePath(Pid);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) // no delete sharing: the swap fails
        {
            if (!OperatingSystem.IsWindows()) return;
            Assert.ThrowsAny<Exception>(() => store.UpdateStep(Pid, "s1", "never saved", null, null));
            Assert.Null(store.GetActiveStep(Pid)!.NextConcreteAction);
        }
        AssertShowsTheFile(store, "failed save");
    }

    [Fact]
    public void TextTheFileCannotHold_IsShownAsStored()
    {
        var store = NewStore();
        store.QueueSteps(Pid, new[] { new StewardStep { Title = "broken \ud83d emoji" } });
        AssertShowsTheFile(store, "lone surrogate");
        Assert.Equal("broken \ufffd emoji", store.ListSteps(Pid)[0].Title);
    }

    [Fact]
    public void DisplayReads_AreCacheableAndInvalidatedByAWrite()
    {
        var store = Filled();
        foreach (Action read in new Action[] { () => store.ListSteps(Pid), () => store.GetActiveStep(Pid), () => store.GetScheduleState(Pid) })
        {
            var page = CacheFillProbe.Fill(read);
            Assert.True(page.WouldBeCached());
            Assert.True(page.StillValid());
            store.EnqueueTrigger(Pid, new StewardWakeTrigger { Payload = "go" });
            Assert.False(page.StillValid());
        }
    }

    [Fact]
    public async Task ReadersDuringWrites_NeverGoBack_AndSeeEveryFinishedWrite()
    {
        var store = Filled();
        long finished = 0;
        var writer = Task.Run(() =>
        {
            for (int i = 0; i < 40; i++)
                Volatile.Write(ref finished, store.EnqueueTrigger(Pid, new StewardWakeTrigger { TriggerID = "t" + i, Payload = "go" }).State.Revision);
        });
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            long last = 0;
            do
            {
                long floor = Math.Max(last, Volatile.Read(ref finished));
                var state = store.GetScheduleState(Pid);
                Assert.True(state.Revision >= floor);
                last = state.Revision;
                Thread.Sleep(1);
            }
            while (!writer.IsCompleted);
        })).Append(writer));
        Assert.Equal(40, store.GetScheduleState(Pid).PendingTriggers.Count);
        AssertShowsTheFile(store, "after the writes");
    }

    [Theory]
    [InlineData("sleeping")]
    [InlineData("later")]
    [InlineData("stale")]
    [InlineData("claimed")]
    [InlineData("held")]
    [InlineData("working")]
    [InlineData("circuit open")]
    public void TheSchedule_IsTheSameFromMemoryAndFromTheFile(string situation)
    {
        var svc = new DemiurgeService();
        void Set(string name, object value) => typeof(DemiurgeService).GetProperty(name)!.SetValue(svc, value);
        Set(nameof(DemiurgeService.Store), new StewardStore(_ => { }));
        Set(nameof(DemiurgeService.EventLog), new StewardEventLogStore(_ => { }));
        Set(nameof(DemiurgeService.Digests), new StewardDigestStore(_ => { }));
        Set(nameof(DemiurgeService.RuntimeState), NewStore());
        Set(nameof(DemiurgeService.Settings), new StewardSettingsStore());
        Set(nameof(DemiurgeService.Activity), new StewardAgentActivityTracker());
        Set(nameof(DemiurgeService.Gates), new StewardGateManager(svc.EventLog, _ => { }));
        Set(nameof(DemiurgeService.SubAgents), new StewardSubAgentManager(svc.Store, svc.EventLog));
        Set(nameof(DemiurgeService.WakeAdmission), new StewardWakeAdmission(() => 1));
        Set(nameof(DemiurgeService.CommanderRunner), new StewardCommanderRunner(svc));
        Set(nameof(DemiurgeService.SubAgentRunner), new StewardSubAgentRunner(svc));
        var steward = svc.Store.CreateSteward("Shop", "Run a shop", 100, 10, 5, 5);
        steward.Status = StewardStatus.Active;
        svc.Store.SaveSteward(steward);
        string id = steward.StewardID;
        var state = svc.RuntimeState;
        DateTime now = DateTime.UtcNow;
        svc.EventLog.Append(new StewardEvent { StewardID = id, AgentID = "commander", Type = StewardEventTypes.CommanderWake, Author = "system", Text = "woke", Timestamp = now.AddMinutes(-4) });
        if (situation == "later") state.EnqueueTrigger(id, new StewardWakeTrigger { Payload = "go", NotBefore = now.AddMinutes(3) });
        if (situation == "stale") state.EnqueueTrigger(id, new StewardWakeTrigger { Payload = "go", ExpiresAt = now });
        if (situation == "held") state.RecordDependencyHealth(id, StewardWakeRecovery.DependencyKey("commander"), false, "Down", "down", now.AddMinutes(9));
        if (situation == "circuit open") state.OpenCircuit(id, "x", "failing");
        if (situation is "claimed" or "working")
        {
            long generation = state.TryAcquireWakeLease(id, "wake").Lease!.Generation;
            if (situation == "claimed")
            {
                state.EnqueueTrigger(id, new StewardWakeTrigger { Payload = "go" });
                Assert.True(state.TryClaimNextTrigger(id, "wake", generation).Claimed);
                state.ReleaseWakeLease(id, "wake", generation);
            }
        }

        string fromMemory = Json(StewardSchedule.Describe(svc, id, now));
        state.DisplayFromMemoryEnabled = false;
        Assert.Equal(Json(StewardSchedule.Describe(svc, id, now)), fromMemory);
        Assert.Contains(situation is "held" or "working" ? situation : situation == "circuit open" ? "held" : "sleeping", fromMemory);
    }
}
