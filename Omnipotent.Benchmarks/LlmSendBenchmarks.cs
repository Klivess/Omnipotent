using System.Net;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Benchmarks;

/// <summary>What KliveLLM itself costs on one long background answer: the request built, sent to a provider in this process
/// that answers at once (as a stream when it is asked for one), and the answer put together.</summary>
public sealed class LlmGatewaySendBenchmark : IBenchmark
{
    private const int Facts = 400, PromptChars = 200_000;
    private LlmService llm = null!;
    private LlmRequest request = null!;
    private LlmResult last = null!;

    public string Name => "klivellm/gateway/long-answer";
    public string DataSize => $"a {PromptChars:N0}-character prompt, {Facts} facts in the answer";
    public int WarmIterations => 60;

    private sealed class Provider(byte[] whole, byte[] streamed) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
        {
            string body = await message.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body.Contains("\"stream\":true") ? streamed : whole) };
        }
    }

    public Task SetupAsync(string workDirectory)
    {
        string answer = new JObject { ["facts"] = new JArray(Enumerable.Range(0, Facts).Select(i => $"Fact number {i}: she said \"yes\" on day {i % 31}.")) }.ToString(Formatting.None);
        var usage = new JObject { ["prompt_tokens"] = 50_000, ["completion_tokens"] = 9_000, ["total_tokens"] = 59_000 };
        JObject Part(string key, JObject value, string? finish) => new()
        {
            ["id"] = "gen-1", ["model"] = "served", ["choices"] = new JArray(new JObject { ["index"] = 0, [key] = value, ["finish_reason"] = finish }),
        };
        JObject Tool(string? name, string arguments)
        {
            var function = new JObject { ["arguments"] = arguments };
            var call = new JObject { ["index"] = 0, ["function"] = function };
            if (name != null) { call["id"] = "call-1"; call["type"] = "function"; function["name"] = name; }
            return new JObject { ["role"] = "assistant", ["content"] = "", ["tool_calls"] = new JArray(call) };
        }

        var whole = Part("message", Tool("emit_facts", answer), "tool_calls");
        whole["usage"] = usage;
        var lines = new StringBuilder();
        void Line(JObject part) => lines.Append("data: ").Append(part.ToString(Formatting.None)).Append("\n\n");
        Line(Part("delta", Tool("emit_facts", ""), null));
        // A token or so to a line, as routers send them.
        foreach (var piece in answer.Chunk(4)) Line(Part("delta", Tool(null, new string(piece)), null));
        Line(Part("delta", new JObject(), "tool_calls"));
        Line(new JObject { ["id"] = "gen-1", ["model"] = "served", ["choices"] = new JArray(), ["usage"] = usage.DeepClone() });
        lines.Append("data: [DONE]\n\n");

        var doc = new LlmRoutingDocument { Default = new LlmRoutePolicy { Router = "added" } };
        doc.Routers.Add(new LlmRouterDefinition { Id = "added", Name = "added", BaseUrl = "https://added.test/v1", DefaultModel = "m", Billing = LlmBilling.Flat });
        llm = new LlmService(new HttpClient(new Provider(Encoding.UTF8.GetBytes(whole.ToString(Formatting.None)), Encoding.UTF8.GetBytes(lines.ToString()))))
        {
            Routing = LlmRoutingStore.InMemory(doc),
            ActiveProviderOverride = LlmService.LLMProvider.CustomOpenAI,
            RouterConfigurationOverride = router => router.IsLocal ? null
                : new LlmService.RemoteLLMProviderConfiguration(LlmService.LLMProvider.CustomOpenAI, router.Name, $"https://{router.Id}.test/v1/chat/completions", "key", "m"),
        };
        request = new LlmRequest
        {
            Purpose = "extract.slice", SessionKey = "omniscience-bg-bench", SystemPrompt = "Read the messages.",
            Turns = new[] { new LlmTurn("user", new string('a', PromptChars)) }, WorkClass = AIRouterWorkClass.Background, MaxOutputTokens = 12_000,
            Caller = LlmConsumerCatalog.Callers.OmniscienceV3Background,
            OutputSchema = new LlmOutputSchema("emit_facts", "Facts.", JObject.Parse("{\"type\":\"object\",\"properties\":{\"facts\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}}}")),
        };
        return Task.CompletedTask;
    }

    public async Task RunAsync(int iteration)
    {
        last = await llm.QueryAsync(request);
        if (!last.Success) throw new InvalidOperationException(last.ErrorMessage);
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        Encoding.UTF8.GetBytes($"{last.StructuredJson}|{last.FinishReason}|{last.PromptTokens}|{last.CompletionTokens}|{last.Model}"))));

    public Task CleanupAsync() => Task.CompletedTask;
}
