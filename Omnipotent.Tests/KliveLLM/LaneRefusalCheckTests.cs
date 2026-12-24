using System.Net;
using System.Reflection;
using System.Text;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniBlox.Agents;
using Omnipotent.Services.OmniTumblr.Engine;
using Xunit;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>
    /// What services ask before preparing a call (captions before cutting frames, the labeller before reading pictures)
    /// against what the call itself does: the check never stops a call that would have been answered.
    /// </summary>
    public class LaneRefusalCheckTests
    {
        private int requests;

        private sealed class Handler(Action asked) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                asked();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"id\":\"gen-1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}],"
                        + "\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"total_tokens\":15}}", Encoding.UTF8, "application/json"),
                });
            }
        }

        private LlmService Service(LlmRoutingDocument doc, params string[] withoutKey)
        {
            foreach (string id in new[] { "alpha", "beta" })
                doc.Routers.Add(new LlmRouterDefinition { Id = id, Name = id, BaseUrl = $"https://{id}.test/v1", DefaultModel = id + "-model", Billing = LlmBilling.Flat });
            var service = new LlmService(new HttpClient(new Handler(() => Interlocked.Increment(ref requests))))
            {
                Routing = LlmRoutingStore.InMemory(doc),
                ActiveProviderOverride = LlmService.LLMProvider.OpenRouter,
                RouterConfigurationOverride = router => router.IsLocal || withoutKey.Contains(router.Id) ? null : new LlmService.RemoteLLMProviderConfiguration(
                    LlmService.LLMProvider.CustomOpenAI, router.Name, $"https://{router.Id}.test/v1/chat/completions", "key", router.DefaultModel ?? "m"),
            };
            typeof(OmniService).GetField("ServiceActive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, true);
            return service;
        }

        private static Task<CaptionModelReply> Ask(KliveLlmCaptionModel model) =>
            model.CompleteAsync("SYSTEM", "Write the JSON now.", Array.Empty<byte[]>(), null, ReplyBudget.Caption, CancellationToken.None);

        [Fact]
        public async Task APausedCaptionLane_IsRefusedBeforehand_InTheWordsTheCallWouldFailWith()
        {
            var doc = new LlmRoutingDocument();
            doc.Services["OmniTumblr"] = new LlmRoutePolicy { Router = "alpha" };
            doc.Lanes["OmniTumblr/captions"] = new LlmRoutePolicy { Paused = true, PausedReason = "maintenance" };
            var service = Service(doc);
            var model = new KliveLlmCaptionModel(() => service);

            string? reason = await model.RefusalAsync(CancellationToken.None);
            var error = await Assert.ThrowsAsync<RemoteLLMException>(() => Ask(model));

            Assert.Contains("maintenance", reason);
            Assert.Equal(error.Message, reason);
            Assert.True(RemoteLLMException.IsRefusal(error));
            Assert.Equal(0, requests);
        }

        [Fact]
        public async Task ALaneWhoseFirstRouterHasNoKey_IsNotRefused_WhileItsFallbackAnswers()
        {
            var doc = new LlmRoutingDocument();
            doc.Lanes["OmniTumblr/captions"] = new LlmRoutePolicy { Router = "alpha", Fallbacks = new() { new() { Router = "beta" } } };
            var service = Service(doc, "alpha");
            var model = new KliveLlmCaptionModel(() => service);

            Assert.Null(await model.RefusalAsync(CancellationToken.None));
            Assert.Equal("ok", (await Ask(model)).Text);

            // Without a fallback every call fails, so it is.
            doc = new LlmRoutingDocument();
            doc.Lanes["OmniTumblr/captions"] = new LlmRoutePolicy { Router = "alpha" };
            var alone = Service(doc, "alpha");
            Assert.NotNull(await new KliveLlmCaptionModel(() => alone).RefusalAsync(CancellationToken.None));

            // What others ask is answered as before.
            Assert.False((await service.CheckRouteAsync(LlmConsumerCatalog.Callers.OmniTumblrCaptions)).Ok);
        }

        [Fact]
        public async Task AnOpenRoute_ACheckThatFails_AndAServiceThatIsNotThere_AreNoRefusal()
        {
            var doc = new LlmRoutingDocument();
            doc.Lanes["OmniTumblr/captions"] = new LlmRoutePolicy { Router = "alpha" };
            var service = Service(doc);
            var model = new KliveLlmCaptionModel(() => service);
            Assert.Null(await model.RefusalAsync(CancellationToken.None));

            service.RouterConfigurationOverride = _ => throw new IOException("settings unreadable");
            Assert.Null(await model.RefusalAsync(CancellationToken.None));

            Assert.Null(await new KliveLlmCaptionModel(() => null).RefusalAsync(CancellationToken.None));
        }

        [Theory]
        [InlineData("OmniBlox/labeller", true, false)]
        [InlineData("OmniBlox/agents", false, true)]
        public async Task OmniBlox_AsksAboutTheLaneItIsGiven_AndTheAgentsOtherwise(string paused, bool agentsOk, bool labellerOk)
        {
            var doc = new LlmRoutingDocument();
            doc.Services["OmniBlox"] = new LlmRoutePolicy { Router = "alpha" };
            doc.Lanes[paused] = new LlmRoutePolicy { Paused = true, PausedReason = "maintenance" };
            var service = Service(doc);
            var bridge = new KliveLlmBridge(() => service);

            Assert.Equal(agentsOk, (await bridge.CheckAvailableAsync(CancellationToken.None)).Ok);
            var (ok, reason) = await bridge.CheckAvailableAsync(CancellationToken.None, LlmConsumerCatalog.Callers.OmniBloxLabeller);
            Assert.Equal(labellerOk, ok);
            if (!ok) Assert.Contains("maintenance", reason);
        }
    }
}
