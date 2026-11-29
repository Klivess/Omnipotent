using Newtonsoft.Json;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveAgent.V2;
using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Tests.KliveAgentV2;

/// <summary>
/// The v2 completion contract, run against a scripted model (29 Nov 2026): a text reply never ends a goal, a
/// finish(done) is checked against the plan and by the verifier, ask_klives stops a run only for Klives's
/// reasons, a held action waits for him, budgets end a run as partial, and steering that races the end is
/// applied. v1 ended on the first reply without a tool call: "I'll check that next" was the end of the
/// voice-channel chat, three times.
/// </summary>
public sealed class KliveAgentV2LoopTests
{
    private sealed class ScriptedModel : IV2Model
    {
        private readonly Queue<Func<V2ModelTurn>> turns;
        public readonly List<string> UserTurns = new();
        public readonly List<(string Id, string Name, string Content)> ToolResults = new();
        public int Calls;

        public ScriptedModel(params Func<V2ModelTurn>[] turns) => this.turns = new Queue<Func<V2ModelTurn>>(turns);

        public Task<V2ModelTurn> NextAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(turns.Count > 0 ? turns.Dequeue()() : Say("(the script ran out)")());
        }

        public void AppendUser(string text) => UserTurns.Add(text);
        public void AppendToolResult(string callId, string name, string content) => ToolResults.Add((callId, name, content));
        public string ResultOf(string name, int nth = 0) => ToolResults.Where(r => r.Name == name).Skip(nth).First().Content;
    }

    private static int callNumber;

    private static Func<V2ModelTurn> Say(string text) =>
        () => new V2ModelTurn(true, null, text, Array.Empty<HFWrapper.HFToolCall>(), 1000, 40, 900);

    private static Func<V2ModelTurn> Call(params (string Name, object Args)[] calls) =>
        () => new V2ModelTurn(true, null, "", calls.Select(c => new HFWrapper.HFToolCall
        {
            id = "toolu_" + Interlocked.Increment(ref callNumber),
            function = new HFWrapper.HFFunctionCall { name = c.Name, arguments = JsonConvert.SerializeObject(c.Args) },
        }).ToList(), 1000, 40, 900);

    private static Func<V2ModelTurn> Finish(string outcome = "done", string summary = "Done.", params string[] evidence) =>
        Call((V2Tools.Finish, new { outcome, summary, evidence }));

    private sealed class Harness
    {
        public readonly List<(string Tool, string Args)> ToolCalls = new();
        public readonly List<string> Held = new();
        public readonly List<string> Steered = new();
        public int Verifications;
        public Func<string, string, ToolOutcome> Tool = (_, _) => new ToolOutcome(true, "ok", 5);
        public Func<V2Verdict> Verdict = () => new V2Verdict(true, null);
        public V2Intake Intake = new(true, "The bot is in the voice channel.", true);
        public KliveAgentV2Engine.Budgets Budgets = KliveAgentV2Engine.DefaultBudgets;
        public AgentChatRunControl? RunControl;
        public Action? DuringVerify;

        public V2LoopContext For(IV2Model model) => new()
        {
            Model = model,
            RunTool = (name, args) =>
            {
                ToolCalls.Add((name, args));
                return Task.FromResult(Tool(name, args));
            },
            Intake = () => Task.FromResult(Intake),
            Verify = (summary, plan, views) =>
            {
                Verifications++;
                DuringVerify?.Invoke();
                return Task.FromResult(Verdict());
            },
            Results = new AgentResultStore(),
            Budgets = Budgets,
            RunControl = RunControl,
            OnHeld = Held.Add,
            OnSteeringText = Steered.Add,
        };

        public Task<V2RunState> Run(ScriptedModel model, CancellationToken cancellationToken = default) => V2Loop.RunAsync(For(model), cancellationToken);
    }

    [Fact]
    public async Task ATextReply_InAGoalRun_IsProgress_AndTheRunGoesOnToFinish()
    {
        var harness = new Harness();
        var model = new ScriptedModel(
            Say("I'll check the voice channel next."),
            Call((V2Tools.RunCSharp, new { code = "await channel.ConnectAsync();" })),
            Finish("done", "The bot joined the voice channel.", "r1"));

        var state = await harness.Run(model);

        Assert.Equal("done", state.Outcome);
        Assert.Equal("The bot joined the voice channel.", state.Reply);
        Assert.Contains(KliveAgentV2Engine.TextIsNotAnEnd, model.UserTurns);
        Assert.Single(harness.ToolCalls);
        Assert.Contains("I'll check the voice channel next.", state.Progress.ToString());
        Assert.Equal(1, harness.Verifications);
    }

    [Fact]
    public async Task AGoalThatOnlyEverReplies_IsNudgedThreeTimes_ThenEndsPartial()
    {
        var harness = new Harness();
        var model = new ScriptedModel(Say("Want me to join it?"), Say("Should I go ahead?"), Say("Tell me which channel."), Say("Let me know."));

        var state = await harness.Run(model);

        Assert.Equal("partial", state.Outcome);
        Assert.Equal(3, model.UserTurns.Count(t => t == KliveAgentV2Engine.TextIsNotAnEnd));
        Assert.Contains("kept replying without acting", state.Reply);
        Assert.Equal(4, model.Calls);
    }

    [Fact]
    public async Task AChatMessage_EndsOnItsTextReply()
    {
        var harness = new Harness { Intake = new V2Intake(false, null, true) };
        var model = new ScriptedModel(Say("Hey! All good here."));

        var state = await harness.Run(model);

        Assert.Equal("done", state.Outcome);
        Assert.Equal("Hey! All good here.", state.Reply);
        Assert.Empty(model.UserTurns);
        Assert.Equal(0, harness.Verifications);
    }

    [Fact]
    public async Task AChatReplyThatDefersTheWork_IsNudged()
    {
        var harness = new Harness { Intake = new V2Intake(false, null, true) };
        var model = new ScriptedModel(Say("Next I'll look up the bot's uptime."), Call((V2Tools.Find, new { query = "uptime" })), Finish("done", "Up 3 days."));

        var state = await harness.Run(model);

        Assert.Equal("done", state.Outcome);
        Assert.Contains(KliveAgentV2Engine.TextIsNotAnEnd, model.UserTurns);
        Assert.Equal(0, harness.Verifications);   // talk needs no proof
    }

    [Fact]
    public async Task FinishDone_WithOpenPlanSteps_IsSentBack_UntilTheyAreClosed()
    {
        var harness = new Harness();
        var model = new ScriptedModel(
            Call((V2Tools.Plan, new { steps = new[] { "Find the channel", "Join it" } })),
            Call((V2Tools.Step, new { number = 1, status = "done", note = "Found it" })),
            Finish(),
            Call((V2Tools.Step, new { number = 2, status = "done", note = "Joined" })),
            Finish());

        var state = await harness.Run(model);

        Assert.Equal("done", state.Outcome);
        Assert.Contains("Steps 2 of your plan are still open", model.ResultOf(V2Tools.Finish, 0));
        Assert.Equal("Finished.", model.ResultOf(V2Tools.Finish, 1));
        Assert.Equal(1, harness.Verifications);
        Assert.Contains("[done] Join it", state.RenderPlan());
    }

    [Fact]
    public async Task TheVerifierSendsAnUnsupportedDoneBack_AndAfterTwoRefusalsTheRunEndsPartial()
    {
        var harness = new Harness
        {
            Verdict = () => new V2Verdict(false, "nothing shows the bot in the channel"),
        };
        var model = new ScriptedModel(
            Call((V2Tools.CallRoute, new { method = "GET", path = "/klivebot/status" })),
            Finish("done", "Joined!"), Finish("done", "Joined!"), Finish("done", "Joined!"));

        var state = await harness.Run(model);

        Assert.Equal("partial", state.Outcome);
        Assert.Contains("Not accepted as done: nothing shows the bot in the channel", model.ResultOf(V2Tools.Finish, 0));
        Assert.Contains("Not accepted as done", model.ResultOf(V2Tools.Finish, 1));
        Assert.Contains("Not fully done: nothing shows the bot in the channel", state.Reply);
        Assert.Equal(3, harness.Verifications);
    }

    [Fact]
    public async Task Blocked_BeforeTryingAnything_IsSentBack()
    {
        var harness = new Harness();
        var model = new ScriptedModel(
            Finish("blocked", "There's no tool to join voice."),
            Call((V2Tools.Find, new { query = "join voice channel" })),
            Finish("blocked", "VoiceNext isn't enabled and the natives are missing; tried find, the route and C#."));

        var state = await harness.Run(model);

        Assert.Contains("You haven't tried anything yet", model.ResultOf(V2Tools.Finish, 0));
        Assert.Equal("blocked", state.Outcome);
        Assert.StartsWith("VoiceNext isn't enabled", state.Reply);
        Assert.Equal(0, harness.Verifications);
    }

    [Fact]
    public async Task AskKlives_ForAnythingButHisReasons_IsAnsweredByTheHarness()
    {
        var harness = new Harness();
        var model = new ScriptedModel(
            Call((V2Tools.AskKlives, new { question = "Should I join the channel?", reason = "confirm" })),
            Call((V2Tools.AskKlives, new { question = "Delete the 40 GB of old logs in D:\\logs?", reason = "delete" })));

        var state = await harness.Run(model);

        Assert.StartsWith("Not asked: Klives's request is your approval", model.ResultOf(V2Tools.AskKlives, 0));
        Assert.Equal("needs_you", state.Outcome);
        Assert.Equal("Delete the 40 GB of old logs in D:\\logs?", state.Reply);
    }

    [Fact]
    public async Task AHeldAction_EndsTheRunAsNeedsYou_AndAnswersTheCallsAfterIt()
    {
        var harness = new Harness
        {
            Tool = (name, _) => name == V2Tools.CallRoute
                ? new ToolOutcome(false, "Held for Klives: it deletes data, and the request didn't ask for that.", 3, HeldReason: "it deletes data, and the request didn't ask for that")
                : new ToolOutcome(true, "ok", 3),
        };
        var model = new ScriptedModel(Call(
            (V2Tools.CallRoute, new { method = "DELETE", path = "/klivecloud/item" }),
            (V2Tools.Find, new { query = "anything" })));

        var state = await harness.Run(model);

        Assert.Equal("needs_you", state.Outcome);
        Assert.Contains("I need your OK before I do this", state.Reply);
        Assert.Equal(new[] { "it deletes data, and the request didn't ask for that" }, harness.Held);
        Assert.Single(harness.ToolCalls);
        Assert.Equal("Not run: the run ended before this call.", model.ResultOf(V2Tools.Find));
        Assert.Equal("held", state.Calls.Single().FailureKind);
    }

    [Fact]
    public async Task TheStepBudget_EndsTheRunPartial_WithItsPlan()
    {
        var harness = new Harness
        {
            Budgets = KliveAgentV2Engine.DefaultBudgets with { MaxSteps = 3 },
            Tool = (_, _) => new ToolOutcome(false, "HTTP 500", 2),
        };
        var model = new ScriptedModel(
            Call((V2Tools.Plan, new { steps = new[] { "Read the papers" } })),
            Call((V2Tools.CallRoute, new { method = "GET", path = "/a" })),
            Call((V2Tools.CallRoute, new { method = "GET", path = "/b" })),
            Call((V2Tools.CallRoute, new { method = "GET", path = "/c" })));

        var state = await harness.Run(model);

        Assert.Equal("partial", state.Outcome);
        Assert.Contains("Stopped at this run's limit: 3 steps", state.Reply);
        Assert.Contains("[open] Read the papers", state.Reply);
        Assert.Equal(3, model.Calls);
    }

    [Fact]
    public async Task TheSameFailingCall_AndTheSameWall_GetANoteToChangeApproach()
    {
        var harness = new Harness
        {
            Tool = (name, args) => args.Contains("/tumblr")
                ? new ToolOutcome(false, "HTTP 403", 2, WallKey: "POST /tumblr/post#403")
                : new ToolOutcome(false, "error CS0103: The name 'client' does not exist", 2),
        };
        var script = new { code = "client.Guilds" };
        var model = new ScriptedModel(
            Call((V2Tools.RunCSharp, script)), Call((V2Tools.RunCSharp, script)), Call((V2Tools.RunCSharp, script)),
            Call((V2Tools.CallRoute, new { method = "POST", path = "/tumblr/post", body = new { n = 1 } })),
            Call((V2Tools.CallRoute, new { method = "POST", path = "/tumblr/post", body = new { n = 2 } })),
            Call((V2Tools.CallRoute, new { method = "POST", path = "/tumblr/post", body = new { n = 3 } })),
            Finish("blocked", "Tumblr refuses the server; tried the route three ways."));

        var state = await harness.Run(model);

        Assert.DoesNotContain("failed three times", model.ResultOf(V2Tools.RunCSharp, 1));
        Assert.Contains("This exact call has now failed three times", model.ResultOf(V2Tools.RunCSharp, 2));
        Assert.DoesNotContain("same refusal", model.ResultOf(V2Tools.CallRoute, 1));
        Assert.Contains("The same refusal three times (POST /tumblr/post#403)", model.ResultOf(V2Tools.CallRoute, 2));
        Assert.Equal("blocked", state.Outcome);
        Assert.Contains(model.UserTurns, t => t.Contains("Six steps without a result"));
    }

    [Fact]
    public async Task ATool_ThatNeverReturns_IsStoppedAtItsHardLimit()
    {
        var never = new TaskCompletionSource<ToolOutcome>();
        var harness = new Harness { Budgets = KliveAgentV2Engine.DefaultBudgets with { ToolHardLimit = TimeSpan.FromMilliseconds(150) } };
        var model = new ScriptedModel(Call((V2Tools.Shell, new { target = "host", command = "Get-ChildItem C:\\ -Recurse" })), Finish("blocked", "The walk never ended."));
        var context = harness.For(model);
        var stuck = new V2LoopContext
        {
            Model = context.Model, RunTool = (_, _) => never.Task, Intake = context.Intake, Verify = context.Verify,
            Results = context.Results, Budgets = context.Budgets,
        };

        var state = await V2Loop.RunAsync(stuck, CancellationToken.None);

        Assert.Contains("didn't return within", model.ResultOf(V2Tools.Shell));
        Assert.Equal("blocked", state.Outcome);
    }

    [Fact]
    public async Task SteeringThatRacesTheEnd_IsApplied_AndTheRunGoesOn()
    {
        var control = new AgentChatRunControl();
        var harness = new Harness { RunControl = control };
        harness.DuringVerify = () =>
        {
            if (harness.Verifications == 1)
                control.TryEnqueue(new AgentSteeringMessage { Message = "and leave the channel after a minute" });
        };
        var model = new ScriptedModel(
            Call((V2Tools.RunCSharp, new { code = "await channel.ConnectAsync();" })),
            Finish("done", "Joined."),
            Call((V2Tools.RunCSharp, new { code = "await Task.Delay(60_000, Ct); connection.Disconnect();" })),
            Finish("done", "Joined, then left after a minute."));

        var state = await harness.Run(model);

        Assert.Equal("done", state.Outcome);
        Assert.Equal("Joined, then left after a minute.", state.Reply);
        Assert.Contains("[Klives, while you work] and leave the channel after a minute", model.UserTurns);
        Assert.Equal(new[] { "and leave the channel after a minute" }, harness.Steered);
        Assert.Equal(2, harness.ToolCalls.Count);
        Assert.False(control.TryEnqueue(new AgentSteeringMessage { Message = "too late" }));   // sealed at the real end
    }

    [Fact]
    public async Task ARunThatContinuesAnInterruptedOne_StartsWithItsPlan_DoneStepsIncluded()
    {
        var ledger = new AgentRunLedger();
        ledger.SetPlan(new[] { "Read the three papers", "Record each verdict" });
        ledger.MarkDone(1, "all three read");
        var harness = new Harness { RunControl = new AgentChatRunControl { Ledger = ledger } };
        var model = new ScriptedModel(
            Finish(),
            Call((V2Tools.Step, new { number = 2, status = "done", note = "3 verdicts recorded" })),
            Finish());

        var state = await harness.Run(model);

        Assert.Contains("Steps 2 of your plan are still open", model.ResultOf(V2Tools.Finish, 0));
        Assert.Equal("done", state.Outcome);
        Assert.Contains("1. [done] Read the three papers — all three read", state.RenderPlan());
        Assert.Contains("2. [done] Record each verdict — 3 verdicts recorded", state.RenderPlan());
    }

    [Fact]
    public async Task AStoppedRun_EndsStopped_WithWhatItDid()
    {
        using var stop = new CancellationTokenSource();
        var harness = new Harness
        {
            Tool = (_, _) =>
            {
                stop.Cancel();
                return new ToolOutcome(true, "half done", 1);
            },
        };
        var model = new ScriptedModel(Say("Starting on it."), Call((V2Tools.Find, new { query = "x" })), Finish());

        var state = await harness.Run(model, stop.Token);

        Assert.Equal("stopped", state.Outcome);
        Assert.Contains("Starting on it.", state.Reply);
        Assert.Contains("Stopped after", state.Reply);
    }

    [Fact]
    public async Task AModelThatFails_EndsTheRunFailed()
    {
        var harness = new Harness();
        var model = new ScriptedModel(() => new V2ModelTurn(false, "overloaded", "", Array.Empty<HFWrapper.HFToolCall>()));

        var state = await harness.Run(model);

        Assert.Equal("failed", state.Outcome);
        Assert.Contains("The model didn't answer: overloaded", state.Reply);
    }

    [Fact]
    public async Task TokensAndCallsAreCounted_AndEachCallIsOnTheRecord()
    {
        var harness = new Harness();
        var model = new ScriptedModel(
            Call((V2Tools.CallRoute, new { method = "GET", path = "/omnitrader/deployments" }), (V2Tools.Find, new { query = "deployments" })),
            Finish("done", "4 strategies are deployed.", "r1"));

        var state = await harness.Run(model);

        Assert.Equal(2, state.Steps);
        Assert.Equal(2000, state.PromptTokens);
        Assert.Equal(1800, state.CachedTokens);
        Assert.Equal(2, state.Calls.Count);
        Assert.Equal("call_route GET /omnitrader/deployments", state.Calls[0].Code);
        Assert.Equal(new[] { "r1" }, state.Evidence);
        Assert.True(state.CallsById["r1"].Success);
    }

    // ── What a run saves and what the next one recalls ──

    [Fact]
    public void ADoneGoal_SavesItsCodeAsARecipe_AndItsLearnedFacts()
    {
        var state = new V2RunState { Outcome = "done" };
        state.CallsById["r1"] = (V2Tools.Find, "{\"query\":\"voice\"}", true);
        state.CallsById["r2"] = (V2Tools.RunCSharp, JsonConvert.SerializeObject(new { code = "using DSharpPlus.VoiceNext;\nvar vnext = client.UseVoiceNext();\nawait channel.ConnectAsync();" }), true);
        state.CallsById["r3"] = (V2Tools.RunCSharp, JsonConvert.SerializeObject(new { code = "broken", compileOnly = true }), true);
        state.Evidence.Add("r2");
        state.Learned.Add("KliveBotDiscord.Client is DSharpPlus 4.5.2; VoiceNext ships but must be enabled with UseVoiceNext().");

        var items = V2Knowledge.FromRun("Join voice channel 1463678795113300000 in the hypixel discord server", state, new[] { "KliveBotDiscord" });

        var fact = Assert.Single(items, i => i.Type == "fact");
        Assert.Contains("about:klivebotdiscord", fact.Tags);
        var recipe = Assert.Single(items, i => i.Type == "shortcut");
        Assert.Equal("Join voice channel 1463678795113300000 in the hypixel discord server", recipe.Title);
        Assert.Contains("await channel.ConnectAsync();", recipe.Content);
        Assert.DoesNotContain("broken", recipe.Content);
        Assert.Contains("recipe", recipe.Tags);
    }

    [Fact]
    public void ALookup_SavesNoRecipe_AndAnUnfinishedGoalSavesOnlyFacts()
    {
        var lookup = new V2RunState { Outcome = "done" };
        lookup.CallsById["r1"] = (V2Tools.CallRoute, "{\"method\":\"GET\",\"path\":\"/omnitrader/deployments\"}", true);
        Assert.Empty(V2Knowledge.FromRun("How many strategies are deployed?", lookup));

        var partial = new V2RunState { Outcome = "partial" };
        partial.CallsById["r1"] = (V2Tools.RunCSharp, "{\"code\":\"x\"}", true);
        partial.Learned.Add("Tumblr's edge refuses the server's IP for posting.");
        var items = V2Knowledge.FromRun("Post to Tumblr", partial);
        Assert.Equal("fact", Assert.Single(items).Type);
    }

    [Fact]
    public void Recall_FindsTheVoiceGuide_AndLeavesOutUnrelatedImportantMemories()
    {
        var memories = new List<AgentMemoryEntry>
        {
            new() { Content = "Comprehensive VoiceNext runtime guide: enable with client.UseVoiceNext(), then await channel.ConnectAsync() to join a voice channel. Needs libopus and libsodium.", Importance = 3, CreatedAt = new DateTime(2026, 6, 21) },
            new() { Content = "Klives prefers short answers.", Importance = 5 },
            new() { Content = "OmniTrader paper book resets monthly.", Importance = 5 },
            new() { Content = "The Hypixel guild has 40 members.", Importance = 2 },
            new() { Content = "KliveCloud stores the CV under Documents.", Importance = 4 },
            new() { Content = "MemeScraper runs every 30 minutes.", Importance = 4 },
            new() { Content = "Recipe for posting", MemoryType = "shortcut", Title = "Send a Discord message", Tags = new() { "about:klivebotdiscord" }, Importance = 5 },
        };

        var ranked = V2Knowledge.Rank(memories, "Join voice channel 1463678795113300000 in the hypixel discord server", new[] { "KliveBotDiscord" });

        Assert.Equal(memories[0], ranked[0].Memory);
        Assert.DoesNotContain(ranked, r => r.Memory.Content == "Klives prefers short answers.");
        Assert.DoesNotContain(ranked, r => r.Memory.Content.StartsWith("OmniTrader"));
        Assert.Contains(ranked, r => r.Memory.Title == "Send a Discord message");   // named in the request (the bot)

        string prompt = V2Knowledge.Format(ranked.Select(r => r.Memory));
        Assert.Contains("await channel.ConnectAsync()", prompt);
        Assert.Contains("[recipe · ", prompt);
    }

    [Fact]
    public void Recall_OfAnUnrelatedRequest_IsEmpty()
    {
        var memories = new List<AgentMemoryEntry>
        {
            new() { Content = "Klives prefers short answers.", Importance = 5 },
            new() { Content = "OmniTrader paper book resets monthly.", Importance = 5 },
        };
        Assert.Empty(V2Knowledge.Rank(memories, "What's the weather in Leeds?"));
    }

    // ── Heartbeat and run status ──

    [Fact]
    public void TheHeartbeat_RepeatsWhatTheRunIsDoing_WithHowLongItHasWaited()
    {
        var sent = new List<(string Phase, string Line)>();
        var t0 = new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);
        using var beat = new V2Heartbeat((p, l) => sent.Add((p, l)), TimeSpan.FromSeconds(10), t0.AddMinutes(50), startTimer: false, nowUtc: t0);

        beat.Saw("running", "running run_csharp", t0);
        Assert.Null(beat.Tick(t0.AddSeconds(5)));
        Assert.Equal("running run_csharp — 10 s", beat.Tick(t0.AddSeconds(10)));
        Assert.Null(beat.Tick(t0.AddSeconds(15)));
        Assert.Equal("running run_csharp — 1 min 14 s", beat.Tick(t0.AddSeconds(74)));

        beat.Saw("thinking", "thinking (step 4)", t0.AddSeconds(80));
        Assert.Equal("thinking (step 4) — 10 s", beat.Tick(t0.AddSeconds(90)));
        Assert.Null(beat.Tick(t0.AddMinutes(51)));   // past the run's deadline the watchdog takes over
        Assert.Equal(3, sent.Count);
        Assert.All(sent, s => Assert.NotEqual("", s.Phase));
    }

    [Theory]
    [InlineData("done", true, AgentTaskStatus.Completed)]
    [InlineData("needs_you", false, AgentTaskStatus.Completed)]
    [InlineData("partial", false, AgentTaskStatus.Completed)]
    [InlineData("blocked", false, AgentTaskStatus.Completed)]
    [InlineData("failed", false, AgentTaskStatus.Failed)]
    [InlineData(null, true, AgentTaskStatus.Completed)]
    [InlineData(null, false, AgentTaskStatus.Failed)]
    public void ARunsStatus_FollowsItsOutcome_AndOnlyAFailureIsRed(string? outcome, bool success, AgentTaskStatus expected)
    {
        Assert.Equal(expected, global::Omnipotent.Services.KliveAgent.KliveAgent.RunStatusFor(new AgentChatResponse { Outcome = outcome, Success = success }));
    }
}
