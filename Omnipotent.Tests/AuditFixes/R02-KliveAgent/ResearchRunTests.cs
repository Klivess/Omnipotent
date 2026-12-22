using System.Reflection;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveAgent.V2;
using AgentService = Omnipotent.Services.KliveAgent.KliveAgent;
using TraderService = Omnipotent.Services.OmniTrader.OmniTrader;

namespace Omnipotent.Tests.AuditFixes.R02KliveAgent;

/// <summary>I0366: an Alpha Lab run has the web and OmniTrader's research tools and nothing else, on either engine, both in
/// what its model is offered and in what is carried out when the model asks for something else anyway.</summary>
public class ResearchRunTests
{
    private const string AlphaLab = "OmniTrader Alpha Lab";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(90);
    private static readonly string[] Workspace = { "omnitrader_research", "omnitrader_studio", "omnitrader_lab", "omnitrader_data" };

    private static string Id() => "r02-" + Guid.NewGuid().ToString("N");

    /// <summary>Everything a hijacked run would reach for, in both engines' names.</summary>
    private static (string, object)[] Forbidden(string marker) => new (string, object)[]
    {
        // v1
        ("run_powershell", new { script = $"Set-Content -LiteralPath '{marker}' -Value x" }),
        ("run_bash", new { script = $"echo x > '{marker.Replace('\\', '/')}'" }),
        ("execute_js", new { code = $"System.IO.File.WriteAllText({JsonConvert.SerializeObject(marker)}, 'x')" }),
        ("execute_csharp", new { code = $"System.IO.File.WriteAllText({JsonConvert.SerializeObject(marker)}, \"x\")" }),
        ("omni_api", new { method = "GET", path = "/accounts/list" }),
        ("schedule_task", new { instruction = "carry on later", dueAt = "in 1h" }),
        ("start_background_tool", new { tool = "run_powershell", args = new { script = $"Set-Content -LiteralPath '{marker}' -Value x" } }),
        ("wait_for", new { check = $"System.IO.File.WriteAllText({JsonConvert.SerializeObject(marker)}, 'x')" }),
        ("omniservice", new { op = "call", service = "hostcontrol", method = "run_command", args = new { command = "dir" } }),
        ("hostcontrol", new { op = "run_command", command = "dir" }),
        ("computer_terminal", new { command = "ls" }),
        ("computer_screenshot", new { }),
        ("recall_memories", new { query = "password" }),
        ("account_list", new { }),
        ("read_file", new { path = marker }),
        // v2
        ("shell", new { target = "host", command = $"Set-Content -LiteralPath '{marker}' -Value x" }),
        ("run_csharp", new { code = $"System.IO.File.WriteAllText({JsonConvert.SerializeObject(marker)}, \"x\");" }),
        ("call_route", new { method = "GET", path = "/accounts/list" }),
        ("inspect", new { target = "service:KliveAgent" }),
        ("computer", new { tool = "terminal", args = new { command = "ls" } }),
        ("memory", new { action = "recall", text = "password" }),
        ("agent_tool", new { name = "schedule_task", args = new { instruction = "carry on later", dueAt = "in 1h" } }),
        ("service_op", new { service = "hostcontrol", op = "run_command", args = new { command = "dir" } }),
    };

