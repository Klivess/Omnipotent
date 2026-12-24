using System.Security.Cryptography;
using System.Text;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3.Knowledge.Deduction;
using Omnipotent.Services.OmniscienceV3.Knowledge.Prompting;
using Omnipotent.Services.OmniscienceV3.Llm;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Benchmarks;

/// <summary>What Omniscience itself adds to one question over a reading's context when all goes well: limits looked up, the
/// question sent to a provider that answers at once, logged, calibrated from and read.</summary>
public sealed class OmniLlmQuestionBenchmark : IBenchmark
{
    private const int PromptChars = 400_000;
    private OmniscienceStores stores = null!;
    private CacheShapedSession session = null!;
    private ValueGroupsAnswer last = null!;

    public string Name => "omniscience-v3/llm/session-question";
    public string DataSize => $"a {PromptChars:N0}-character opening";
    public int WarmIterations => 40;

    private sealed class Provider : ILlmClient
    {
        private readonly ModelContextRegistry registry = new(_ => Task.FromResult<IReadOnlyList<ModelContextRegistry.CatalogEntry>?>(null),
            (_, _) => Task.FromResult<IReadOnlyList<ModelContextRegistry.CatalogEntry>?>(null), (_, _) => null, _ => 260_000);
        private const string Answer = "{\"groups\":[{\"canonical\":\"London\",\"members\":[\"london\",\"London, UK\"]}]}";

        public Task<LlmResult> QueryAsync(LlmRequest request, CancellationToken ct) =>
            Task.FromResult(new LlmResult(true, Answer, Answer, LlmErrorKind.None, null, "stop", "bench", "bench", 100_000, 90_000, 40, PromptChars, 1));
        public Task<ModelContextInfo> GetContextAsync(string? model, CancellationToken ct) => registry.ResolveAsync("bench", "bench", ct);
        public void EndSession(string sessionKey) { }
    }

    public async Task SetupAsync(string workDirectory)
    {
        var clock = new FixedClock(1_760_000_000_000);
        stores = await OmniscienceStores.OpenAsync(new StorePaths(Path.Combine(workDirectory, "v3")), clock);
        var llm = new OmniLlm(new Provider(), stores.Intel, clock, new TokenEstimator());
        string opening = string.Concat(Enumerable.Range(0, PromptChars / 50).Select(i => $"[m:{i:D6}] a line of a chat about nothing in all.\n"));
        session = llm.OpenSession("bench", "deduction.values", "omniscience-bg-bench", "Read the messages.", opening, AIRouterWorkClass.Background);
        await llm.ContextAsync(null, CancellationToken.None);
    }

    public async Task RunAsync(int iteration)
    {
        var answer = await StructuredLlm.AskAsync<ValueGroupsAnswer>(session, "Group the values.", ValueResolver.Schema, 2_000, null, _ => null, CancellationToken.None);
        last = answer.Value ?? throw new InvalidOperationException(answer.Problem);
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(StructuredLlm.Serialize(last)))));

    public async Task CleanupAsync()
    {
        session.Dispose();
        await stores.DisposeAsync();
    }
}
