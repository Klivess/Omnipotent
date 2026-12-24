using System.Diagnostics;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveAgent.V2;
using Omnipotent.Tests.AuditFixes.R02KliveAgent;

namespace Omnipotent.Tests.KliveAgent;

/// <summary>Alone, because the count of scripts left behind is one for the whole process.</summary>
[CollectionDefinition("Blocked scripts", DisableParallelization = true)]
public sealed class BlockedScriptsCollection;

/// <summary>
/// A script inside a .NET method that blocks cannot be ended: it costs the run its budget and no more, the next script
/// gets a fresh session, what was left behind never reaches that one, and there are never many of them.
/// </summary>
[Collection("Blocked scripts")]
public sealed class KliveAgentBlockedScriptTests : IDisposable
{
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(500), Long = TimeSpan.FromSeconds(30);
    private readonly Blocker blocker = new();

    internal sealed class Blocker
    {
        public readonly ManualResetEventSlim Open = new(), Entered = new();
        public string Wait()
        {
            Entered.Set();
            Open.Wait(TimeSpan.FromSeconds(60));   // never holds a thread for good, whatever a test does
            return "late words";
        }
    }

    public void Dispose()
    {
        blocker.Open.Set();
        SpinWait.SpinUntil(() => KliveAgentScriptEngine.AbandonedScriptsRunning == 0, Long);
    }

    private (KliveAgentJsSession Session, ScriptGlobals Globals) NewSession(CancellationToken token = default, bool klivesWaits = false)
    {
        var globals = new ScriptGlobals(null!, token) { Authority = new V2RunAuthority(null, "look", "Klives", !klivesWaits, _ => true, _ => { }) };
        var session = new KliveAgentJsSession(globals);
        session.SetGlobal("blocker", blocker);
        return (session, globals);
    }

    [Fact]
    public async Task ABlockedScript_CostsItsBudget_AndSaysTheCallMayStillRun()
    {
        var (session, _) = NewSession();
        var timer = Stopwatch.StartNew();
        var r = await session.ExecuteAsync("Log('before'); blocker.Wait(); Log('after')", Budget);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(10), timer.Elapsed.ToString());
        Assert.False(r.Success);
        Assert.Equal("timeout", r.FailureKind);
        Assert.Equal("before", r.Output);
        Assert.Contains("may still be running", r.ErrorMessage);
        Assert.Contains("variables from earlier scripts are gone", r.ErrorMessage);
        Assert.DoesNotContain("really was stopped", r.ErrorMessage);
        Assert.True(session.Abandoned);
        Assert.Equal(1, KliveAgentScriptEngine.AbandonedScriptsRunning);

