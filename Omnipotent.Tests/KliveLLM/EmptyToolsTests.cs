using System.Net;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>
    /// Demiurge's one-question calls and Stratum's summary offer no tools and pass an empty list. NVIDIA refuses an empty
    /// array: 58 of 58 utility calls and 3 of 3 council calls sent there in a week failed.
    /// </summary>
    public class EmptyToolsTests
    {
        private static FakeProvider RefusesAnEmptyArray() => new((body, _) => JObject.Parse(body)["tools"] is JArray { Count: 0 }
            ? LlmSendingKit.Json("{\"error\":{\"message\":\"tools array cannot be empty; omit the field entirely to disable tool use\",\"code\":400}}", HttpStatusCode.BadRequest)
            : LlmSendingKit.Ok());

        private static async Task<LlmService.KliveLLMResponse> Ask(LlmService service, LlmCaller caller, List<HFWrapper.HFTool> tools)
        {
            string session = "empty-tools-" + caller.Key;
            service.StartToolSession(session, "SYSTEM", caller);
            service.AppendCacheStableWakeSeedToToolSession(session, "Is this worth waking for?");
            return await service.QueryToolSessionAsync(session, tools, maxTokensOverride: 50);
        }

        public static IEnumerable<object[]> Lanes() => new[]
        {
            new object[] { "Demiurge", "utility" }, new object[] { "Demiurge", "council" }, new object[] { "Demiurge", "frontdesk" }, new object[] { "Stratum", "engineer" },
        };

        [Theory]
        [MemberData(nameof(Lanes))]
        public async Task OnAnAddedRouter_TheKeyIsLeftOut_AndNothingElseChanges(string service, string lane)
        {
            var caller = new LlmCaller(service, lane);
            var before = RefusesAnEmptyArray();
            var refused = await Assert.ThrowsAsync<RemoteLLMException>(() =>
                Ask(LlmSendingKit.Service(before, LlmSendingKit.OnAddedRouter(), _ => false), caller, new List<HFWrapper.HFTool>()));
            Assert.Equal(RemoteLLMFailureKind.InvalidRequest, refused.Kind);

            var after = RefusesAnEmptyArray();
            Assert.True((await Ask(LlmSendingKit.Service(after, LlmSendingKit.OnAddedRouter()), caller, new List<HFWrapper.HFTool>())).Success);

            var old = JObject.Parse(Assert.Single(before.Bodies));
            old.Remove("tools");
            Assert.Equal(old.ToString(), JObject.Parse(Assert.Single(after.Bodies)).ToString());
        }

        [Fact]
        public async Task OnOpenAI_TheKeyIsLeftOut_AndOnAIRouterItStays()
        {
            var openAI = RefusesAnEmptyArray();
            var doc = new LlmRoutingDocument { Default = new LlmRoutePolicy { Router = LlmRouterIds.OpenAI } };
            Assert.True((await Ask(LlmSendingKit.Service(openAI, doc), LlmConsumerCatalog.Callers.DemiurgeCommander, new List<HFWrapper.HFTool>())).Success);
            Assert.Null(JObject.Parse(Assert.Single(openAI.Bodies))["tools"]);

            var aiRouter = new FakeProvider((_, _) => LlmSendingKit.Ok());
            await Ask(LlmSendingKit.Service(aiRouter), LlmConsumerCatalog.Callers.DemiurgeCommander, new List<HFWrapper.HFTool>());
            Assert.IsType<JArray>(JObject.Parse(Assert.Single(aiRouter.Bodies))["tools"]);
        }

        [Fact]
        public async Task ACallWithTools_SendsTheSameBytes()
        {
            async Task<string> Body(bool on)
            {
                var provider = RefusesAnEmptyArray();
                var tools = new List<HFWrapper.HFTool>
                {
                    new() { function = new HFWrapper.HFFunctionDefinition { name = "look", description = "Looks.", parameters = JObject.Parse("{\"type\":\"object\",\"properties\":{}}") } },
                };
                await Ask(LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter(), _ => on), LlmConsumerCatalog.Callers.DemiurgeCommander, tools);
                return Assert.Single(provider.Bodies);
            }
            Assert.Equal(await Body(false), await Body(true));
        }
    }
}
