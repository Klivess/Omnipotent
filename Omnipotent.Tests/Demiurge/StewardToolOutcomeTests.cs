using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

/// <summary>A finished tool call leaves its success and its attempt in one save, with the state two saves would leave.</summary>
[Collection("DemiurgeSerial")]
public sealed class StewardToolOutcomeTests : IDisposable
{
    private const string Pid = "outcomes";
    private static readonly DateTime At = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-tool-outcomes", Guid.NewGuid().ToString("N"));

    private StewardRuntimeStateStore NewStore(string folder = "a") => new(_ => { }, Path.Combine(root, folder)) { HasLiveWake = _ => false };

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private static StewardActionCheckpoint Success(string fingerprint) => new()
    {
        ActionID = fingerprint, Fingerprint = fingerprint, Kind = "tool-result", Summary = "did " + fingerprint, ToolName = "x",
    };

    private static StewardToolAttempt Attempt(string key, bool succeeded = true, string? outcome = "said so") =>
        new(key, "x", "call " + key, succeeded, outcome, "wake", "commander");

    private static StewardAttempt? RecordAttempt(StewardRuntimeStateStore store, StewardToolAttempt a, DateTime now) =>
        store.RecordAttempt(Pid, a.Key, a.ToolName, a.Summary, a.Succeeded, a.Outcome, a.WakeID, a.AgentID, now);

    /// <summary>Fills one store with a step in progress and copies its file to the other.</summary>
    private (StewardRuntimeStateStore Together, StewardRuntimeStateStore Apart) Twins()
    {
        var together = NewStore("a");
        var apart = NewStore("b");
        together.QueueSteps(Pid, new[] { new StewardStep { Title = "first" }, new StewardStep { Title = "second" } }, At);
        together.ActivateStep(Pid, "s1", At);
        File.Copy(together.GetStatePath(Pid), apart.GetStatePath(Pid), overwrite: true);
        return (together, apart);
    }

    [Theory]
    [InlineData("commander")]
    [InlineData("worker-1")]
    public void OneSave_LeavesTheStateThatTwoSavesLeft(string actor)
    {
        var (together, apart) = Twins();
        for (int i = 0; i < StewardRuntimeStateStore.MaxAttempts + 30; i++)
        {
            DateTime now = At.AddMinutes(i);
            // New and repeated successes, failures without one, a repeated intent, and calls outside the ledger.
            var success = i % 4 == 3 ? null : Success("fp-" + i / 2);
            var attempt = i % 7 == 6 ? null : Attempt("key-" + (i % 5 == 0 ? 0 : i), succeeded: success != null, new string('o', i * 7));

            var (novel, previous) = together.RecordToolOutcome(Pid, actor, success, attempt, now);

            bool novelApart = success != null && apart.TryRecordNovelSuccessfulAction(Pid, actor, success, nowUtc: now).Applied;
            var previousApart = attempt == null ? null : RecordAttempt(apart, attempt, now);
            Assert.Equal(novelApart, novel);
            Assert.Equal(JsonConvert.SerializeObject(previousApart), JsonConvert.SerializeObject(previous));
            Assert.Equal(File.ReadAllText(apart.GetStatePath(Pid)), File.ReadAllText(together.GetStatePath(Pid)));
        }
        Assert.Equal(StewardRuntimeStateStore.MaxAttempts, together.Get(Pid).Checkpoint.Attempts.Count);
        // As after a restart.
        Assert.Equal(JsonConvert.SerializeObject(apart.Get(Pid)), JsonConvert.SerializeObject(NewStore("a").Get(Pid)));
    }

