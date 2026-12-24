using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>A provider that answers from a script and keeps what it was sent. Nothing reaches the network.</summary>
    internal sealed class FakeProvider : HttpMessageHandler
    {
        private readonly Func<string, int, CancellationToken, Task<HttpResponseMessage>> answer;
        private readonly List<(string Host, string Body)> requests = new();

        /// <param name="answer">Given the request's body and its number, counted from 1.</param>
        public FakeProvider(Func<string, int, HttpResponseMessage> answer) : this((body, n, _) => Task.FromResult(answer(body, n))) { }
        public FakeProvider(Func<string, int, CancellationToken, Task<HttpResponseMessage>> answer) => this.answer = answer;

        public List<string> Bodies { get { lock (requests) return requests.Select(r => r.Body).ToList(); } }
        public int Count { get { lock (requests) return requests.Count; } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            int number;
            lock (requests) { requests.Add((request.RequestUri!.Host, body)); number = requests.Count; }
            return await answer(body, number, cancellationToken);
        }
    }

    /// <summary>KliveLLM on the test seam with a <see cref="FakeProvider"/> behind it, and the answers providers give.</summary>
    internal static class LlmSendingKit
    {
        public const string AddedRouter = "nvidia";

        public static LlmService Service(HttpMessageHandler provider, LlmRoutingDocument? doc = null, Func<string, bool>? switches = null,
            LlmService.LLMProvider byDefault = LlmService.LLMProvider.AIRouter, TimeSpan? timeout = null)
        {
            var http = new HttpClient(provider);
            if (timeout is { } limit) http.Timeout = limit;
            return new LlmService(http)
            {
                Routing = LlmRoutingStore.InMemory(doc ?? new LlmRoutingDocument()),
                ActiveProviderOverride = byDefault,
                SwitchOverride = switches ?? (_ => true),
                RouterConfigurationOverride = router => router.IsLocal ? null : new LlmService.RemoteLLMProviderConfiguration(
                    router.Id switch
                    {
                        LlmRouterIds.AIRouter => LlmService.LLMProvider.AIRouter,
                        LlmRouterIds.OpenAI => LlmService.LLMProvider.OpenAI,
                        LlmRouterIds.OpenRouter => LlmService.LLMProvider.OpenRouter,
                        _ => LlmService.LLMProvider.CustomOpenAI,
                    },
                    router.Name, $"https://{router.Id}.test/v1/chat/completions", "key-" + router.Id, router.DefaultModel ?? router.Id + "-default"),
            };
        }

        /// <summary>Everything goes to one added, flat-fee router.</summary>
        public static LlmRoutingDocument OnAddedRouter(string id = AddedRouter)
        {
            var doc = new LlmRoutingDocument { Default = new LlmRoutePolicy { Router = id } };
            doc.Routers.Add(Router(id));
            return doc;
        }

        /// <summary>Everything goes to OpenRouter, which charges by the token.</summary>
        public static LlmRoutingDocument OnOpenRouter() => new() { Default = new LlmRoutePolicy { Router = LlmRouterIds.OpenRouter, Spending = LlmSpending.PrimaryOnly } };

        public static LlmRouterDefinition Router(string id) => new()
        {
            Id = id, Name = id, BaseUrl = $"https://{id}.test/v1", DefaultModel = id + "-model", Billing = LlmBilling.Flat,
        };

        public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK, int? retryAfterSeconds = null)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (retryAfterSeconds is { } seconds) response.Headers.TryAddWithoutValidation("Retry-After", seconds.ToString());
            return response;
        }

        public static HttpResponseMessage RateLimited(int retryAfterSeconds) =>
            Json("{\"error\":{\"code\":429,\"message\":\"too many requests\"}}", HttpStatusCode.TooManyRequests, retryAfterSeconds);

        public const string Usage = "{\"prompt_tokens\":1200,\"completion_tokens\":30,\"total_tokens\":1230,\"prompt_tokens_details\":{\"cached_tokens\":1000}}";

        public static HttpResponseMessage Ok(string text = "ok") => Json(new JObject
        {
            ["id"] = "gen-1", ["model"] = "served",
            ["choices"] = new JArray(new JObject { ["index"] = 0, ["finish_reason"] = "stop", ["message"] = new JObject { ["role"] = "assistant", ["content"] = text } }),
            ["usage"] = JObject.Parse(Usage),
        }.ToString(Newtonsoft.Json.Formatting.None));

        /// <summary>A request of Omniscience v3's own two lanes.</summary>
        public static LlmRequest Request(string session, AIRouterWorkClass workClass = AIRouterWorkClass.Background, int? maxOutput = 50) =>
            Omnipotent.Services.OmniscienceV3.Llm.KliveLlmClient.Named(new LlmRequest
            {
                Purpose = "extract.slice", SessionKey = session, SystemPrompt = "SYSTEM", Turns = new[] { new LlmTurn("user", "Read this.") },
                WorkClass = workClass, MaxOutputTokens = maxOutput,
            });
    }
}
