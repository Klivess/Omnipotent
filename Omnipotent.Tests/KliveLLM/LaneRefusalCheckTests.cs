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
        private string answer = "ok";

        private sealed class Handler(Func<string> asked) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                string text = Newtonsoft.Json.JsonConvert.ToString(asked());
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"id\":\"gen-1\",\"model\":\"m\",\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":" + text + "}}],"
                        + "\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3,\"total_tokens\":15}}", Encoding.UTF8, "application/json"),
                });
            }
        }

        private LlmService Service(LlmRoutingDocument doc, params string[] withoutKey)
        {
            foreach (string id in new[] { "alpha", "beta" })
                doc.Routers.Add(new LlmRouterDefinition { Id = id, Name = id, BaseUrl = $"https://{id}.test/v1", DefaultModel = id + "-model", Billing = LlmBilling.Flat });
            var service = new LlmService(new HttpClient(new Handler(() => { Interlocked.Increment(ref requests); return answer; })))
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
        public async Task ALaneWhoseFirstRouterHasNoKey_IsNotRefused()
        {
            var doc = new LlmRoutingDocument();
            doc.Lanes["OmniTumblr/captions"] = new LlmRoutePolicy { Router = "alpha", Fallbacks = new() { new() { Router = "beta" } } };
            var service = Service(doc, "alpha");
            var model = new KliveLlmCaptionModel(() => service);

            Assert.Null(await model.RefusalAsync(CancellationToken.None));
            Assert.Equal("ok", (await Ask(model)).Text);

            // What others ask is answered as before.
            Assert.False((await service.CheckRouteAsync(LlmConsumerCatalog.Callers.OmniTumblrCaptions)).Ok);
        }

        /// <summary>A post inside its last 20 minutes takes its fallback for good after one failure, so a key that cannot be read for a moment must not be one.</summary>
        [Fact]
        public async Task AKeyThatReadsAsEmptyForAMoment_IsTriedAgain_AndTheCaptionIsWritten()
        {
            var doc = new LlmRoutingDocument();
            doc.Lanes["OmniTumblr/captions"] = new LlmRoutePolicy { Router = "alpha" };
            var service = Service(doc);
            var configured = service.RouterConfigurationOverride!;
            bool readable = false;
            service.RouterConfigurationOverride = router => readable ? configured(router) : null;
            answer = "{\"caption\": \"he really said no\", \"tags\": [\"memes\"]}";
            var captioner = new OmniTumblrCaptioner(new KliveLlmCaptionModel(() => service)) { Wait = (_, _) => { readable = true; return Task.CompletedTask; } };

            Assert.Null(await captioner.RefusalAsync(CancellationToken.None));
            var result = await captioner.GenerateAiAsync(new CaptionRequest { BlogName = "memeblog" }, CancellationToken.None);

            Assert.Equal("he really said no", result.Caption);
            Assert.Equal(1, requests);
        }

        /// <summary>Lists are comma-separated ids. A router in unconfigured has no key; for openrouter-free it means the free model is switched off.</summary>
        [Theory]
        [InlineData("openrouter-free", "", "openrouter", LlmSpending.PrimaryOnly, "openrouter-free", false)] // the default bills: no stand-in
        [InlineData("openrouter-free", "", "alpha", LlmSpending.PrimaryOnly, "openrouter-free", true)]
        [InlineData("openrouter-free", "", "alpha", LlmSpending.PrimaryOnly, "openrouter-free,alpha", false)]
        [InlineData("openrouter-free", "", "openrouter-free", LlmSpending.PrimaryOnly, "openrouter-free", false)]
        [InlineData("openrouter-free", "beta", "openrouter", LlmSpending.PrimaryOnly, "openrouter-free", true)]
        [InlineData("alpha", "openrouter-free", "openrouter", LlmSpending.PrimaryOnly, "alpha,openrouter-free", false)]
        [InlineData("alpha", "openrouter-free", "beta", LlmSpending.PrimaryOnly, "alpha,openrouter-free", true)]
        [InlineData("alpha", "beta", "openrouter", LlmSpending.PrimaryOnly, "alpha,beta", false)]
        [InlineData("alpha", "openrouter", "openrouter", LlmSpending.PrimaryOnly, "alpha", false)]
        [InlineData("alpha", "openrouter", "openrouter", LlmSpending.Anywhere, "alpha", true)]
        [InlineData("local", "", "openrouter", LlmSpending.PrimaryOnly, "", false)]
        [InlineData("local", "beta", "openrouter", LlmSpending.PrimaryOnly, "", true)]
        public async Task TheToolSessionCheck_AgreesWithTheCall(string router, string fallbacks, string byDefault, LlmSpending spending, string unconfigured, bool answered)
        {
            string dir = Path.Combine(Path.GetTempPath(), "klivellm-lane-check-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var protector = new OmniSettingsProtector(Path.Combine(dir, "keys"));
                var settings = new OmniGlobalSettingsManager(Path.Combine(dir, "settings"), protector);
                await settings.InitializeAsync();
                typeof(OmniService).GetField("ServiceActive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(settings, true);
                var manager = (OmniServiceManager)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
                manager.activeServices = new List<OmniService> { settings };

                static string[] Split(string ids) => ids.Split(',', StringSplitOptions.RemoveEmptyEntries);
                var doc = new LlmRoutingDocument();
                doc.Default.Router = byDefault;
                doc.Lanes["OmniTumblr/captions"] = new LlmRoutePolicy
                {
                    Router = router, Spending = spending, Fallbacks = Split(fallbacks).Select(id => new LlmFallbackTarget { Router = id }).ToList(),
                };
                var service = Service(doc, Split(unconfigured));
                service.ReplaceDataManager(manager); // the free model's name is read from the settings

                var (ok, reason) = await service.CheckRouteAsync(LlmConsumerCatalog.Callers.OmniTumblrCaptions, toolSession: true);
                var error = await Record.ExceptionAsync(() => Ask(new KliveLlmCaptionModel(() => service)));

                Assert.Equal(answered, ok);
                Assert.Equal(answered ? null : reason, error?.Message);
                Assert.Equal(answered ? 1 : 0, requests);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public async Task TheToolSessionCheck_LeavesAnOpenCircuitsOneTestCallToTheCall()
        {
            var doc = new LlmRoutingDocument();
            doc.Lanes["OmniTumblr/captions"] = new LlmRoutePolicy { Router = "alpha", Fallbacks = new() { new() { Router = "beta" } } };
            var service = Service(doc);
            var caller = LlmConsumerCatalog.Callers.OmniTumblrCaptions;
            var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            typeof(LlmService).GetField("<Circuits>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, new LlmCircuitBreaker(() => now));
            service.Circuits.RecordFailure(caller.Key, "alpha", "down");
            now += LlmCircuitBreaker.FirstOpen + TimeSpan.FromSeconds(1); // the next call may test it

            Assert.True((await service.CheckRouteAsync(caller, toolSession: true)).Ok);

            Assert.Null(Assert.Single(service.Circuits.Describe()).ProbeStartedUtc);
            Assert.False(service.Circuits.IsOpen(caller.Key, "alpha"));
        }

        [Fact]
        public async Task AnOpenRoute_ACheckThatFails_AndAServiceThatIsNotThere_AreNoRefusal()
        {
            var doc = new LlmRoutingDocument();
            doc.Lanes["OmniTumblr/captions"] = new LlmRoutePolicy { Router = "alpha" };
            var service = Service(doc);
            var model = new KliveLlmCaptionModel(() => service);
            Assert.Null(await model.RefusalAsync(CancellationToken.None));

            service.ActiveProviderOverride = null; // read from the settings, which this service does not have
            await Assert.ThrowsAnyAsync<Exception>(() => service.RouteRefusalAsync(LlmConsumerCatalog.Callers.OmniTumblrCaptions));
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