    [Fact]
    public void NothingNew_IsNotSaved()
    {
        var store = NewStore();
        Assert.True(store.RecordToolOutcome(Pid, "commander", Success("one"), null, At).Novel);
        string before = File.ReadAllText(store.GetStatePath(Pid));

        Assert.False(store.RecordToolOutcome(Pid, "commander", Success("one"), null, At.AddHours(1)).Novel);
        Assert.False(store.RecordToolOutcome(Pid, "commander", null, null, At.AddHours(1)).Novel);
        Assert.False(store.RecordToolOutcome(Pid, "commander", null, Attempt(" "), At.AddHours(1)).Novel);

        Assert.Equal(before, File.ReadAllText(store.GetStatePath(Pid)));
    }

    [Fact]
    public void AFailedSave_IsReportedForANewSuccess_AndPassedOverForAnAttemptAlone()
    {
        var store = NewStore();
        store.RecordToolOutcome(Pid, "commander", Success("one"), Attempt("k"), At);
        string before = File.ReadAllText(store.GetStatePath(Pid));
        using (new FileStream(store.GetStatePath(Pid), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var thrown = Record.Exception(() => { store.RecordToolOutcome(Pid, "commander", Success("two"), Attempt("k"), At); });
            Assert.True(thrown is IOException or UnauthorizedAccessException, thrown?.ToString() ?? "nothing thrown");
            Assert.Equal((false, null), store.RecordToolOutcome(Pid, "commander", Success("one"), Attempt("k"), At));
            Assert.Equal((false, null), store.RecordToolOutcome(Pid, "commander", null, Attempt("k"), At));
        }
        Assert.Equal(before, File.ReadAllText(store.GetStatePath(Pid)));
        Assert.True(store.RecordToolOutcome(Pid, "commander", Success("two"), Attempt("k"), At).Novel);
    }

    [Fact]
    public void AnUnreadableState_IsReportedForASuccess_AndPassedOverForAnAttemptAlone()
    {
        var store = NewStore();
        store.RecordToolOutcome(Pid, "commander", Success("one"), Attempt("k"), At);
        using var held = new FileStream(store.GetStatePath(Pid), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.ThrowsAny<Exception>(() => { store.RecordToolOutcome(Pid, "commander", Success("one"), Attempt("k"), At); });
        Assert.Equal((false, null), store.RecordToolOutcome(Pid, "commander", null, Attempt("k"), At));
    }

    [Fact]
    public async Task CallsAtTheSameTime_AllCount()
    {
        var store = NewStore();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 10; i++)
                Assert.True(store.RecordToolOutcome(Pid, "worker-" + worker, Success($"{worker}-{i}"), Attempt("shared", succeeded: false)).Novel);
        })));
        Assert.Equal(40, store.GetAttempt(Pid, "shared")!.FailureCount);
        Assert.All(store.Get(Pid).Checkpoint.RecentSuccessfulFingerprints.Values, x => Assert.Equal(10, x.Count));
    }

    [Fact]
    public void TheWarningComesOnTheThirdFailure_AndASuccessIsJudgedWithoutTheAddedNote()
    {
        var store = NewStore();
        const string args = "{\"url\":\"https://example.com/\"}";
        (bool Novel, string? RepeatWarning) Call(CommanderToolResult result, string? summary = "call", string note = "") =>
            StewardWorkProgress.RecordOutcome(store, Pid, "commander", "web_fetch", args, result, summary, result.ResultText + note, "wake");

        var failed = new CommanderToolResult("refused") { Succeeded = false };
        Assert.Equal((false, null), Call(failed));
        Assert.Equal((false, null), Call(failed));
        var third = Call(failed);
        Assert.False(third.Novel);
        Assert.StartsWith("REPEAT", third.RepeatWarning);

        // Outside the ledger: the success counts, the row stays.
        Assert.Equal((true, null), Call(new CommanderToolResult("page one"), summary: null));
        Assert.Equal(3, Assert.Single(store.Get(Pid).Checkpoint.Attempts).Count);
        // The same result again with a different note is still the same success.
        Assert.Equal((false, null), Call(new CommanderToolResult("page one"), note: "\nnote 7"));
        Assert.Equal("page one\nnote 7", Assert.Single(store.Get(Pid).Checkpoint.Attempts).LastOutcome);
    }
}
