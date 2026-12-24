using System.Reflection;
using System.Text;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.V2;
using AgentService = Omnipotent.Services.KliveAgent.KliveAgent;

namespace Omnipotent.Benchmarks;

/// <summary>What the runner itself adds to a v2 tool call: the tool only reads a short stored result.</summary>
public sealed class V2ToolCallBenchmark : IBenchmark
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly StringBuilder texts = new();
    private V2ToolRunner runner = null!;
    private string args = "";

    public string Name => "agents/kliveagent/v2-tool-call";
    public string DataSize => "1,000 read_result calls of one short stored result";
    public int WarmIterations => 50;

    public Task SetupAsync(string workDirectory)
    {
        var agent = new AgentService();
        typeof(AgentService).GetField("secretGuard", Any)?.SetValue(agent, KliveAgentSecretGuard.WithKnown());
        // Only the newer code has a record to write to; the older one is measured without.
        typeof(AgentService).GetProperty("V2ToolSpeed", Any)?.SetValue(agent, new KliveAgentToolSpeed(Path.Combine(workDirectory, "ToolSpeedV2.json")));
        var results = new AgentResultStore();
        args = $$"""{"id":"{{results.Add("find", true, "one short line").Id}}"}""";
        runner = new V2ToolRunner(agent, null!, null!, null, results, () => ActionKinds.None, "c", CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task RunAsync(int iteration)
    {
        texts.Clear();
        for (int i = 0; i < 1_000; i++) texts.Append((await runner.RunAsync(V2Tools.ReadResult, args)).Text);
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(texts.ToString())));
    public Task CleanupAsync() => Task.CompletedTask;
}
