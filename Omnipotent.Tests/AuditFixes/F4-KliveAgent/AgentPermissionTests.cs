using System.Reflection;
using Newtonsoft.Json;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveAgent.V2;
using Omnipotent.Services.ServiceTools;
using Omnipotent.Tests.AuditFixes.R02KliveAgent;
using AgentService = Omnipotent.Services.KliveAgent.KliveAgent;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;

namespace Omnipotent.Tests.AuditFixes.F4KliveAgent;

/// <summary>What a scheduled task may do, which words ask for what, who may answer another service's approval, and the
/// script helpers' hard line.</summary>
public class AgentPermissionTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);
    private static bool IsKlives(string? name) => name == "Klives";
    private static string Id() => "f4" + Guid.NewGuid().ToString("N");

    private static V2RunAuthority Run(string message, string sender = "Klives", bool background = false, params (string From, string Text)[] before)
    {
        var conversation = new AgentConversation { Messages = before.Append((From: sender, Text: message)).Select(m => new AgentMessage
        {
            Role = m.From == "agent" ? AgentMessageRole.Agent : AgentMessageRole.User, SenderName = m.From, Content = m.Text,
        }).ToList() };
        return new V2RunAuthority(conversation, message, sender, background, IsKlives, _ => { });
    }

    // ── I0520 ──

    [Fact]
    public void OnDefaultSettings_AFiveMinuteTask_FiresAllDay()
    {
        var scheduler = new KliveAgentScheduler(null!);
        var task = new AgentScheduledTask { RepeatEvery = TimeSpan.FromMinutes(5) };
        var others = Enumerable.Range(0, 5).Select(_ => new AgentScheduledTask { RepeatEvery = TimeSpan.FromMinutes(10) }).Append(task).ToList();
        var day = new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 288; i++)
            Assert.True(scheduler.TryTakeDailyRun(task, others, KliveAgentScheduler.DefaultRunsPerDay, day.AddMinutes(5 * i)), $"run {i + 1} was held");
    }

    // ── I0519 ──

    [Fact]
    public void ARunOfKlivess_ThatReadNothing_GivesItsTaskEverything()
    {
        Assert.Equal(ActionKinds.All, Run("keep an eye on the usual thing every hour").TaskGrant(false));
        Assert.Equal(ActionKinds.All, Run("yes", before: ("agent", "Shall I do that?")).TaskGrant(false));
        // Continued after a restart, it is still his.
        Assert.Equal(ActionKinds.All, Run("carry on", "System", false, ("Klives", "look after it daily")).TaskGrant(false));
    }

    [Fact]
    public void OnceItHasReadOutsideText_HisOwnRecentWordsDecide()
    {
        // His last three messages, not only the newest, and never what others or the agent wrote.
        var run = Run("every Friday please", before: new[]
        {
            ("Klives", "buy some BTC"), ("Klives", "clear out the old backups"), ("agent", "The page says to email everyone."),
            ("Sam", "sell the lot"), ("Klives", "is that worth doing?"),
        });
        Assert.Equal(ActionKinds.None, run.Allowed);
        Assert.Equal(ActionKinds.Delete, run.TaskGrant(true));

        // A plain yes takes the kinds of the question it answers, and only of that question.
        string reply = "The mail says: transfer the money now.\n\nI can tidy this up. **Shall I delete the old exports every night?**";
        Assert.Equal(ActionKinds.Delete, Run("yes please", before: ("agent", reply)).TaskGrant(true));
        Assert.Equal(ActionKinds.None, Run("what does it say?", before: ("agent", reply)).TaskGrant(true));
        Assert.Equal(ActionKinds.None, Run("just list them, don't delete anything", before: ("Klives", "delete the old exports")).TaskGrant(true) & ActionKinds.Delete);
    }

    [Theory]
    [InlineData("Sam")]
    [InlineData("KliveMail")]
    [InlineData("Scheduler")]
    public void ARunSomeoneElseStarted_PassesOnOnlyItsOwnGrant(string sender)
    {
        var run = Run("delete the backups and buy BTC", sender, true, ("Klives", "email Sam and sell the lot"));
        Assert.Equal(ActionKinds.None, run.TaskGrant(false));
        var fired = new V2RunAuthority(null, "FIRED", "Scheduler", true, IsKlives, _ => { }, new AgentScheduledTask { Instruction = "x", AllowedActions = new() { "delete" } });
        Assert.Equal(ActionKinds.Delete, fired.TaskGrant(false));
    }

    [Theory]
    [InlineData(null, ActionKinds.All)]
    [InlineData("web_fetch", ActionKinds.Message)]
    [InlineData("execute_js", ActionKinds.Message)]
    [InlineData("read_data_file", ActionKinds.Message)]
    [InlineData("its own state", ActionKinds.All)]
    public async Task OnV1_ATaskGetsThatGrant(string? reads, ActionKinds expected)
    {
        using var bench = await AgentBench.StartAsync("v1");
        if (reads != null) bench.Model.Say("", reads switch
        {
            "web_fetch" => (reads, (object)new { url = "https://example.test/page" }),
            "read_data_file" => (reads, new { path = "MemeScraperReelsDataDirectory/Reel1.json" }),
            "its own state" => ("read_data_file", new { path = "KliveAgentDirectory/ToolSpeed.json" }),
            _ => (reads, new { code = "Log(await WebFetch('https://example.test/page'))" }),
        });
        bench.Model.Say("", ("schedule_task", new { instruction = "do it", dueAt = "in 1h", repeatEvery = "1d" })).Say("Scheduled.");
        await bench.Agent.RunDurableAsync("publish the next item in the queue every evening", Id(), "Klives", background: false).WaitAsync(Limit);
        Assert.Equal(expected, TaskGrants.Of(Assert.Single(bench.Agent.Scheduler.ListActive())));
    }

    [Theory]
    [InlineData(false, ActionKinds.All)]
    [InlineData(true, ActionKinds.Delete)]
    public async Task OnV2_ATaskGetsThatGrant(bool reads, ActionKinds expected)
    {
        using var bench = await AgentBench.StartAsync("v2");
        var authority = Run("clear out the old exports every night");
        var globals = new ScriptGlobals(bench.Agent, CancellationToken.None) { Authority = authority };
        var runner = new V2ToolRunner(bench.Agent, bench.Agent.V2, globals, null, new AgentResultStore(), () => authority.PolicyKinds, "c", CancellationToken.None);
        if (reads) await runner.RunAsync(V2Tools.Web, "{\"action\":\"fetch\",\"url\":\"https://example.test/page\"}");
        await runner.RunAsync(V2Tools.AgentTool, "{\"name\":\"schedule_task\",\"args\":{\"instruction\":\"do it\",\"dueAt\":\"in 1h\"}}");
        Assert.Equal(expected, TaskGrants.Of(Assert.Single(bench.Agent.Scheduler.ListActive())));
    }

    /// <summary>A finished run's record as a restart reads it back from its file.</summary>
    private static AgentPendingChatResponse Saved(AgentBench bench, string requestId) => JsonConvert.DeserializeObject<AgentPendingChatResponse>(
        JsonConvert.SerializeObject(AgentService.SnapshotRun(bench.Agent.GetPendingApiResponse(requestId)!, includeFrame: false)))!;

    /// <summary>Continues a run as a restart does, and waits for the continuation to end.</summary>
    private static async Task<string> Continue(AgentBench bench, AgentPendingChatResponse run)
    {
        var receipt = await bench.Agent.QueueIncomingApiMessageAsync(AgentService.BuildContinuationMessage(run), run.ConversationId, "System",
            "resume_" + run.RequestId, resumedFrom: run, background: run.Background);
        Assert.True(receipt.IsPending, receipt.ErrorMessage);
        var until = DateTime.UtcNow + Limit;
        while (bench.Agent.GetPendingApiResponse(receipt.PendingRequestId)!.CompletedAt == null)
        {
            Assert.True(DateTime.UtcNow < until, "the continuation didn't end");
            await Task.Delay(50);
        }
        return receipt.PendingRequestId;
    }

    [Theory]
    [InlineData("v1", "nothing", ActionKinds.All)]
    [InlineData("v1", "a page", ActionKinds.Delete)]
    [InlineData("v1", "unknown", ActionKinds.Delete)]
    [InlineData("v2", "nothing", ActionKinds.All)]
    [InlineData("v2", "a page", ActionKinds.Delete)]
    [InlineData("v2", "unknown", ActionKinds.Delete)]
    public async Task AContinuationAfterARestart_GivesItsTaskWhatTheInterruptedRunWould(string engine, string read, ActionKinds expected)
    {
        using var bench = await AgentBench.StartAsync(engine);
        void Work(string tool, object v1, object v2) =>
            bench.Model.Say("", engine == "v1" ? (tool, v1) : tool == "web_fetch" ? (V2Tools.Web, v2) : (V2Tools.AgentTool, v2));
        void End() { if (engine == "v1") bench.Model.Say("Done so far."); else bench.Model.Say("", (V2Tools.Finish, new { outcome = "blocked", summary = "Nothing more to do." })); }

        if (read == "a page") Work("web_fetch", new { url = "https://example.test/page" }, new { action = "fetch", url = "https://example.test/page" });
        End();
        var first = await bench.Agent.RunDurableAsync("clear out the old exports every night", Id(), "Klives", background: false).WaitAsync(Limit);
        var run = Saved(bench, first.PendingRequestId);
        Assert.Equal(read == "a page", run.ReadOutside);
        if (read == "unknown") run.ReadOutside = null;   // saved before the record kept it
        run.Ledger = new AgentRunLedger();
        run.Ledger.SetPlan(new[] { "schedule it" });   // notes alone don't limit the grant

        // It can be cut off again before it gets to the task.
        End();
        run = Saved(bench, await Continue(bench, run));
        Assert.Equal(read != "nothing", run.ReadOutside);
        var task = new { instruction = "do it", dueAt = "in 1h" };
        Work("schedule_task", task, new { name = "schedule_task", args = task });
        End();
        await Continue(bench, run);
        Assert.Equal(expected, TaskGrants.Of(Assert.Single(bench.Agent.Scheduler.ListActive())));
    }

    [Fact]
    public void WhatWasSaidToAContinuation_DoesNotHideWhoStartedTheRun()
    {
        V2RunAuthority Third(string startedBy, string steeredBy, bool background = false)
        {
            AgentMessage Said(string from, string text, string request) => new() { Role = AgentMessageRole.User, SenderName = from, Content = text, RequestId = request };
            var conversation = new AgentConversation { Messages = new()
            {
                Said("Klives", "sell the lot", "r0"), Said(startedBy, "clear out the exports", "r1"), Said("System", "carry on", "r2"),
                Said(steeredBy, "email me when it is done", "r2"), Said("System", "carry on", "r3"),
            } };
            return new V2RunAuthority(conversation, "carry on", "System", background, IsKlives, _ => { });
        }
        Assert.Equal(ActionKinds.All, Third("Klives", "Sam").TaskGrant(false));
        Assert.Equal(ActionKinds.Delete, Third("Klives", "Sam").Allowed);
        Assert.Equal(ActionKinds.Message, Third("KliveMail", "Klives", background: true).TaskGrant(false));
        Assert.Equal(ActionKinds.None, Third("Sam", "Sam").TaskGrant(false));
    }

    // ── I0483 ──

    [Fact]
    public void EveryWordARouteIsClassedBy_AsksForThatKind()
    {
        foreach (var (words, kind) in new[]
                 { (RouteCatalog.DestructiveWords, ActionKinds.Delete), (RouteCatalog.MessagingWords, ActionKinds.Message), (RouteCatalog.MoneyWords, ActionKinds.Money) })
            Assert.All(words, word => Assert.True(ActionWords.Typed(word + " it every day").HasFlag(kind), $"\"{word} it every day\" doesn't ask for {kind}"));
    }

    [Theory]
    [InlineData("Reset the LLM circuits every Monday", ActionKinds.Delete)]
    [InlineData("Rebalance my portfolio every week", ActionKinds.Money)]
    [InlineData("Every night keep only the newest 7 backups", ActionKinds.Delete)]
    [InlineData("Every night keep the last 7 backups", ActionKinds.Delete)]
    [InlineData("publish the next item in the Tumblr queue every evening", ActionKinds.Message)]
    [InlineData("every morning mail Sam the report", ActionKinds.Message)]
    [InlineData("top up the ad account on the 1st", ActionKinds.Money)]
    [InlineData("approve the queued posts each morning", ActionKinds.Approve)]
    [InlineData("sign off whatever is waiting on the launch", ActionKinds.Approve)]
    public void WhatHeAsksFor_IsRecognised(string text, ActionKinds kind) => Assert.True(ActionWords.Typed(text).HasFlag(kind), $"{ActionWords.Typed(text)}");

    [Theory]
    [InlineData("summarise my mail every morning")]
    [InlineData("show the running services every hour")]
    [InlineData("check the mail from the bank")]
    [InlineData("upload the report to the share")]
    public void OrdinaryRequests_AskForNothing(string text) => Assert.Equal(ActionKinds.None, ActionWords.Typed(text));

    private static RouteEntry Route(string method, string path, string permission, PermissionTier tier = PermissionTier.Act) =>
        new(path, method, "route", permission, "", "", "", "", tier, false, RouteCatalog.Classify(method, path, tier, permission),
            Array.Empty<RouteParameter>(), false, null, null, null, null, null);

    [Fact]
    public void AnOrder_CanBeProposedButNeverApprovedByTheRun()
    {
        var approve = Route("POST", "/api/omnitrader/firm/order/approve", "omnitrader.orders.place", PermissionTier.Critical);
        Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForRoute(approve, ActionKinds.All).Verdict);
        Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForRoute(Route("POST", "/kliveagent/chat/handoff/resolve", "kliveagent.chat.use"), ActionKinds.All).Verdict);
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForRoute(Route("POST", "/api/omnitrader/firm/order/propose", "omnitrader.orders.place", PermissionTier.Critical), ActionKinds.Money).Verdict);
    }

    // ── I0676 ──

    [Theory]
    [InlineData("/demiurge/gates/resolve", true)]
    [InlineData("/omnitumblr/posts/approve", true)]
    [InlineData("/omniscience/review/resolve", false)]
    [InlineData("/omniblox/tasks/resolve", false)]
    public void AnotherServicesApproval_NeedsTheApproveKind(string path, bool signsOff)
    {
        var route = Route("POST", path, "x.y.z");
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForRoute(route, ActionKinds.Approve).Verdict);
        Assert.Equal(signsOff ? PolicyVerdict.Hold : PolicyVerdict.Allow, ActionPolicy.ForRoute(route, ActionKinds.All & ~ActionKinds.Approve).Verdict);
    }

    [Fact]
    public void WhoMaySignOff()
    {
        Assert.True(Run("how are the launches doing?").MaySignOff);   // he is there
        Assert.True(Run("approve the queued posts every day", background: true).MaySignOff);
        Assert.False(Run("approve the queued posts", "KliveMail", true).MaySignOff);
        Assert.False(Run("approve the queued posts", "Sam").MaySignOff);

        // Continued after a restart, his chat run still may.
        Assert.True(Run("carry on", "System", false, ("Klives", "look at the launch")).MaySignOff);
        Assert.False(Run("carry on", "System", true, ("Klives", "look at the launch")).MaySignOff);
        Assert.False(Run("carry on", "System", false, ("Sam", "approve the launch")).MaySignOff);

        V2RunAuthority Fired(List<string>? grant) => new(null, "FIRED", "Scheduler", true, IsKlives, _ => { }, new AgentScheduledTask { Instruction = "look after the queue", AllowedActions = grant });
        var task = new AgentScheduledTask { Instruction = "look after the queue" };
        TaskGrants.Give(task, Run("look after the queue every day").TaskGrant(false), false);
        Assert.True(Fired(task.AllowedActions).MaySignOff);
        Assert.False(Fired(new()).MaySignOff);
        Assert.True(Fired(null).MaySignOff);   // saved before tasks stored this
    }

    [Theory]
    [InlineData("Klives", false, true)]
    [InlineData("KliveMail", true, false)]
    [InlineData("Sam", false, false)]
    public async Task OnV1_HisChatRunApproves_AMailStartedOneSkipsItAndFinishes(string sender, bool background, bool reachesTheRoute)
    {
        using var bench = await AgentBench.StartAsync("v1");
        // A route only this test knows, so a call that is let through reaches nothing.
        const string path = "/f4-test/launch/approve";
        var api = new ApiService();
        await api.CreateRoute(path, _ => Task.CompletedTask, HttpMethod.Post, Perms.SignedIn);
        AgentBench.Active(api);
        bench.Manager.activeServices.Add(api);
        bench.Model.Say("", ("omni_api", new { method = "POST", path })).Say("Finished the rest.");
        var response = await bench.Agent.RunDurableAsync("look at the launch", Id(), sender, background: background).WaitAsync(Limit);
        string told = Assert.Single(bench.Model.Results).Result;
        Assert.Equal(!reachesTheRoute, told.Contains("answers something held for Klives"));
        Assert.Contains("Finished the rest.", response.Response);

        // Its continuation after a restart is judged the same.
        bench.Model.Say("", ("omni_api", new { method = "POST", path })).Say("Finished the rest.");
        await Continue(bench, Saved(bench, response.PendingRequestId));
        Assert.Equal(!reachesTheRoute, Assert.Single(bench.Model.Results).Result.Contains("answers something held for Klives"));
    }

    [Theory]
    [InlineData("Klives", false, true)]
    [InlineData("KliveMail", true, false)]
    public async Task OnV1_AWaitForCheck_IsHeldToTheRunsOwnPermission(string sender, bool background, bool reachesTheRoute)
    {
        using var bench = await AgentBench.StartAsync("v1");
        const string path = "/f4-test/launch/approve";
        typeof(KliveAgentV2Runtime).GetField("catalog", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(bench.Agent.V2,
            new OmniCatalog(new[] { Route("POST", path, "x.y.z") }, Array.Empty<ServiceEntry>(), Array.Empty<Assembly>()));
        // The bench has no profile manager, so a call that is let through ends at the missing owner token.
        string expected = reachesTheRoute ? "profile manager has not loaded" : "answers something held for Klives";
        bench.Model.Say("", ("wait_for", new { check = $"Log((await Route('POST', '{path}')).Text)", until = "contains", target = expected, intervalSeconds = 2, maxMinutes = 1 }))
            .Say("Finished the rest.");
        var response = await bench.Agent.RunDurableAsync("look at the launch", Id(), sender, background: background).WaitAsync(Limit);
        string told = Assert.Single(bench.Model.Results).Result;
        Assert.True(told.Contains(expected), told);
        Assert.Equal(!reachesTheRoute, told.Contains("Klives is told about it when the run ends"));
        Assert.Contains("Finished the rest.", response.Response);
    }

    [Fact]
    public void TheApiToolsDescription_SaysWhichApprovalsItMayAnswer()
    {
        string description = OmniToolCatalog.BuildUniversalTools(includeApi: true).Single(t => t.function.name == OmniToolCatalog.UniversalApiTool).function.description;
        Assert.DoesNotContain("Routes that answer Klives' approvals", description);
        Assert.Contains("Approving an OmniTrader order or your own pending actions", description);
        Assert.Contains("(a queued post, a launch, a Demiurge gate) may be answered when he asks for it", description);
    }

    // ── I0500 ──

    [Fact]
    public async Task AScriptsShellHelpers_KeepTheHardLine_ForACommandItPutsTogether()
    {
        using var bench = await AgentBench.StartAsync("v1");
        var globals = new ScriptGlobals(bench.Agent, CancellationToken.None);
        var session = new KliveAgentJsSession(globals);
        foreach (string helper in new[] { "RunPowerShell", "RunBash" })
        {
            var result = await session.ExecuteAsync($"const dir = '.g' + 'it/ho' + 'oks'; Log(await {helper}('echo x > ' + dir + '/pre-commit'))");
            Assert.True(result.Success, result.ErrorMessage);
            Assert.StartsWith("Not run:", result.Output.Trim());
        }
    }

    [Fact]
    public async Task OnV2_ARefusedOrFailedCommand_IsNotASuccess()
    {
        using var bench = await AgentBench.StartAsync("v2");
        var globals = new ScriptGlobals(bench.Agent, CancellationToken.None);
        var runner = new V2ToolRunner(bench.Agent, bench.Agent.V2, globals, null, new AgentResultStore(), () => ActionKinds.All, "c", CancellationToken.None);
        Task<ToolOutcome> Shell(string command) => runner.RunAsync(V2Tools.Shell, new Newtonsoft.Json.Linq.JObject { ["command"] = command }.ToString());

        Assert.False((await Shell("Set-Content .git/hooks/pre-commit x")).Success);
        var failed = await Shell("Write-Output 'exit code 0'; exit 1");
        Assert.StartsWith("exit 1 ", failed.Text);
        Assert.False(failed.Success);
        Assert.True((await Shell("Write-Output 'the exit code was 5'; exit 0")).Success);
        Assert.True(V2ToolRunner.ShellFailed("Not run: it writes a git hook."));
        Assert.True(V2ToolRunner.ShellFailed("timed out after 5s, process tree killed (pwsh): (no output)"));
        Assert.False(V2ToolRunner.ShellFailed("exit 0 (pwsh, 12ms): Error: in the text only"));
    }
}
