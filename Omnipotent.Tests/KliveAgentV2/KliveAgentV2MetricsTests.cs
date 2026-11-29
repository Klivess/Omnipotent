using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveAgent.V2;

namespace Omnipotent.Tests.KliveAgentV2;

/// <summary>
/// The numbers v2 is judged on (29 Nov 2026): every run's outcome and cost in a journal, the pushes Klives
/// needed, cache and failure rates, and the goal suite's per-goal results. The audit that led to v2 had to
/// rebuild these by hand from 60 transcripts.
/// </summary>
public sealed class KliveAgentV2MetricsTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "kav2-metrics-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(directory, recursive: true); } catch { }
    }

    private static V2RunState Run(string outcome, int steps = 4, int prompt = 40_000, int cached = 36_000, params (string Code, bool Ok, string? Kind)[] calls)
    {
        var state = new V2RunState { Outcome = outcome, Steps = steps, PromptTokens = prompt, CachedTokens = cached, CompletionTokens = 900 };
        foreach (var (code, ok, kind) in calls)
            state.Calls.Add(new AgentScriptResult { Code = code, Success = ok, FailureKind = kind });
        return state;
    }

    [Fact]
    public void TheJournal_KeepsEveryRun_AndReadsWhatAnotherWriterAppended()
    {
        string path = Path.Combine(directory, "goals.jsonl");
        var journal = new V2GoalJournal(path);
        var t0 = new DateTime(2026, 11, 29, 9, 0, 0, DateTimeKind.Utc);
        journal.Append(V2GoalJournal.RecordOf("c1", "Join voice channel 1463678795113300000", Run("partial"), goal: true, background: false, 60_000, null, t0));

        var other = new V2GoalJournal(path);
        other.Append(V2GoalJournal.RecordOf("c1", "then fucking confirm", Run("done"), true, false, 30_000, other.LastFor("c1"), t0.AddMinutes(5)));

        var all = journal.Since(t0.AddDays(-1));
        Assert.Equal(2, all.Count);
        Assert.False(all[0].Pushed);
        Assert.True(all[1].Pushed);   // came minutes after an unfinished run in the same conversation
        Assert.Equal("done", journal.LastFor("c1")!.Outcome);
        Assert.Null(journal.LastFor("c2"));
    }

    [Fact]
    public void ARecord_CountsFailuresByTool_AndLeavesHeldActionsOut()
    {
        var state = Run("needs_you", calls: new (string, bool, string?)[]
        {
            ("call_route GET /klivebot/status", true, null),
            ("call_route POST /klivebot/voice", false, "runtime"),
            ("var vnext = client.UseVoiceNext();", false, "compile"),
            ("call_route DELETE /klivecloud/item", false, "held"),
        });
        state.VerifierRefusals = 1;
        state.TextOnlyNudges = 2;

        var record = V2GoalJournal.RecordOf("c9", new string('x', 400), state, true, false, 12_345, null, DateTime.UtcNow);

        Assert.Equal(4, record.ToolCalls);
        Assert.Equal(2, record.ToolFailures);
        Assert.Equal(1, record.FailuresByTool["call_route"]);
        Assert.Equal(1, record.FailuresByTool["run_csharp"]);
        Assert.True(record.Asked);
        Assert.Equal(1, record.VerifierRefusals);
        Assert.Equal(2, record.TextNudges);
        Assert.Equal(161, record.Request.Length);   // first 160 characters and an ellipsis
    }

    [Fact]
    public void TheStats_SayHowGoalsEnded_HowLongTheyTook_AndTheCacheRate()
    {
        var t0 = new DateTime(2026, 11, 29, 9, 0, 0, DateTimeKind.Utc);
        var records = new List<V2GoalRecord>
        {
            V2GoalJournal.RecordOf("a", "How many strategies are deployed?", Run("done", 3), true, false, 20_000, null, t0),
            V2GoalJournal.RecordOf("b", "Join voice", Run("done", 9), true, false, 150_000, null, t0.AddMinutes(1)),
            V2GoalJournal.RecordOf("c", "Post to Tumblr", Run("blocked", 12, calls: new (string, bool, string?)[] { ("call_route POST /tumblr/post", false, "runtime") }), true, false, 400_000, null, t0.AddMinutes(2)),
            V2GoalJournal.RecordOf("d", "thanks", Run("done", 1, 30_000, 0), false, false, 2_000, null, t0.AddMinutes(3)),
        };

        var stats = JObject.FromObject(V2GoalJournal.BuildStats(records, 30));

        Assert.Equal(4, (int)stats["runs"]!);
        Assert.Equal(3, (int)stats["goals"]!);
        Assert.Equal(1, (int)stats["chats"]!);
        Assert.Equal(2, (int)stats["outcomes"]!["done"]!);
        Assert.Equal(1, (int)stats["outcomes"]!["blocked"]!);
        Assert.Equal(0.667, (double)stats["doneRate"]!);
        Assert.Equal(20.0, (double)stats["doneSeconds"]!["median"]!);
        Assert.Equal(150.0, (double)stats["doneSeconds"]!["p90"]!);
        Assert.Equal(Math.Round(108_000.0 / 150_000, 3), (double)stats["cacheRate"]!);
        Assert.Equal(1.0, (double)stats["toolFailureRate"]!);
        Assert.Equal(4, stats["recent"]!.Count());
        Assert.Equal("thanks", (string)stats["recent"]![0]!["request"]!);
    }

    [Fact]
    public void ASuiteResult_SaysWhetherTheReplyEndsOnAQuestion_AndMatchesWhatWasExpected()
    {
        var asking = V2Evals.ResultOf(new V2EvalGoal("How many strategies are deployed on OmniTrader right now?", @"\d"), "c1",
            new AgentChatResponse { Response = "I can look that up. Want me to check the deployments route?", Success = false, Outcome = "partial", Iterations = 1 },
            TimeSpan.FromSeconds(4.26));
        Assert.True(asking.EndsAsking);
        Assert.False(asking.ExpectMatched);
        Assert.Equal("partial", asking.Outcome);
        Assert.Equal(4.3, asking.Seconds);

        var answered = V2Evals.ResultOf(new V2EvalGoal("How many strategies are deployed on OmniTrader right now?", @"\d"), "c2",
            new AgentChatResponse { Response = "**4 strategies** are deployed (2 live, 2 paper).", Success = true, Outcome = "done",
                ScriptsExecuted = new() { new AgentScriptResult { Success = true }, new AgentScriptResult { Success = false } } },
            TimeSpan.FromSeconds(12));
        Assert.False(answered.EndsAsking);
        Assert.True(answered.ExpectMatched);
        Assert.Equal(2, answered.ToolCalls);
        Assert.Equal(1, answered.ToolFailures);

        var v1 = V2Evals.ResultOf(new V2EvalGoal("What was my last workout?"), "c3", new AgentChatResponse { Response = "Legs, Tuesday.", Success = true }, TimeSpan.FromSeconds(30));
        Assert.Equal("completed", v1.Outcome);   // v1 has no outcome
        Assert.Null(v1.ExpectMatched);
    }

    [Fact]
    public void TheTaggingPass_NumbersEachMemory_AndKeepsOnlyCleanAboutTags()
    {
        var batch = new List<AgentMemoryEntry>
        {
            new() { Title = "VoiceNext guide", Content = "Comprehensive VoiceNext runtime guide: client.UseVoiceNext(), then ConnectAsync.\nNeeds libopus." },
            new() { Content = new string('y', 900) },
            new() { Content = "Klives prefers short answers." },
        };

        string prompt = V2MemoryTagger.BatchPrompt(batch);
        Assert.StartsWith("1. VoiceNext guide: Comprehensive VoiceNext runtime guide: client.UseVoiceNext(), then ConnectAsync. Needs libopus.", prompt);
        Assert.Contains("\n2. " + new string('y', 600) + "…", prompt.Replace("\r\n", "\n"));

        var tags = V2MemoryTagger.ParseTags("Here you go: {\"1\": [\"KliveBot\", \"VoiceNext\", \"voicenext\", \"about:x\"], \"2\": [], \"3\": [\"klives\"], \"9\": [\"ignored\"]}", 3);
        Assert.Equal(new[] { "about:klivebot", "about:voicenext" }, tags[0]);
        Assert.False(tags.ContainsKey(1));
        Assert.Equal(new[] { "about:klives" }, tags[2]);
        Assert.Equal(2, tags.Count);
        Assert.Empty(V2MemoryTagger.ParseTags("no json here", 3));
    }

    [Fact]
    public void TheDefaultSuite_OnlyReads()
    {
        Assert.NotEmpty(V2Evals.ReadOnlySuite);
        foreach (var goal in V2Evals.ReadOnlySuite)
            Assert.DoesNotMatch(@"(?i)\b(join|send|reply|react|post|delete|remove|buy|sell|create|add)\b", goal.Text);
    }

    [Theory]
    [InlineData("POST", "/kliveagent/evals/run", true)]
    [InlineData("POST", "/kliveagent/evals/stop", true)]
    [InlineData("GET", "/kliveagent/evals", false)]
    [InlineData("POST", "/kliveagent/conversations/engine", true)]
    [InlineData("GET", "/kliveagent/stats/goals", false)]
    public void A_V2Run_CannotStartTheSuite_OrSwitchItsOwnEngine(string method, string path, bool excluded)
    {
        Assert.Equal(excluded, RouteCatalog.ExclusionFor(method, path) != null);
    }

    [Theory]
    [InlineData("v2", "v2")]
    [InlineData(" V1 ", "v1")]
    [InlineData("default", null)]
    [InlineData(null, null)]
    [InlineData("v3", null)]
    public void TheEngineChoice_IsV1V2OrTheSetting(string? given, string? expected)
    {
        Assert.Equal(expected, global::Omnipotent.Services.KliveAgent.KliveAgent.NormalizeEngine(given));
    }
}
