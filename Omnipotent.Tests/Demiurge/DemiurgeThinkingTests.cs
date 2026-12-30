using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Service_Manager;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;
using Omnipotent.Services.KliveLLM;
using DemiurgeService = Omnipotent.Services.Demiurge.Demiurge;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>How hard Stewards and their agents think: the two OmniSettings, down to what a real wake asks its model for.</summary>
    [Collection("DemiurgeSerial")]
    public sealed class DemiurgeThinkingTests : IDisposable
    {
        private readonly string temp = Path.Combine(Path.GetTempPath(), "demiurge-thinking", Guid.NewGuid().ToString("N"));
        private readonly OmniSettingsProtector protector = new(RandomNumberGenerator.GetBytes(32));
        private readonly DemiurgeService svc = new() { serviceID = "demiurge" };
        private readonly OmniGlobalSettingsManager settings;
        private readonly Handler model = new();
        private readonly Steward steward;
        private readonly StewardAgentRecord worker;

        public DemiurgeThinkingTests()
        {
            Directory.CreateDirectory(temp);
            Set(nameof(DemiurgeService.Store), new StewardStore(_ => { }));
            Set(nameof(DemiurgeService.EventLog), new StewardEventLogStore(_ => { }));
            Set(nameof(DemiurgeService.Digests), new StewardDigestStore(_ => { }));
            Set(nameof(DemiurgeService.RuntimeState), new StewardRuntimeStateStore(_ => { }, Path.Combine(temp, "runtime")));
            Set(nameof(DemiurgeService.Settings), new StewardSettingsStore());
            Set(nameof(DemiurgeService.TierRouter), new StewardTierRouter(svc.Settings));
            Set(nameof(DemiurgeService.Activity), new StewardAgentActivityTracker());
            Set(nameof(DemiurgeService.Gates), new StewardGateManager(svc.EventLog, _ => { }));
            Set(nameof(DemiurgeService.Directives), new StewardDirectiveStore(_ => { }, Path.Combine(temp, "directives")));
            Set(nameof(DemiurgeService.StimulusQueue), new StimulusQueue(_ => { }));
            Set(nameof(DemiurgeService.SubAgents), new StewardSubAgentManager(svc.Store, svc.EventLog));
            Set(nameof(DemiurgeService.WakeAdmission), new StewardWakeAdmission(() => 3));
            Set(nameof(DemiurgeService.CacheHealth), new StewardCacheHealthMonitor(temp));
            Set(nameof(DemiurgeService.Budget), new StewardBudgetLedger(svc.Store, svc.EventLog,
                new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { }));
            Set(nameof(DemiurgeService.GrandPlans), new StewardGrandPlanStore(_ => { }));
            Set(nameof(DemiurgeService.WakeCycle), new StewardWakeCycle(svc.EventLog, svc.Digests, new StewardRetrievalIndex(svc.EventLog))
                { DescribeTaskForce = svc.DescribeTaskForceForSeed });
            Set(nameof(DemiurgeService.CommanderRunner), new StewardCommanderRunner(svc));
            Set(nameof(DemiurgeService.SubAgentRunner), new StewardSubAgentRunner(svc));

            settings = new OmniGlobalSettingsManager(Path.Combine(temp, "settings"), protector) { serviceID = "settings" };
            settings.InitializeAsync().GetAwaiter().GetResult();
            var doc = new LlmRoutingDocument();
            doc.Services["Demiurge"] = new LlmRoutePolicy { Router = LlmRouterIds.AIRouter };
            var llm = new LlmService(new HttpClient(model))
            {
                Routing = LlmRoutingStore.InMemory(doc), ActiveProviderOverride = LlmService.LLMProvider.AIRouter,
                RouterConfigurationOverride = router => router.IsLocal ? null : new LlmService.RemoteLLMProviderConfiguration(
                    LlmService.LLMProvider.AIRouter, router.Name, "https://airouter.test/v1/chat/completions", "key", "Qwen3.8"),
            };
            foreach (OmniService service in new OmniService[] { settings, llm })
                typeof(OmniService).GetField("ServiceActive", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(service, true);
            var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            manager.activeServices = new List<OmniService> { settings, llm };
            svc.ReplaceDataManager(manager);

            steward = svc.Store.CreateSteward("t", "goal", 100, 100, 10, subAgentCap: 4);
            steward.Status = StewardStatus.Active;
            svc.Store.SaveSteward(steward);
            svc.SubAgents.EnsureCommander(steward.StewardID);
            worker = svc.SubAgents.Spawn(steward.StewardID, "commander", StewardAgentTier.Text, "scraper", "scrape");
            svc.Settings.Update(steward.StewardID, s => s.LiveActivityStreaming = false);
        }

        public void Dispose()
        {
            svc.StimulusQueue.Stop();
            svc.CommanderRunner.CancelAllActiveWakes("test over");
            SpinWait.SpinUntil(Asleep, TimeSpan.FromSeconds(20));
            protector.Dispose();
            try { Directory.Delete(temp, recursive: true); } catch { }
        }

        private void Set(string name, object value) => typeof(DemiurgeService).GetProperty(name)!.SetValue(svc, value);

        private bool Asleep() => svc.RuntimeState.Get(steward.StewardID) is { ActiveWakeLease: null, ActiveAgentWakeLeases.Count: 0 };

        private Task PickAsync(string setting, string choice) =>
            settings.SetOmniSetting(setting, choice, svc.serviceID, svc.GetName(), OmniSettingType.Dropdown);

        /// <summary>Every turn is answered with one line of prose, which ends the wake.</summary>
        private sealed class Handler : HttpMessageHandler
        {
            public readonly List<JObject> Sent = new();
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var body = JObject.Parse(await request.Content!.ReadAsStringAsync(ct));
                lock (Sent) Sent.Add(body);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                    "{\"id\":\"g\",\"model\":\"Qwen3.8\",\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}],"
                    + "\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":1,\"total_tokens\":11}}", Encoding.UTF8, "application/json") };
            }
        }

        /// <summary>A turn of a wake offers its tools; a helper call (the digest, triage) has none.</summary>
        private static bool Works(JObject body) => body["tools"] is JArray { Count: > 0 };

        /// <summary>What the first model turn of a wake was sent.</summary>
        private JObject FirstTurn(Func<string?> wake)
        {
            Assert.True(SpinWait.SpinUntil(Asleep, TimeSpan.FromSeconds(30)));
            int before;
            JObject? first = null;
            lock (model.Sent) before = model.Sent.Count;
            Assert.NotNull(wake());
            Assert.True(SpinWait.SpinUntil(() => { lock (model.Sent) return (first = model.Sent.Skip(before).FirstOrDefault(Works)) != null; }, TimeSpan.FromSeconds(60)),
                string.Join("\n", svc.EventLog.ReadTail(steward.StewardID, 20).Select(e => e.Type + ": " + e.Text)));
            return first!;
        }

        private JObject StewardTurn() => FirstTurn(() => svc.CommanderRunner.Wake(steward, "carry on"));
        private JObject AgentTurn() => FirstTurn(() => svc.SubAgentRunner.Wake(steward, worker, "carry on"));

        [Fact]
        public async Task StewardsAndAgents_ThinkAtTheirOwnSettings()
        {
            await svc.Thinking.LoadAsync(svc);
            settings.OnSettingsChanged += (_, change) => svc.Thinking.Changed(change.Setting);
            var plain = StewardTurn();
            Assert.Null(plain["reasoning_effort"]); // "Auto": no level asked for, as before
            Assert.Null(AgentTurn()["reasoning_effort"]);

            await PickAsync(DemiurgeThinking.StewardSetting, "High");
            await PickAsync(DemiurgeThinking.AgentSetting, "Low");

            var high = StewardTurn();
            Assert.Equal("xhigh", (string?)high["reasoning_effort"]);
            Assert.Equal((int)plain["max_tokens"]! + 4_000, (int)high["max_tokens"]!); // room for the extra thinking
            Assert.Equal("low", (string?)AgentTurn()["reasoning_effort"]);
            Assert.True(SpinWait.SpinUntil(Asleep, TimeSpan.FromSeconds(30)));

            // Every later turn too, and never the helper calls (they carry no tools), whose short answers it would use up.
            lock (model.Sent)
            {
                var since = model.Sent.SkipWhile(body => body != high).ToList();
                Assert.All(since, body => Assert.Equal((int)body["max_tokens"]! switch
                {
                    int limit when limit == (int)high["max_tokens"]! => "xhigh",
                    _ when Works(body) => "low",
                    _ => null,
                }, (string?)body["reasoning_effort"]));
            }
        }

        [Fact]
        public async Task ASavedLevel_IsReadWhenDemiurgeStarts()
        {
            await svc.Thinking.LoadAsync(svc);
            await PickAsync(DemiurgeThinking.AgentSetting, "Off");
            Assert.Null(svc.Thinking.Agent);

            var afterARestart = new DemiurgeThinking();
            await afterARestart.LoadAsync(svc);

            Assert.Equal((null, "off"), (afterARestart.Steward, afterARestart.Agent));
        }

        [Theory]
        [InlineData(8_192, null, 8_192)]
        [InlineData(8_192, "low", 8_192)]
        [InlineData(6_144, "high", 10_144)]
        [InlineData(32_768, "high", 32_768)]
        public void OnlyHigh_GetsMoreRoom(int configured, string? level, int limit) =>
            Assert.Equal(limit, DemiurgeThinking.OutputLimit(configured, level));
    }
}