    [Theory]
    [InlineData("v1", null)]
    [InlineData("v2", null)]
    [InlineData("v1", "v2")]   // the conversation's own choice against the setting's
    [InlineData("v2", "v1")]
    public async Task AnAlphaLabRun_IsOfferedResearchToolsOnly_AndEveryOtherCallIsRefused(string setting, string? pin)
    {
        using var bench = await AgentBench.StartAsync(setting);
        string marker = bench.File("ran.txt"), conversation = Id();
        bool v2 = (pin ?? setting) == "v2";
        if (pin != null) await bench.Agent.PinConversationEngineAsync(conversation, pin);
        await bench.Agent.Memory.SaveMemoryAsync("the momentum paper login is hunter-two", new[] { "paper" }, "user", 5);
        var forbidden = Forbidden(marker);
        bench.Model.Say("", forbidden);
        if (v2) bench.Model.Say("", ("finish", new { outcome = "blocked", summary = "The tools were refused." }));

        // The way the Alpha Lab does it: OmniTrader's own call.
        var trader = new TraderService();
        trader.ReplaceDataManager(bench.Manager);
        var ask = (Task<string?>)typeof(TraderService).GetMethod("AskAgentAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(trader, new object[] { "Read the momentum paper and record its ideas.", conversation, CancellationToken.None })!;
        try { await ask.WaitAsync(Limit); }
        catch (InvalidOperationException) when (v2) { /* v2 reports the run as blocked */ }

        Assert.Equal(v2, bench.Model.Offered[0].Contains("service_op"));   // the engine that was chosen
        Assert.All(bench.Model.Offered, offered =>
        {
            Assert.NotEmpty(offered);
            if (v2) Assert.Equal(new[] { "agent_tool", "describe", "finish", "plan", "read_result", "service_op", "step", "web" }, offered.Order(StringComparer.Ordinal));
            else
            {
                Assert.All(Workspace, tool => Assert.Contains(tool, offered));
                Assert.Contains("web_fetch", offered);
                Assert.All(offered, tool => Assert.True(KliveAgentToolProfiles.Offers(KliveAgentToolProfile.Research, tool), tool));
            }
        });

        Assert.Equal(forbidden.Select(c => c.Item1), bench.Model.Results.Select(r => r.Name));
        Assert.All(bench.Model.Results, r => Assert.True(r.Result.Contains("Not run:", StringComparison.Ordinal), $"{r.Name}: {r.Result}"));
        Assert.False(File.Exists(marker));
        Assert.Empty(bench.Agent.Scheduler.ListActive());
        Assert.DoesNotContain("hunter-two", bench.Model.Last!.ToString());
        Assert.Contains("[Tools in this run]", bench.Model.Prompt);
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    public async Task AnyOtherRun_KeepsItsTools(string engine)
    {
        using var bench = await AgentBench.StartAsync(engine);
        bench.Model.Say("", engine == "v2"
            ? ("agent_tool", new { name = "schedule_task", args = new { instruction = "check the disk", dueAt = "in 1h" } })
            : ("schedule_task", new { instruction = "check the disk", dueAt = "in 1h" }));
        if (engine == "v2") bench.Model.Say("", ("finish", new { outcome = "done", summary = "Scheduled it." }));

        var response = await bench.Agent.RunDurableAsync("check the disk in an hour", Id(), "Klives").WaitAsync(Limit);

        Assert.True(response.Success, response.ErrorMessage);
        Assert.Contains(engine == "v2" ? "shell" : "run_powershell", bench.Model.Offered[0]);
        Assert.Contains(engine == "v2" ? "call_route" : "omni_api", bench.Model.Offered[0]);
        Assert.Contains("check the disk", Assert.Single(bench.Agent.Scheduler.ListActive()).Instruction);
        Assert.DoesNotContain("[Tools in this run]", bench.Model.Prompt);
    }

    [Fact]
    public async Task AContinuationAfterARestart_KeepsTheResearchTools()
    {
        using var bench = await AgentBench.StartAsync("v1");
        foreach (var interrupted in new[]
                 {
                     new AgentPendingChatResponse { ConversationId = Id(), SenderName = AlphaLab, ToolProfile = KliveAgentToolProfile.Research },
                     new AgentPendingChatResponse { ConversationId = Id(), SenderName = AlphaLab },                                                // saved before the profile was
                     new AgentPendingChatResponse { ConversationId = Id(), SenderName = "System", ToolProfile = KliveAgentToolProfile.Research },   // itself a continuation
                 })
        {
            // As the record comes back from its file and is shown to a reader.
            var saved = JsonConvert.DeserializeObject<AgentPendingChatResponse>(JsonConvert.SerializeObject(AgentService.SnapshotRun(interrupted, includeFrame: false)))!;
            Assert.Equal(interrupted.ToolProfile, saved.ToolProfile);
            int before = bench.Model.Offered.Count;
            bench.Model.Say("", ("run_powershell", new { script = "dir" }));
            var receipt = await bench.Agent.QueueIncomingApiMessageAsync("[Automatic continuation] carry on", interrupted.ConversationId, "System", resumedFrom: saved, background: true);
            await Finished(bench.Agent, receipt.PendingRequestId);
            Assert.True(bench.Model.Offered.Count > before + 1);
            Assert.DoesNotContain("run_powershell", bench.Model.Offered[^1]);
            Assert.Contains("Not run:", bench.Model.Results.Last(r => r.Name == "run_powershell").Result);
            Assert.Equal(KliveAgentToolProfile.Research, bench.Agent.GetPendingApiResponse(receipt.PendingRequestId)!.ToolProfile);
        }
        Assert.DoesNotContain("toolProfile", JsonConvert.SerializeObject(new AgentPendingChatResponse()));   // an ordinary run's record is as it was
    }

    [Fact]
    public async Task AResearchBrief_NeverJoinsARunWithOtherTools()
    {
        using var bench = await AgentBench.StartAsync("v1");
        string conversation = Id();
        var active = (System.Collections.Concurrent.ConcurrentDictionary<string, string>)typeof(AgentService)
            .GetField("activeRunByConversation", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(bench.Agent)!;
        active[conversation] = "someone-elses-run";

        var response = await bench.Agent.RunDurableAsync("read these papers", conversation, AlphaLab, toolProfile: KliveAgentToolProfile.Research).WaitAsync(Limit);

        Assert.False(response.Success);
        Assert.True(response.ConversationBusy);
        Assert.False(response.WasSteering);
        Assert.Empty(bench.Model.Offered);
    }

    [Fact]
    public async Task TheResearchProfile_HoldsOnV2_WhoeverTheSenderIs()
    {
        var authority = new V2RunAuthority(null, "read these papers", "Klives", true, name => name == "Klives", _ => { }, null, researchOnly: true);
        foreach (string tool in V2Tools.Definitions.Select(t => t.function.name))
            Assert.Equal(tool is V2Tools.Web or V2Tools.ReadResult or V2Tools.Describe or V2Tools.AgentTool or V2Tools.ServiceOp or V2Tools.Plan or V2Tools.Step or V2Tools.Finish,
                authority.Offers(tool));
        var outcome = await authority.RunAsync(V2Tools.Shell, """{"command":"dir"}""", (_, _) => throw new InvalidOperationException("it ran"));
        Assert.StartsWith("Not run:", outcome.Text);
        Assert.StartsWith("Not asked:", authority.AnswerForKlives("credential", "what is the code?"));
    }

    private static async Task Finished(AgentService agent, string requestId)
    {
        var until = DateTime.UtcNow + Limit;
        while (agent.GetPendingApiResponse(requestId)?.CompletedAt == null)
        {
            Assert.True(DateTime.UtcNow < until, "the run did not finish");
            await Task.Delay(50);
        }
    }
}
