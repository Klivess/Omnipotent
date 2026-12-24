using System.Net;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>A prompt refused as too long tells KliveLLM the router's limit, and its caller how many tokens were counted.</summary>
    public class SizeRefusalTests
    {
        private static ModelContextRegistry Registry() => new(
            _ => Task.FromResult<IReadOnlyList<ModelContextRegistry.CatalogEntry>?>(null),
            (_, _) => Task.FromResult<IReadOnlyList<ModelContextRegistry.CatalogEntry>?>(null), (_, _) => null, _ => null);

        private static FakeProvider Refusing(string message) => new((_, _) =>
            LlmSendingKit.Json(new JObject { ["error"] = new JObject { ["message"] = message, ["code"] = "400" } }.ToString(), HttpStatusCode.BadRequest));

        [Theory]
        [InlineData(ModelContextRegistryTests.RequestedTooMuch, 248_179, 50)]
        [InlineData(ModelContextRegistryTests.InputTooLong, 617_033, 50)]
        [InlineData(ModelContextRegistryTests.RequestedTooMuch, 248_179, 72_000)] // asked for as a stream
        public async Task TheLimitIsKeptForThatRouter_AndTheCountGoesToTheCaller(string message, int counted, int maxOutput)
        {
            var provider = Refusing(message);
            var service = LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter());
            var registry = service.ContextRegistry = Registry();

            var refused = await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-long", maxOutput: maxOutput));

            Assert.Equal((LlmErrorKind.ContextOverflow, (int?)counted, 0), (refused.ErrorKind, refused.StatedPromptTokens, refused.PromptTokens));
            Assert.Equal(1, provider.Count);
            const string model = LlmSendingKit.AddedRouter + "-model";
            Assert.Equal(262_144, (await registry.ResolveAsync("CustomOpenAI", model, limitsKey: LlmSendingKit.AddedRouter)).ContextWindowTokens);
            Assert.Equal("default", (await registry.ResolveAsync("CustomOpenAI", model)).Source);
            Assert.Equal("default", (await registry.ResolveAsync("CustomOpenAI", model, limitsKey: "another")).Source);
        }

        [Fact]
        public async Task SwitchedOff_NothingIsLearned()
        {
            var service = LlmSendingKit.Service(Refusing(ModelContextRegistryTests.RequestedTooMuch), LlmSendingKit.OnAddedRouter(),
                switches: name => name != LlmService.LearnFromRefusalsSwitch);
            var registry = service.ContextRegistry = Registry();

            var refused = await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-long"));

            Assert.Equal((LlmErrorKind.ContextOverflow, (int?)null), (refused.ErrorKind, refused.StatedPromptTokens));
            Assert.Equal("default", (await registry.ResolveAsync("CustomOpenAI", LlmSendingKit.AddedRouter + "-model", limitsKey: LlmSendingKit.AddedRouter)).Source);
        }

        [Theory]
        [InlineData("airouter", "airouter")]
        [InlineData("openrouter-free", "OpenRouter")]
        [InlineData("nvidia", "nvidia")]
        [InlineData("custom", "custom")]
        public void BuiltInRoutersKeepTheNameTheirLimitsWereWrittenUnder(string router, string key) => Assert.Equal(key, LlmService.LimitsKey(router));
    }
}
