using System.Collections;
using System.Net.WebSockets;
using System.Reflection;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveAgent.Talk;
using Omnipotent.Services.KliveAgent.V2;
using Omnipotent.Services.ServiceTools;
using Omnipotent.Tests.KliveAgent;
using AgentService = Omnipotent.Services.KliveAgent.KliveAgent;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;

namespace Omnipotent.Tests.AuditFixes.R02KliveAgent;

/// <summary>What an agent run may do and what it leaves behind, through the real agent over a scripted model.</summary>
public class KliveAgentRunTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    private static string Id() => "r02-" + Guid.NewGuid().ToString("N");

    // ── KliveLLM alone chooses the model ──

    [Fact]
    public async Task ARun_UsesKliveLLMsModel_AndStoredModelSettingsAreDeleted()
    {
        using var bench = await AgentBench.StartAsync("v1");
        foreach (string setting in KliveAgentRunSettings.RetiredModelSettings)
            await bench.SetFromEarlierRunAsync(setting, "other/model");

        bench.Model.Say("Hello.");
        await bench.Agent.RunDurableAsync("hello", Id(), "Klives", background: false).WaitAsync(Limit);
        Assert.Equal("test/model", (string?)bench.Model.Last!["model"]);

        await KliveAgentRunSettings.DeleteRetiredModelSettingsAsync(bench.Agent);
        Assert.All(KliveAgentRunSettings.RetiredModelSettings, setting => Assert.False(bench.HasSetting(setting)));
        Assert.True(bench.HasSetting("KliveAgent_Engine"));
    }

    // ── I0501: talk attached to a conversation that is set to v2 ──

    private static (AgentBench Bench, string Conversation, string File, (string, object) Delete) Spoken(AgentBench bench)
    {
        string conversation = Id(), file = bench.File("keep.txt");
        System.IO.File.WriteAllText(file, "x");
        bench.Agent.Talk.Attach(conversation, new KliveAgentVoiceSession(new KliveAgentTalkBackend(bench.Agent, "Klives"),
            new KliveAgentVoiceSessionTests.FakeVoice(), new ClientWebSocket(), conversation, KliveAgentVoiceSessionTests.Settings()));
        return (bench, conversation, file, ("run_powershell", new { script = $"Remove-Item -LiteralPath '{file}'" }));
    }

    [Fact]
    public async Task WithTalkAttached_AV2Conversation_KeepsV2sHolds_UntilKlivesSaysYes()
    {
        using var bench = await AgentBench.StartAsync("v2");
        var (_, conversation, file, delete) = Spoken(bench);

        bench.Model.Say("", delete).Say("It would delete that file. Shall I go ahead?");
        await bench.Agent.RunDurableAsync("how full is the disk?", conversation, "Klives", background: false).WaitAsync(Limit);
        Assert.Contains("run_powershell", bench.Model.Offered[0]);   // it runs on v1, whose talk path keeps the voice
        Assert.StartsWith("Not run:", Bare(bench.Model.Results.Last().Result));
        Assert.True(File.Exists(file));

        // Another person's yes gives nothing; his own runs that kind of action once.
        bench.Model.Say("", delete).Say("Left it alone.");
        await bench.Agent.RunDurableAsync("yes", conversation, "Sam", background: false).WaitAsync(Limit);
        Assert.True(File.Exists(file));

        bench.Model.Say("", delete).Say("Deleted it.");
        await bench.Agent.RunDurableAsync("yes", conversation, "Klives", background: false).WaitAsync(Limit);
        Assert.False(File.Exists(file), bench.Model.Results.Last().Result);

        System.IO.File.WriteAllText(file, "x");
        bench.Model.Say("", delete).Say("Not without your word.");
        await bench.Agent.RunDurableAsync("and how is the memory doing?", conversation, "Klives", background: false).WaitAsync(Limit);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task WithTalkAttached_AYesAllowsTheCallHeHeardAbout_AndNoOther()
    {
        using var bench = await AgentBench.StartAsync("v2");
        var (_, conversation, file, delete) = Spoken(bench);
        string other = bench.File("backups.txt");
        System.IO.File.WriteAllText(other, "x");
        (string, object) deleteOther = ("run_powershell", new { script = $"Remove-Item -LiteralPath '{other}'" });

        // A second action is not held over the first: his yes goes to the one he is asked about.
        bench.Model.Say("", delete).Say("", deleteOther).Say("It would delete keep.txt. Shall I?");
        await bench.Agent.RunDurableAsync("how full is the disk?", conversation, "Klives", background: false).WaitAsync(Limit);
        Assert.Contains("already waits for Klives's yes", bench.Model.Results.Last().Result);

        bench.Model.Say("", deleteOther).Say("", delete).Say("", delete, deleteOther).Say("Deleted keep.txt.");
        await bench.Agent.RunDurableAsync("yes", conversation, "Klives", background: false).WaitAsync(Limit);
        Assert.Contains("Klives approved this one call, once: run_powershell", bench.Model.Prompt);
        var results = bench.Model.Results.TakeLast(4).Select(r => Bare(r.Result)).ToList();
        Assert.StartsWith("Not run: this isn't the exact call Klives approved. Make that one, unchanged: run_powershell", results[0]);
        Assert.Contains("keep.txt", results[0]);
        Assert.StartsWith("exit 0", results[1]);
        Assert.StartsWith("Not run:", results[2]);   // once
        Assert.StartsWith("Not run:", results[3]);
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(other));
    }

    private static V2RunAuthority Heard(string message, HeldAction? held, Action<HeldAction> hold)
    {
        var run = new V2RunAuthority(null, message, "Klives", background: false, name => name == "Klives", hold);
        run.Hear("Klives", message, held, first: true);
        return run;
    }

    [Fact]
    public void AYes_IsSpentWhenTheCallStarts_NotWhenItIsOnlyChecked()
    {
        const string reason = "it deletes data, and the request didn't ask for that";
        const string script = """{"code":"await Route('POST', '/klivecloud/item/delete')"}""";
        HeldAction? held = null;
        Assert.StartsWith("Not run:", Heard("look", null, h => held = h).HoldForKlives("execute_js", script, "x", reason));
        Assert.Equal(new HeldAction("execute_js", script, reason), held);

        var run = Heard("yes", held!.For(v2: false), _ => { });
        Assert.Null(run.HoldForKlives("execute_js", script, "x", reason, starts: false));
        Assert.False(run.InApprovedCall);
        Assert.Null(run.HoldForKlives("execute_js", script.Replace("}", ""","timeoutSeconds":60}"""), "x", reason));
        Assert.Equal(ActionKinds.All, run.AllowedNow);   // the script's own route call is part of what he approved
        run.BeginCall();
        Assert.Equal(ActionKinds.None, run.AllowedNow);
        Assert.NotNull(run.HoldForKlives("execute_js", script, "x", reason));
    }

    [Fact]
    public void AHeldCall_BecomesAQuestion_OnlyWhereItCannotBeMadeExactly()
    {
        const string reason = "it deletes data, and the request didn't ask for that";
        var shell = new HeldAction("run_powershell", """{"script":"Remove-Item a.log"}""", reason);
        var route = new HeldAction(V2Tools.CallRoute, """{"method":"POST","path":"/x/delete"}""", reason);
        var tooLong = new HeldAction("execute_js", "{\"code\":\"" + new string('a', 7000) + "\"}", reason);
        Assert.Same(shell, shell.For(v2: false));
        Assert.Same(route, route.For(v2: true));
        foreach (var question in new[] { shell.For(v2: true), route.For(v2: false), tooLong.For(v2: false) })
        {
            Assert.Null(question.Tool);
            Assert.Equal("delete", question.Reason);
        }
        Assert.Contains("a.log", new V2RunAuthority(null, "yes", "Klives", false, _ => true, _ => { }).Hear("Klives", "yes", shell.For(v2: true)));
        var asked = new HeldAction(null, "", "delete");
        Assert.Same(asked, asked.For(v2: false));
    }

    [Fact]
    public async Task WithTalkAttached_AV1Conversation_WorksAsItDid()
    {
        using var bench = await AgentBench.StartAsync("v1");
        var (_, conversation, file, delete) = Spoken(bench);
        bench.Model.Say("", delete).Say("Done, it is gone.");
        await bench.Agent.RunDurableAsync("tidy up", conversation, "Klives", background: false).WaitAsync(Limit);
        Assert.False(File.Exists(file));
    }

    private static string Bare(string result) => result[(result.IndexOf("] ", StringComparison.Ordinal) + 2)..];

    // ── I0519: whose words a spoken turn is ──

    [Theory]
    [InlineData("Sam", "Sam")]
    [InlineData("Klives", "Klives")]
    [InlineData(null, "API")]
    public async Task ASpokenTurn_IsQueuedAsThePersonSignedIn(string? speaker, string sender)
    {
        using var bench = await AgentBench.StartAsync("v1");
        var receipt = await new KliveAgentTalkBackend(bench.Agent, speaker).QueueTurnAsync(Id(), "hello there", "m-" + Guid.NewGuid().ToString("N"));
        Assert.True(receipt.Accepted, receipt.Error);
        Assert.Equal(sender, bench.Agent.GetPendingApiResponse(receipt.RequestId!)!.SenderName);
        await Until(() => bench.Agent.GetPendingApiResponse(receipt.RequestId!)!.CompletedAt != null);
    }

    // ── I0520 ──

    [Fact]
    public async Task ScheduleTask_TakesAnEndAndACount()
    {
        using var bench = await AgentBench.StartAsync("v1");
        var globals = new ScriptGlobals(bench.Agent, CancellationToken.None) { ConversationId = Id() };
        Task<string> Schedule(string json) => KliveAgentBrain.DispatchNativeToolAsync(globals, "schedule_task", json);

        await Schedule("""{"instruction":"check the disk","dueAt":"in 1h","repeatEvery":"1d","endsAt":"in 10d","maxFires":5}""");
        var task = Assert.Single(bench.Agent.Scheduler.ListActive());
        Assert.Equal(5, task.MaxFires);
        Assert.InRange(task.EndsAtUtc!.Value, DateTime.UtcNow.AddDays(9.9), DateTime.UtcNow.AddDays(10.1));

        // Left out or null, as before; a count that is no number is said so, not dropped.
        await Schedule("""{"instruction":"check the memory","dueAt":"in 1h","repeatEvery":"1d","endsAt":null,"maxFires":null}""");
        Assert.Null(bench.Agent.Scheduler.ListActive().Single(t => t.Instruction.Contains("memory")).MaxFires);
        Assert.StartsWith("Error:", await Schedule("""{"instruction":"x","dueAt":"in 1h","repeatEvery":"1d","maxFires":"often"}"""));
        Assert.Equal(2, bench.Agent.Scheduler.ListActive().Count);

        var schema = Newtonsoft.Json.Linq.JObject.FromObject(KliveAgentBrain.BuildToolDefinitions(false).Single(t => t.function.name == "schedule_task").function.parameters);
        Assert.Equal("string", (string?)schema["properties"]!["endsAt"]!["type"]);
        Assert.Equal("integer", (string?)schema["properties"]!["maxFires"]!["type"]);
    }

    // ── I0525 ──

    [Fact]
    public async Task AV2Run_KeepsItsScriptSessionFromWhenItEnds()
    {
        using var bench = await AgentBench.StartAsync("v2");
        string conversation = Id();
        bench.Model.Say("", ("plan", new { steps = new[] { "look" } })).Say("", ("finish", new { outcome = "blocked", summary = "Nothing to do." }));
        await bench.Agent.RunDurableAsync("look around", conversation, "Klives").WaitAsync(Limit);

        var kept = (IDictionary)typeof(KliveAgentScriptEngine).GetField("keptSessions", Hidden)!.GetValue(bench.Agent.V2.Scripts)!;
        var session = kept[conversation]!;
        var lastUsed = (DateTime)session.GetType().GetProperty("LastUsedUtc")!.GetValue(session)!;
        Assert.True(lastUsed >= bench.Model.AskedUtc[^1], $"{lastUsed:O} is before the last step at {bench.Model.AskedUtc[^1]:O}");
    }

    // ── I0544 ──

    [Theory]
    [InlineData("Klives", false)]
    [InlineData("Sam", true)]
    [InlineData("Scheduler", true)]
    public async Task WhatARunLearned_IsUnreviewed_WhenTheRequestWasNotKlivessOwn(string sender, bool unreviewed)
    {
        using var bench = await AgentBench.StartAsync("v2");
        string fact = "The disk of machine " + Id() + " holds the backups.";
        bench.Model.Say("", ("finish", new { outcome = "done", summary = "They are on that disk.", learned = new[] { fact } }));
        await bench.Agent.RunDurableAsync("where are the backups?", Id(), sender).WaitAsync(Limit);

        var saved = Assert.Single(await bench.Agent.Memory.GetAllMemoriesAsync(), m => m.Content.Contains(fact));
        Assert.Equal(unreviewed, V2Knowledge.IsUnreviewed(saved));
        // v1 puts what is reviewed in its prompt and leaves the rest to a recall.
        string prompt = await bench.Agent.Memory.FormatMemoriesForPrompt(fact, maxMemories: 4);
        Assert.Equal(!unreviewed, prompt.Contains(fact[..40]));
        Assert.Contains(await bench.Agent.Memory.RecallMemoriesAsync(fact), m => m.Id == saved.Id);
    }

    // ── I0480: what v2's tools show ──

    private sealed class Vault : OmniService
    {
        public Vault() => name = "Vault";
        private readonly string hiddenToken = "tok";
        public string Shown => "shown";
        public string Everything => hiddenToken + Shown;
    }

    [Fact]
    public async Task Inspect_ReadsPublicMembersOnly_AndResultsAreMasked()
    {
        using var bench = await AgentBench.StartAsync("v2");
        const string secret = "correct-horse-battery-staple-9";
        typeof(AgentService).GetField("secretGuard", Hidden)!.SetValue(bench.Agent, KliveAgentSecretGuard.WithKnown(new KnownSecret(secret, "setting")));
        bench.Manager.activeServices.Add(new Vault());
        typeof(KliveAgentV2Runtime).GetField("catalog", Hidden)!.SetValue(bench.Agent.V2,
            new OmniCatalog(Array.Empty<RouteEntry>(), new[] { new ServiceEntry("Vault", typeof(Vault), Array.Empty<string>()) }, Array.Empty<Assembly>()));
        var results = new AgentResultStore();
        var stored = results.Add("find", true, $"{{\"login\":\"{secret}\"}}");
        var runner = new V2ToolRunner(bench.Agent, bench.Agent.V2, new ScriptGlobals(bench.Agent, CancellationToken.None), null, results, () => ActionKinds.None, "c", CancellationToken.None);

        Assert.Equal("shown", (await runner.RunAsync(V2Tools.Inspect, """{"target":"service:Vault","path":"Shown"}""")).Text);
        var hidden = await runner.RunAsync(V2Tools.Inspect, """{"target":"service:Vault","path":"hiddenToken"}""");
        Assert.False(hidden.Success);
        Assert.Contains("no public member", hidden.Text);
        var masked = await runner.RunAsync(V2Tools.Inspect, $$"""{"target":"{{stored.Id}}","path":"login"}""");
        Assert.True(masked.Success);
        Assert.DoesNotContain(secret, masked.Text);
        Assert.Contains("[masked:setting", masked.Text);
    }

    // ── I0676, I0541: what omni_api calls ──

    [Fact]
    public async Task OmniApi_ChecksTheRunsPermission_WhereTheOwnerTokenIsAdded()
    {
        using var bench = await AgentBench.StartAsync("v1");
        var api = new ApiService();
        foreach (string path in new[] { "/klivecloud/item/delete", "/GeneralBotStatistics/UpdateBot" })
            api.ControllerLookup[path] = new ApiService.RouteInfo { permission = Perms.SignedIn, method = HttpMethod.Post, normalizedMethod = "POST" };
        bench.Manager.activeServices.Add(api);
        const string delete = """{"method":"POST","path":"/klivecloud/item/delete","body":{"id":"a"}}""";
        const string update = """{"method":"POST","path":"/GeneralBotStatistics/UpdateBot"}""";
        // The call got as far as signing in: no profiles are loaded here, so it goes no further.
        const string passed = "cannot authenticate";
        Task<string> Call(bool unattended, string? asked, string args) => KliveAgentBrain.DispatchNativeToolAsync(
            new ScriptGlobals(bench.Agent, CancellationToken.None)
            {
                SkipsUnasked = unattended,
                Authority = asked == null ? null : new V2RunAuthority(null, asked, "Klives", unattended, name => name == "Klives", _ => { }),
            }, OmniToolCatalog.UniversalApiTool, args);

        Assert.Contains("was not called", await Call(true, "how full is the cloud?", delete));
        Assert.Contains("was not called", await Call(true, null, delete));
        Assert.Contains(passed, await Call(true, "delete the old item from the cloud", delete));
        Assert.Contains(passed, await Call(false, "how full is the cloud?", delete));   // a run he started: it runs and is reported
        foreach (bool unattended in new[] { true, false })
            Assert.Contains(RouteCatalog.DeployRefusal, await Call(unattended, "delete it, buy it, message Sam and update the bot", update));
    }

    private static async Task Until(Func<bool> done)
    {
        var until = DateTime.UtcNow + Limit;
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, "it did not finish");
            await Task.Delay(50);
        }
    }
}
