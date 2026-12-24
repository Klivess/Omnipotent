using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveAgent.V2;
using Omnipotent.Tests.AuditFixes.R02KliveAgent;
using AgentService = Omnipotent.Services.KliveAgent.KliveAgent;

namespace Omnipotent.Tests.KliveAgentV2;

/// <summary>v2's tool calls are timed in a record of their own, which v1's prompt, tool_speed answer and gate never read.</summary>
public sealed class V2ToolTimesTests
{
    private static V2ToolRunner Runner(AgentBench bench) => new(bench.Agent, bench.Agent.V2, new ScriptGlobals(bench.Agent, CancellationToken.None),
        null, new AgentResultStore(), () => ActionKinds.None, "c", CancellationToken.None);

    private static void Give(AgentBench bench, string property, KliveAgentToolSpeed speed) =>
        typeof(AgentService).GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(bench.Agent, speed);

    [Fact]
    public async Task AFinishedCall_IsTimed_AndV1sRecordStaysAsItWas()
    {
        using var bench = await AgentBench.StartAsync("v2");
        KliveAgentToolSpeed v1 = new(), v2 = new();
        for (int i = 0; i < 10; i++) v1.Record("grep", null, 200, ToolCallOutcome.Ok);
        string block = v1.BuildPromptBlock(true), described = v1.Describe();
        Give(bench, "ToolSpeed", v1);
        Give(bench, "V2ToolSpeed", v2);
        var runner = Runner(bench);

        await runner.RunAsync(V2Tools.ReadResult, """{"id":"r1"}""");
        await runner.RunAsync(V2Tools.CallRoute, """{"method":"GET","path":"/no/such/private-word"}""");
        await runner.RunAsync("a_tool_nobody_has", "{}");

        var rows = v2.BuildReport().Tools;
        Assert.Equal(new[] { "v2:call_route", "v2:read_result" }, rows.Select(r => r.Key).Order());
        Assert.DoesNotContain("private-word", JsonConvert.SerializeObject(rows));
        Assert.Equal(1, rows.Single(r => r.Key == "v2:call_route").Errors);
        Assert.Equal(block, v1.BuildPromptBlock(true));
        Assert.Equal(described, v1.Describe());
        // The page's report has both; the ranking per goal is v1's.
        var both = v1.BuildReport(v2);
        Assert.Equal(new[] { "grep", "v2:call_route", "v2:read_result" }, both.Tools.Select(r => r.Key).Order());
        Assert.Equal(JsonConvert.SerializeObject(v1.BuildReport().Families), JsonConvert.SerializeObject(both.Families));
    }

    [Theory]
    [InlineData("service_op", """{"service":"OmniTrader","op":"paper_get","args":{"id":"private-word"}}""", "OmniTrader paper_get")]
    [InlineData("service_op", """{"service":"OmniTrader","op":"tell me about private-word"}""", "OmniTrader")]
    [InlineData("shell", """{"command":"docker ps private-word"}""", "host docker")]
    [InlineData("shell", """{"command":"$env:KEY='private-word'","target":"desktop"}""", "desktop")]
    [InlineData("shell", """{"command":"'private-word' | clip"}""", "host")]
    [InlineData("web", """{"action":"fetch","url":"https://private-word"}""", "fetch")]
    [InlineData("web", """{"query":"private-word"}""", "search")]
    [InlineData("memory", """{"action":"Remember","text":"private-word"}""", "remember")]
    [InlineData("memory", """{"action":"private-word"}""", "recall")]
    [InlineData("agent_tool", """{"name":"grep","args":{"pattern":"private-word"}}""", "grep")]
    [InlineData("agent_tool", """{"name":"private-word"}""", null)]
    [InlineData("call_route", """{"path":"/x/private-word"}""", null)]
    [InlineData("run_csharp", """{"code":"private-word"}""", null)]
    [InlineData("run_csharp", """{"code":"private-word","compileOnly":true}""", "compile")]
    public void AnOperation_NeverCarriesWhatTheCallWasAbout(string tool, string args, string? expected) =>
        Assert.Equal(expected, V2ToolTimes.OperationOf(tool, JObject.Parse(args), null));

    [Fact]
    public void HowACallEnded()
    {
        static ToolOutcome Failed(string text, AgentScriptResult? script = null, string? held = null, bool timedOut = false) => new(false, text, 1, script, held, TimedOut: timedOut);
        Assert.Equal(ToolCallOutcome.Stopped, V2ToolTimes.OutcomeOf(null, true));
        Assert.Equal(ToolCallOutcome.Ok, V2ToolTimes.OutcomeOf(new ToolOutcome(true, "x", 1), false));
        Assert.Equal(ToolCallOutcome.Error, V2ToolTimes.OutcomeOf(Failed("HTTP 500"), false));
        Assert.Equal(ToolCallOutcome.Stopped, V2ToolTimes.OutcomeOf(Failed("was cut off"), true));
        Assert.Equal(ToolCallOutcome.Overran, V2ToolTimes.OutcomeOf(Failed("x failed", timedOut: true), false));
        Assert.Equal(ToolCallOutcome.Overran, V2ToolTimes.OutcomeOf(Failed("timed out after 120s, process tree killed"), false));
        Assert.Equal(ToolCallOutcome.Overran, V2ToolTimes.OutcomeOf(Failed("x", new AgentScriptResult { FailureKind = "timeout" }), false));
        Assert.Equal(ToolCallOutcome.Stopped, V2ToolTimes.OutcomeOf(Failed("x", new AgentScriptResult { FailureKind = "stopped" }), false));
        // Nothing ran, so there is no time to keep.
        Assert.Null(V2ToolTimes.OutcomeOf(Failed("Held for Klives: x.", held: "x"), false));
        Assert.Null(V2ToolTimes.OutcomeOf(Failed("Not run: x."), false));
        Assert.Null(V2ToolTimes.OutcomeOf(Failed("Not called: x."), false));
    }

    [Fact]
    public async Task AStoppedCall_IsCounted_AndNotTimed_AlsoAfterARestart()
    {
        string file = Path.Combine(Path.GetTempPath(), "v2-times-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var speed = new KliveAgentToolSpeed(file);
            for (int i = 0; i < 10; i++) speed.RecordOperation("v2:shell", "host docker", 100, ToolCallOutcome.Ok);
            speed.RecordOperation("v2:shell", "host docker", 900_000, ToolCallOutcome.Stopped);
            speed.RecordOperation("v2:computer", null, 900_000, ToolCallOutcome.Stopped);
            await speed.SaveAsync();
            var again = new KliveAgentToolSpeed(file);
            await again.LoadAsync();
            foreach (var record in new[] { speed, again })
            {
                var rows = record.BuildReport().Tools.ToDictionary(r => r.Key);
                Assert.Equal((100L, 1L, ToolSpeedTier.Instant), (rows["v2:shell host docker"].WorstMs, rows["v2:shell host docker"].Stopped, rows["v2:shell host docker"].Tier));
                Assert.Equal((0, 1L), (rows["v2:computer"].Samples, rows["v2:computer"].Stopped));
            }
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void ARecordWithoutStoppedCalls_IsReportedAsBefore()
    {
        var speed = new KliveAgentToolSpeed();
        speed.Record("grep", null, 200, ToolCallOutcome.Ok);
        Assert.DoesNotContain("topped", JsonConvert.SerializeObject(speed.BuildReport()));
    }
}