        blocker.Open.Set();
        Assert.True(SpinWait.SpinUntil(() => KliveAgentScriptEngine.AbandonedScriptsRunning == 0, Long));
        Assert.Equal("timeout", r.FailureKind);   // what it was answered with stays as it was
        Assert.Equal("before", r.Output);
    }

    [Fact]
    public async Task TheNextScript_GetsAFreshSession_TheOldOneNeverReaches()
    {
        var engine = new KliveAgentJsEngine();
        var (session, globals, _) = engine.AcquireConversationSession("c", () => new ScriptGlobals(null!) { ConversationId = "c" }, TimeSpan.FromMinutes(20));
        session.SetGlobal("blocker", blocker);
        Assert.True((await session.ExecuteAsync("let kept = 1;")).Success);
        await session.ExecuteAsync("Log(blocker.Wait()); kept = 2; var leaked = 3;", Budget);

        var (next, nextGlobals) = engine.ReplaceAbandoned("c", session);
        Assert.NotSame(session, next);
        Assert.NotSame(globals, nextGlobals);
        Assert.Same(globals.ToolJobs, nextGlobals.ToolJobs);
        Assert.Equal("c", nextGlobals.ConversationId);
        Assert.Same(next, engine.ReplaceAbandoned("c", session).Session);
        var (kept, keptGlobals, reused) = engine.AcquireConversationSession("c", () => throw new InvalidOperationException("kept"), TimeSpan.FromMinutes(20));
        Assert.Same(next, kept);
        Assert.Same(nextGlobals, keptGlobals);
        Assert.False(reused);   // it holds no variables to tell the model about

        // The old script goes on while the new session is in use.
        blocker.Open.Set();
        Assert.True(SpinWait.SpinUntil(() => KliveAgentScriptEngine.AbandonedScriptsRunning == 0, Long));
        var after = await next.ExecuteAsync("Log(typeof kept, typeof leaked)");
        Assert.True(after.Success, after.ErrorMessage);
        Assert.Equal("undefined undefined", after.Output);
    }

    [Fact]
    public async Task AKeptSessionLeftBehind_IsReplacedWhenTheConversationGoesOn()
    {
        var engine = new KliveAgentJsEngine();
        var (session, _, _) = engine.AcquireConversationSession("c", () => new ScriptGlobals(null!), TimeSpan.FromMinutes(20));
        session.SetGlobal("blocker", blocker);
        await session.ExecuteAsync("blocker.Wait()", Budget);
        var (next, _, _) = engine.AcquireConversationSession("c", () => new ScriptGlobals(null!), TimeSpan.FromMinutes(20));
        Assert.False(next.Abandoned);
        Assert.Equal("1", (await next.ExecuteAsync("Log(1)")).Output);
    }

    [Fact]
    public async Task ASessionLeftBehind_RefusesAtOnce_InsteadOfWaiting()
    {
        var (session, _) = NewSession();
        await session.ExecuteAsync("blocker.Wait()", Budget);
        var r = await session.ExecuteAsync("Log('x')", Long).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(r.Success);
        Assert.StartsWith("Not run:", r.ErrorMessage);
        Assert.Equal("", r.Output);
    }

    [Fact]
    public async Task WhatItMayStillRead_CountsAsReadByTheRun()
    {
        var (session, globals) = NewSession();
        await session.ExecuteAsync("blocker.Wait()", Budget);
        Assert.True(globals.ReadOutside);
        Assert.True(session.UsedKeptOutsideText);
        Assert.True(session.Next.Globals.ReadOutside);
    }

    [Fact]
    public async Task Stop_DoesNotWaitForTheBlockedCall()
    {
        using var stop = new CancellationTokenSource();
        var (session, _) = NewSession(stop.Token);
        var running = Task.Run(() => session.ExecuteAsync("blocker.Wait()", Long));
        Assert.True(blocker.Entered.Wait(Long));
        stop.Cancel();
        var r = await running.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("stopped", r.FailureKind);
        Assert.Contains("may still be running", r.ErrorMessage);
        Assert.True(session.Abandoned);
    }

    [Fact]
    public async Task ACallThatEndsJustAfterTheBudget_IsAnOrdinaryTimeout()
    {
        var (session, _) = NewSession();
        _ = Task.Run(async () => { blocker.Entered.Wait(Long); await Task.Delay(700); blocker.Open.Set(); });
        var r = await session.ExecuteAsync("let kept = 5; blocker.Wait(); while (true) {}", Budget);
        Assert.Equal("timeout", r.FailureKind);
        if (session.Abandoned) return;   // a machine too busy to end it within the second of grace
        Assert.Contains("really was stopped", r.ErrorMessage);
        Assert.Equal("5", (await session.ExecuteAsync("Log(kept)")).Output);
    }

    [Fact]
    public async Task WithTooManyLeftBehind_NoMoreStart_UntilTheyEnd_AndTheLastPlaceIsForKlives()
    {
        for (int i = 0; i < KliveAgentScriptEngine.MaxAbandonedScripts - 1; i++) await NewSession().Session.ExecuteAsync("blocker.Wait()", Budget);
        Assert.Equal(KliveAgentScriptEngine.MaxAbandonedScripts - 1, KliveAgentScriptEngine.AbandonedScriptsRunning);

        var (session, _) = NewSession();
        var refused = await session.ExecuteAsync("Log('x')");
        Assert.False(refused.Success);
        Assert.Equal("runtime", refused.FailureKind);
        Assert.StartsWith("Not run: 3 earlier scripts", refused.ErrorMessage);
        Assert.False(session.Abandoned);
        // v2's C# scripts go by the same count.
        var cs = await new KliveAgentScriptEngine(null!).CreateSession(new ScriptGlobals(null!)).ExecuteAsync("Log(\"x\");");
        Assert.StartsWith("Not run: 3 earlier scripts", cs.ErrorMessage);

        var (his, _) = NewSession(klivesWaits: true);
        Assert.Equal("x", (await his.ExecuteAsync("Log('x')")).Output);
        await his.ExecuteAsync("blocker.Wait()", Budget);
        Assert.StartsWith("Not run: 4 earlier scripts", (await NewSession(klivesWaits: true).Session.ExecuteAsync("Log('x')")).ErrorMessage);

        blocker.Open.Set();
        Assert.True(SpinWait.SpinUntil(() => KliveAgentScriptEngine.AbandonedScriptsRunning == 0, Long));
        Assert.Equal("x", (await session.ExecuteAsync("Log('x')")).Output);
    }

    [Fact]
    public async Task OneConversation_LeavesTwoBehindAtMost_AndOthersGoOn()
    {
        var (session, _) = NewSession(klivesWaits: true);
        for (int i = 0; i < KliveAgentScriptEngine.MaxAbandonedPerConversation; i++)
        {
            await session.ExecuteAsync("blocker.Wait()", Budget);
            Assert.True(session.Abandoned);
            session = session.Next.Session;
            session.SetGlobal("blocker", blocker);
        }
        Assert.StartsWith("Not run: 2 earlier scripts of this conversation", (await session.ExecuteAsync("Log('x')")).ErrorMessage);
        Assert.Equal("x", (await NewSession().Session.ExecuteAsync("Log('x')")).Output);

        blocker.Open.Set();
        Assert.True(SpinWait.SpinUntil(() => KliveAgentScriptEngine.AbandonedScriptsRunning == 0, Long));
        Assert.Equal("x", (await session.ExecuteAsync("Log('x')")).Output);
    }

    // ── wait_for ──

    private static async Task<string> WaitForAsync(string check)
    {
        using var bench = await AgentBench.StartAsync("v1");
        bench.Model.Say("", ("wait_for", new { check, until = "change", intervalSeconds = 2, maxMinutes = 1 })).Say("Finished the rest.");
        await bench.Agent.RunDurableAsync("look at the launch", "blocked-" + Guid.NewGuid().ToString("N"), "KliveMail", background: true).WaitAsync(TimeSpan.FromSeconds(120));
        return Assert.Single(bench.Model.Results).Result;
    }

    [Fact]
    public async Task AWaitForCheckThatBlocks_EndsTheWait_AndIsNoChange()
    {
        string told = await WaitForAsync("importNamespace('System.Threading').Thread.Sleep(40000)");   // past the 25 s one look gets
        Assert.True(told.Contains("its check is blocked inside a .NET call"), told);
        Assert.DoesNotContain("Condition met", told);
        Assert.True(KliveAgentScriptEngine.AbandonedScriptsRunning <= 1);
    }

    [Fact]
    public async Task AWaitForCheckThatFailsInAnotherWay_IsNoChange()
    {
        string told = await WaitForAsync("globalThis.looks = (globalThis.looks || 0) + 1; if (globalThis.looks < 3) throw new Error('failed look ' + globalThis.looks); Log('it is ready')");
        Assert.True(told.Contains("Condition met") && told.Contains("it is ready"), told);
    }

    [Fact]
    public async Task AWaitForCheckThatIsRefused_EndsTheWait_InsteadOfTakingItsFirstLookForAChange()
    {
        for (int i = 0; i < KliveAgentScriptEngine.MaxAbandonedScripts - 1; i++) await NewSession().Session.ExecuteAsync("blocker.Wait()", Budget);
        string told = await WaitForAsync("Log('x')");
        Assert.True(told.Contains("wait_for could not look") && told.Contains("Not run: 3 earlier scripts"), told);
    }
}
