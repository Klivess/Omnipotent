using System.Text;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.Models;

namespace Omnipotent.Benchmarks;

/// <summary>Ordinary short scripts in one kept session: what guarding against a blocked one costs them.</summary>
public sealed class KliveAgentScriptBenchmark : IBenchmark
{
    private readonly StringBuilder texts = new();
    private KliveAgentJsSession session = null!;

    public string Name => "agents/kliveagent/short-scripts";
    public string DataSize => "200 scripts of three lines, one session";
    public int WarmIterations => 30;

    public Task SetupAsync(string workDirectory)
    {
        session = new KliveAgentJsSession(new ScriptGlobals(null!));
        return Task.CompletedTask;
    }

    public async Task RunAsync(int iteration)
    {
        texts.Clear();
        for (int i = 0; i < 200; i++)
            texts.Append((await session.ExecuteAsync($"const rows = [1, 2, {i}];\nconst sum = rows.reduce((a, b) => a + b, 0);\nLog(sum)")).Output).Append('\n');
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(texts.ToString())));
    public Task CleanupAsync() => Task.CompletedTask;
}

/// <summary>What a script blocked in a .NET call for five seconds costs the run, with a budget of one second.</summary>
public sealed class KliveAgentBlockedScriptBenchmark : IBenchmark
{
    public sealed class Sleeper { public void Sleep() => Thread.Sleep(5_000); }

    private AgentScriptResult result = null!;

    public string Name => "agents/kliveagent/blocked-script";
    public string DataSize => "one script inside an 5 s blocking call, 1 s budget";
    public int WarmIterations => 3;

    public Task SetupAsync(string workDirectory) => Task.CompletedTask;

    public async Task RunAsync(int iteration)
    {
        var session = new KliveAgentJsSession(new ScriptGlobals(null!));
        session.SetGlobal("sleeper", new Sleeper());
        result = await session.ExecuteAsync("Log('before'); sleeper.Sleep(); Log('after')", TimeSpan.FromSeconds(1));
    }

    /// <summary>How it ended, not the wording, which says something else now.</summary>
    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes($"{result.Success} {result.FailureKind}")));

    public Task CleanupAsync() => Task.Delay(6_000);   // the calls left behind end before the next benchmark
}
