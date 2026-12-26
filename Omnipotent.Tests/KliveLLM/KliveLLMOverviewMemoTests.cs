using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Logging;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveLLM.Telemetry;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>
    /// /klivellm/overview through the real route handler: Klives' review of PR #19 asked for one build
    /// per key when several callers ask for the same page at once, and for the payload to carry the time
    /// it was built rather than the current clock. The memo is the shared SingleFlightMemo, so these tests
    /// check the route end of it: the same payload and the same asOf for simultaneous callers, one build
    /// behind them, and a warm repeat that answers with the earlier build time.
    /// </summary>
    public sealed class KliveLLMOverviewMemoTests : IDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "klivellm-overview-memo", Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            TestSqlitePools.ClearUnder(directory);
            try { Directory.Delete(directory, true); } catch { }
        }

        private static void MarkActive(OmniService service) =>
            typeof(OmniService)
                .GetField("ServiceActive", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(service, true);

        /// <summary>A manager with only a registry and a queue-only logger (the P058 pattern).</summary>
        private static OmniServiceManager RegistryOnly(params OmniService[] services)
        {
            var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            manager.activeServices = new List<OmniService>(services);
            var logger = new OmniLogging();
            MarkActive(logger);
            typeof(OmniServiceManager).GetField("logger", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(manager, logger);
            typeof(OmniServiceManager).GetField("registryLock", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(manager, new object());
            return manager;
        }

        /// <summary>The production wiring minus the threads: a real ledger on a temp file, the real query
        /// engine, the real routes registered onto a real KliveAPI.</summary>
        private async Task<ApiService> HarnessAsync()
        {
            Directory.CreateDirectory(directory);
            var ledger = new LlmTelemetry(new LlmTelemetryDb(Path.Combine(directory, "klivellm.db")));
            ledger.Start();
            var llm = new LlmService { Ledger = ledger };
            llm.Queries = new LlmQueryEngine(ledger.Db, () => llm.Prices, llm.BillingOf, llm.RouterNameOf);

            var api = new ApiService();
            var manager = RegistryOnly(llm, api);
            llm.ReplaceDataManager(manager);
            api.ReplaceDataManager(manager);
            MarkActive(llm);
            MarkActive(api);

            await Omnipotent.Services.KliveLLM.KliveLLMRoutes.RegisterAsync(llm);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { ledger.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5)); } catch { } };
            return api;
        }

        private static int OverviewBuilds()
        {
            var field = typeof(Omnipotent.Services.KliveLLM.KliveLLMRoutes)
                .GetField("OverviewMemo", BindingFlags.NonPublic | BindingFlags.Static)!;
            var memo = field.GetValue(null)!;
            return (int)memo.GetType().GetProperty("Builds")!.GetValue(memo)!;
        }

        private static async Task<(int Status, JObject Body)> CallAsync(ApiService api, params (string Name, string Value)[] query)
        {
            var parameters = new NameValueCollection();
            foreach (var (name, value) in query) parameters[name] = value;
            var capture = new ApiService.CapturedResponse();
            await api.ControllerLookup["/klivellm/overview"].action(new ApiService.UserRequest
            {
                route = "/klivellm/overview",
                user = new KMProfileManager.KMProfile { UserID = "route-test", Name = "Route test", Rank = ProfileRank.Klives, IsOwner = true, CanLogin = true },
                capture = capture,
                userParameters = parameters,
                userMessageContent = "",
            });
            return (capture.StatusCode, JObject.Parse(Encoding.UTF8.GetString(capture.Body)));
        }

        [Fact]
        public async Task TheRote_IsRegistered_AndAnswersWithAPayloadAndItsBuildTime()
        {
            var api = await HarnessAsync();
            var (status, body) = await CallAsync(api, ("subject", "plain-" + Guid.NewGuid().ToString("N")));
            Assert.Equal(200, status);
            Assert.NotNull(body["data"]);
            Assert.True(body["asOf"]!.Value<long>() > 0);
        }

        [Fact]
        public async Task EightSimultaneousRequests_ForOneWindow_BuildOnce_AndSeeTheSameAnswerAndTime()
        {
            var api = await HarnessAsync();
            string subject = "burst-" + Guid.NewGuid().ToString("N");
            int before = OverviewBuilds();

            var calls = Enumerable.Range(0, 8).Select(_ => Task.Run(() => CallAsync(api, ("subject", subject), ("range", "7d")))).ToList();
            var answers = await Task.WhenAll(calls);

            Assert.All(answers, a => Assert.Equal(200, a.Status));
            Assert.Equal(1, OverviewBuilds() - before);
            // One build, one time: every caller was served the same payload with the same asOf.
            var first = answers[0].Body;
            foreach (var (_, body) in answers)
            {
                Assert.Equal(first["asOf"]!.Value<long>(), body["asOf"]!.Value<long>());
                Assert.True(JToken.DeepEquals(first["data"], body["data"]));
            }
        }

        [Fact]
        public async Task AWarmRepeat_ReportsTheTimeTheDataWasBuilt_NotTheCurrentClock()
        {
            var api = await HarnessAsync();
            string subject = "warm-" + Guid.NewGuid().ToString("N");

            var (_, first) = await CallAsync(api, ("subject", subject), ("range", "7d"));
            await Task.Delay(150);
            long calledAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var (status, second) = await CallAsync(api, ("subject", subject), ("range", "7d"));

            Assert.Equal(200, status);
            Assert.Equal(first["asOf"]!.Value<long>(), second["asOf"]!.Value<long>());
            Assert.True(second["asOf"]!.Value<long>() < calledAt);
        }

        [Fact]
        public async Task ADifferentWindow_IsItsOwnAnswer()
        {
            var api = await HarnessAsync();
            string subject = "windows-" + Guid.NewGuid().ToString("N");
            int before = OverviewBuilds();

            await CallAsync(api, ("subject", subject), ("range", "7d"));
            await CallAsync(api, ("subject", subject), ("range", "30d"));

            Assert.Equal(2, OverviewBuilds() - before);
        }
    }
}
