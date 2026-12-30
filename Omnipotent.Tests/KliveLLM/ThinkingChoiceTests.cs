using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Tests.AuditFixes.R02KliveAgent;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>
    /// The thinking level picked for a service on the OmniSettings page is the level the router is asked for. ThinkingType
    /// is Medium unless changed and holds every other caller down to it, so "High" must not go through it.
    /// </summary>
    public class ThinkingChoiceTests
    {
        private static readonly LlmCaller Lane = LlmConsumerCatalog.Callers.DemiurgeCommander;

        private sealed class Handler(List<JObject> sent) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                sent.Add(JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)));
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                    "{\"id\":\"g\",\"model\":\"Qwen3.8\",\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}],"
                    + "\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"total_tokens\":15}}", Encoding.UTF8, "application/json") };
            }
        }

        private static (LlmService Llm, List<JObject> Sent) Service(string thinkingType = "Medium", string? laneLevel = null)
        {
            var doc = new LlmRoutingDocument();
            if (laneLevel != null) doc.Services["Demiurge"] = new LlmRoutePolicy { Thinking = laneLevel };
            var sent = new List<JObject>();
            return (new LlmService(new HttpClient(new Handler(sent)))
            {
                thinkingType = thinkingType,
                Routing = LlmRoutingStore.InMemory(doc),
                ActiveProviderOverride = LlmService.LLMProvider.AIRouter,
                RouterConfigurationOverride = router => router.IsLocal ? null : new LlmService.RemoteLLMProviderConfiguration(
                    LlmService.LLMProvider.AIRouter, router.Name, "https://airouter.test/v1/chat/completions", "key", "Qwen3.8"),
            }, sent);
        }

        private static async Task<JObject> AskAsync(LlmService llm, List<JObject> sent, string? level)
        {
            llm.StartToolSession("s", "You are a test.", Lane);
            llm.AppendUserMessageToToolSession("s", "hello");
            await llm.QueryToolSessionAsync("s", new List<HFWrapper.HFTool>(), fixedThinking: level);
            return Assert.Single(sent);
        }

        [Theory]
        [InlineData("High", null, "high", "xhigh")]   // above ThinkingType's own level only because it takes its place
        [InlineData("Low", null, "high", "xhigh")]
        [InlineData("Medium", null, "low", "low")]
        [InlineData("Medium", null, "off", "none")]
        [InlineData("Medium", "low", "high", "low")]  // a limit set for the lane on the KliveLLM page still holds
        [InlineData("Medium", "high", "low", "low")]
        [InlineData("Medium", null, null, null)]      // nothing picked: nothing sent, as before
        [InlineData("Medium", "low", null, "low")]
        public async Task ThePickedLevel_IsWhatTheRouterIsAsked(string thinkingType, string? laneLevel, string? picked, string? sentLevel)
        {
            var (llm, sent) = Service(thinkingType, laneLevel);
            Assert.Equal(sentLevel, (string?)(await AskAsync(llm, sent, picked))["reasoning_effort"]);
        }

        [Fact]
        public async Task APlainQuestion_TakesThePickedLevelToo()
        {
            var (llm, sent) = Service();
            await llm.QueryLLM("hello", caller: Lane, fixedThinking: "high");
            Assert.Equal("xhigh", (string?)Assert.Single(sent)["reasoning_effort"]);
        }

        [Theory]
        [InlineData("Off", "high", false)]   // ThinkingType wrote /no_think into the prompt; this caller thinks
        [InlineData("Off", null, true)]
        [InlineData("Medium", "off", true)]
        [InlineData("Medium", "high", false)]
        public async Task ThePrompt_NeverContradictsTheLevel(string thinkingType, string? picked, bool noThink)
        {
            var (llm, sent) = Service(thinkingType);
            string system = (string)(await AskAsync(llm, sent, picked))["messages"]![0]!["content"]!;
            Assert.Equal("You are a test." + (noThink ? " /no_think" : ""), system);
        }

        /// <summary>A changed level starts a Steward's conversation again instead of losing its cached prompt half way; no
        /// level picked keeps the key it had, so the update itself restarts nobody.</summary>
        [Fact]
        public async Task ABriefedSession_IsKeyedByTheLevelItsCallsAreSentWith()
        {
            var (plain, _) = Service("medium");
            string usual = await plain.GetBriefProviderKeyAsync(Lane);
            Assert.Equal(usual, await plain.GetBriefProviderKeyAsync(Lane, null));
            Assert.NotEqual(usual, await plain.GetBriefProviderKeyAsync(Lane, "high"));

            var (limited, _) = Service("medium", "low");
            Assert.Equal(await limited.GetBriefProviderKeyAsync(Lane), await limited.GetBriefProviderKeyAsync(Lane, "high"));
        }

        [Theory]
        [InlineData("High", "high")]
        [InlineData(" off ", "off")]
        [InlineData("Auto", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void AChoice_NamesALevelOrLeavesItAlone(string? choice, string? level) => Assert.Equal(level, ThinkingChoice.Level(choice));

        // ── KliveAgent ──

        [Theory]
        [InlineData("v1", "Auto", "low")]      // the first step of a run, as before
        [InlineData("v1", "High", "high")]
        [InlineData("v2", "Auto", "medium")]
        [InlineData("v2", "High", "high")]
        public async Task KliveAgent_ThinksAtItsOwnSetting_OnBothEngines(string engine, string choice, string sentLevel)
        {
            using var bench = await AgentBench.StartAsync(engine);
            Assert.Null(await KliveAgentRunSettings.ReadFixedThinkingAsync(bench.Agent)); // puts it on the OmniSettings page
            await bench.SetAsync(KliveAgentRunSettings.ThinkingSetting, choice, OmniSettingType.Dropdown);

            bench.Model.Say("Hello.");
            await bench.Agent.RunDurableAsync("hello", "thinking-" + Guid.NewGuid().ToString("N"), "Klives", background: false).WaitAsync(TimeSpan.FromSeconds(90));

            Assert.Equal(sentLevel, (string?)bench.Model.Last!["reasoning"]!["effort"]);
        }
    }
}
