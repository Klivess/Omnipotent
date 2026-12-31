using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.KliveLLM.Telemetry;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>
    /// End to end on the test seam: a caller's call is planned from the routing document, sent to its
    /// router, falls back when that router fails on its own side, and leaves a ledger row that the
    /// queries read back. And the request bytes a call sends do not change when routing is set to the
    /// router it would have used anyway (the prefix cache depends on that).
    /// </summary>
    public class KliveLLMRoutedCallTests : IAsyncLifetime
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "klivellm-routed-" + Guid.NewGuid().ToString("N"));
        private LlmTelemetry ledger = null!;
        private readonly List<(string Host, string Body)> requests = new();
        private readonly HashSet<string> failingHosts = new(StringComparer.OrdinalIgnoreCase);

        public Task InitializeAsync()
        {
            Directory.CreateDirectory(dir);
            ledger = new LlmTelemetry(new LlmTelemetryDb(Path.Combine(dir, "klivellm.db")),
                new LlmTelemetryOptions { FlushInterval = TimeSpan.FromMilliseconds(40) });
            ledger.Start();
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            await ledger.DisposeAsync();
            TestSqlitePools.ClearUnder(dir);
            try { Directory.Delete(dir, true); } catch { }
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, string, HttpResponseMessage> answer;
            public Handler(Func<HttpRequestMessage, string, HttpResponseMessage> answer) => this.answer = answer;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
                return answer(request, body);
            }
        }

        [Fact]
        public async Task HowLongARouterKeepsAPrefix_IsReadBackFromTheLedger_AfterARestart()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // More than a page of calls: 600 sessions of two, 20 s apart (kept) or 200 s apart (lost).
            for (int i = 0; i < 1_200; i++)
            {
                bool second = i % 2 == 1, slow = i / 2 % 2 == 1;
                long started = now - 86_400_000 + i / 2 * 1_000L + (second ? (slow ? 200_000 : 20_000) : 0);
                ledger.Enqueue(new LlmCallRecord
                {
                    Id = i + 1, Service = "Demiurge", Lane = "commander", SessionId = "s" + i / 2, Kind = "tool", Router = "short", CacheEpochTurn = second ? 2 : 1,
                    StartedMs = started, EndedMs = started + 1_000, Outcome = LlmOutcome.Ok, CacheMetrics = true, PromptTokens = 50_000, CachedTokens = second && slow ? 0 : 49_000,
                });
            }
            await ledger.FlushAsync();
            var llm = new LlmService();
            Assert.Null(llm.PrefixSurvival.GoneAfter("short"));
            llm.SeedPrefixSurvival(ledger.Db);
            Assert.Equal(TimeSpan.FromSeconds(180), llm.PrefixSurvival.GoneAfter("short"));
        }

        private LlmService Service(LlmRoutingDocument doc, LlmService.LLMProvider provider = LlmService.LLMProvider.OpenRouter)
        {
            var http = new HttpClient(new Handler((request, body) =>
            {
                string host = request.RequestUri!.Host;
                lock (requests) requests.Add((host, body));
                if (failingHosts.Contains(host))
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"error\":{\"message\":\"down\"}}") };
                string model = Newtonsoft.Json.Linq.JObject.Parse(body).Value<string>("model") ?? "";
                string reply = "{\"id\":\"gen-1\",\"model\":\"" + model + "\",\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}],"
                    + "\"usage\":{\"prompt_tokens\":1200,\"completion_tokens\":30,\"total_tokens\":1230,\"prompt_tokens_details\":{\"cached_tokens\":1000}}}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
            }));
            var service = new LlmService(http)
            {
                Routing = LlmRoutingStore.InMemory(doc),
                ActiveProviderOverride = provider,
                Ledger = ledger,
            };
            service.Queries = new LlmQueryEngine(ledger.Db, () => service.Prices, service.BillingOf, service.RouterNameOf);
            service.RouterConfigurationOverride = router => router.IsLocal ? null : new LlmService.RemoteLLMProviderConfiguration(
                router.Kind == "openrouter" ? LlmService.LLMProvider.OpenRouter
                    : router.Id == LlmRouterIds.AIRouter ? LlmService.LLMProvider.AIRouter : LlmService.LLMProvider.CustomOpenAI,
                router.Name, $"https://{router.Id}.test/v1/chat/completions", "key-" + router.Id,
                router.DefaultModel ?? router.Id + "-default");
            return service;
        }

        private static LlmRouterDefinition Router(string id, LlmBilling billing) => new()
        {
            Id = id, Name = id, BaseUrl = $"https://{id}.test/v1", DefaultModel = id + "-model", Billing = billing,
        };

        private static void Seed(LlmService service, string session, LlmCaller caller)
        {
            service.StartToolSession(session, "SYSTEM", caller);
            // No receipt stamp, so two runs of the same conversation send the same bytes.
            service.AppendCacheStableWakeSeedToToolSession(session, "Do the thing.");
        }

        [Fact]
        public async Task AFailingRouter_FallsBack_ThenIsSkippedUntilTriedAgain_AndTheLedgerSaysSo()
        {
            var doc = new LlmRoutingDocument();
            doc.Routers.Add(Router("alpha", LlmBilling.PerToken));
            doc.Routers.Add(Router("beta", LlmBilling.PerToken));
            doc.Lanes["Stratum/engineer"] = new LlmRoutePolicy { Router = "alpha", Fallbacks = new() { new() { Router = "beta" } } };
            failingHosts.Add("alpha.test");
            var service = Service(doc);

            Seed(service, "stratum-engineer-p-1", LlmConsumerCatalog.Callers.StratumEngineer);
            var first = await service.QueryToolSessionAsync("stratum-engineer-p-1", new List<HFWrapper.HFTool>(), maxTokensOverride: 50);
            Assert.True(first.Success);
            Assert.Equal("beta", first.RouterId);
            Assert.Equal("alpha", first.FallbackFrom);
            Assert.Equal(4, first.Attempts);
            Assert.Equal(3, requests.Count(r => r.Host == "alpha.test"));
            Assert.Equal("beta-model", first.Model);

            // The circuit now sends the lane straight to its fallback: no retry chain on the dead router.
            Seed(service, "stratum-engineer-p-2", LlmConsumerCatalog.Callers.StratumEngineer);
            var second = await service.QueryToolSessionAsync("stratum-engineer-p-2", new List<HFWrapper.HFTool>(), maxTokensOverride: 50);
            Assert.Equal("beta", second.RouterId);
            Assert.Equal(3, requests.Count(r => r.Host == "alpha.test"));

            await ledger.FlushAsync();
            var calls = ledger.Db.QueryCalls(new LlmCallFilter { FromMs = 0, ToMs = long.MaxValue, Services = new[] { "Stratum" } }, out _);
            Assert.Equal(2, calls.Count);
            var fallback = calls.Single(c => c.SessionId == "stratum-engineer-p-1");
            Assert.True(fallback.Has(LlmCallFlags.Fallback));
            Assert.Equal("alpha", fallback.FallbackFrom);
            Assert.Equal("beta", fallback.Router);
            Assert.Equal(1200, fallback.PromptTokens);
            Assert.Equal(1000, fallback.CachedTokens);
            Assert.Equal(new[] { "alpha", "alpha", "alpha", "beta" }, fallback.AttemptLog!.Select(a => a.Router));
            Assert.Equal(3, fallback.AttemptLog!.Count(a => a.Outcome == LlmOutcome.Unavailable));
        }

        /// <summary>An agent waits for a tool: 5 minutes leave its conversation alone. After 20 minutes its cache is taken for
        /// gone, so a long history is cut, and only then does the queue take the conversation for a new one.</summary>
        [Theory]
        [InlineData(5, 200, false, false)]
        [InlineData(20, 2, false, true)]
        [InlineData(20, 200, true, true)]
        public async Task AfterAPause_AConversationKeepsItsPlaceInTheQueue_UnlessItsTextWasRewritten(int minutes, int batches, bool rewritten, bool newEpoch)
        {
            const string id = "demiurge-commander-pause";
            var doc = new LlmRoutingDocument();
            doc.Routers.Add(Router("flat", LlmBilling.Flat));
            doc.Lanes["Demiurge/commander"] = new LlmRoutePolicy { Router = "flat" };
            var service = Service(doc);
            service.StartOrContinueBriefedToolSession(id, "SYSTEM", new[] { new ToolSessionBriefSection("plan", "Do the thing.") }, "key", 200_000,
                caller: LlmConsumerCatalog.Callers.DemiurgeCommander);
            var session = ((Dictionary<string, LlmService.KliveLLMSession>)typeof(LlmService)
                .GetField("sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!)[id];
            Task Ask() => service.QueryToolSessionAsync(id, new List<HFWrapper.HFTool>(), maxTokensOverride: 50, compactAboveTokensOverride: 0);
            await Ask();
            for (int i = 0; i < batches; i++)
            {
                session.structuredMessages.Add(new HFWrapper.HFMessage { role = "assistant", content = "", tool_calls = new() { new() { id = "c" + i, function = new() { name = "read", arguments = "{}" } } } });
                session.structuredMessages.Add(new HFWrapper.HFMessage { role = "tool", tool_call_id = "c" + i, name = "read", content = i + new string('x', 2_000) });
            }
            string sent = Newtonsoft.Json.JsonConvert.SerializeObject(session.structuredMessages), name = session.cachePrefixID, epoch = session.cacheEpochID;
            session.lastUpdated = DateTime.UtcNow.AddMinutes(-minutes);
            await Ask();

            Assert.Equal(!rewritten, Newtonsoft.Json.JsonConvert.SerializeObject(session.structuredMessages.SkipLast(1)) == sent);
            Assert.Equal(rewritten, session.cachePrefixID != name);
            Assert.Equal(newEpoch, session.cacheEpochID != epoch);
            await ledger.FlushAsync();
            var last = ledger.Db.QueryCalls(new LlmCallFilter { FromMs = 0, ToMs = long.MaxValue }, out _).MaxBy(c => c.Id)!;
            Assert.Equal(newEpoch, last.Has(LlmCallFlags.ColdStart));
            Assert.Equal(newEpoch && !rewritten, last.Has(LlmCallFlags.AfterPause));
        }

        [Fact]
        public async Task AFlatFeeLane_NeverFallsOntoAPaidRouter()
        {
            var doc = new LlmRoutingDocument();
            doc.Routers.Add(Router("flat", LlmBilling.Flat));
            doc.Routers.Add(Router("paid", LlmBilling.PerToken));
            doc.Lanes["Stratum/engineer"] = new LlmRoutePolicy { Router = "flat", Fallbacks = new() { new() { Router = "paid" } } };
            failingHosts.Add("flat.test");
            var service = Service(doc);
            Seed(service, "stratum-engineer-p-3", LlmConsumerCatalog.Callers.StratumEngineer);

            var error = await Assert.ThrowsAsync<RemoteLLMException>(() =>
                service.QueryToolSessionAsync("stratum-engineer-p-3", new List<HFWrapper.HFTool>(), maxTokensOverride: 50));
            Assert.Equal(RemoteLLMFailureKind.ProviderUnavailable, error.Kind);
            Assert.DoesNotContain(requests, r => r.Host == "paid.test");
        }

        [Fact]
        public async Task APausedOrNeverSpendingLane_IsRefusedBeforeAnythingIsSent()
        {
            var doc = new LlmRoutingDocument();
            doc.Services["Stratum"] = new LlmRoutePolicy { Paused = true, PausedReason = "maintenance" };
            var service = Service(doc);
            Seed(service, "stratum-engineer-p-4", LlmConsumerCatalog.Callers.StratumEngineer);
            var paused = await Assert.ThrowsAsync<RemoteLLMException>(() =>
                service.QueryToolSessionAsync("stratum-engineer-p-4", new List<HFWrapper.HFTool>(), maxTokensOverride: 50));
            Assert.Equal(RemoteLLMFailureKind.Paused, paused.Kind);
            Assert.False(paused.IsRetryable);

            // OmniBlox may never spend per token: on OpenRouter it is refused, with the reason.
            var (ok, reason) = await service.CheckRouteAsync(LlmConsumerCatalog.Callers.OmniBloxAgents);
            Assert.False(ok);
            Assert.Contains("per token", reason);
            Assert.Empty(requests);

            await ledger.FlushAsync();
            var blocked = ledger.Db.QueryCalls(new LlmCallFilter { FromMs = 0, ToMs = long.MaxValue, Outcomes = new[] { LlmOutcome.Blocked } }, out _);
            Assert.Single(blocked);
        }

        [Fact]
        public async Task RoutingALaneToTheRouterItAlreadyUses_SendsTheSameBytes_AndAPinChangesOnlyTheModel()
        {
            async Task<string> Run(LlmRoutingDocument doc, string? modelOverride)
            {
                requests.Clear();
                var service = Service(doc);
                Seed(service, "demiurge-commander-p", LlmConsumerCatalog.Callers.DemiurgeCommander.For("p"));
                var response = await service.QueryToolSessionAsync("demiurge-commander-p", new List<HFWrapper.HFTool>(), maxTokensOverride: 64,
                    modelOverride: modelOverride, modelRoutes: new[] { "anthropic/claude-sonnet-4.5", "openai/gpt-5" });
                Assert.True(response.Success);
                return Assert.Single(requests).Body;
            }

            string unrouted = await Run(new LlmRoutingDocument(), null);
            var explicitDoc = new LlmRoutingDocument();
            explicitDoc.Lanes["Demiurge/commander"] = new LlmRoutePolicy { Router = LlmRouterIds.OpenRouter };
            Assert.Equal(unrouted, await Run(explicitDoc, null));
            Assert.Contains("\"model\":\"anthropic/claude-sonnet-4.5\"", unrouted);
            Assert.Contains("\"models\":[\"openai/gpt-5\"]", unrouted);

            var pinned = new LlmRoutingDocument();
            pinned.Lanes["Demiurge/commander"] = new LlmRoutePolicy { Router = LlmRouterIds.OpenRouter, Model = "openai/gpt-5-mini", Pin = true };
            string pinnedBody = await Run(pinned, null);
            Assert.Contains("\"model\":\"openai/gpt-5-mini\"", pinnedBody);
            Assert.DoesNotContain("\"models\"", pinnedBody);
            Assert.Equal(unrouted.Replace("\"model\":\"anthropic/claude-sonnet-4.5\"", "\"model\":\"openai/gpt-5-mini\"").Replace(",\"models\":[\"openai/gpt-5\"]", ""), pinnedBody);
        }

        [Theory]
        [InlineData("commander")]
        [InlineData("subagent")]
        [InlineData("council")]
        [InlineData("frontdesk")]
        [InlineData("utility")]
        public async Task ADemiurgeCall_NamesNoModel_AndIsSentWithTheOneSetForItsRoute(string lane)
        {
            var caller = new LlmCaller("Demiurge", lane);
            async Task<(string? Model, string Served)> Send(LlmRoutingDocument doc)
            {
                requests.Clear();
                var service = Service(doc);
                Seed(service, "demiurge-" + lane + "-p", caller.For("p"));
                var response = await service.QueryToolSessionAsync("demiurge-" + lane + "-p", new List<HFWrapper.HFTool>(), maxTokensOverride: 64);
                Assert.True(response.Success);
                return (Newtonsoft.Json.Linq.JObject.Parse(Assert.Single(requests).Body).Value<string>("model"), (await service.ServedByAsync(caller, null, CancellationToken.None)).Model);
            }

            var service = new LlmRoutingDocument();
            service.Services["Demiurge"] = new LlmRoutePolicy { Router = LlmRouterIds.OpenRouter, Model = "service/model" };
            Assert.Equal(("service/model", "service/model"), await Send(service));

            service.Lanes["Demiurge/" + lane] = new LlmRoutePolicy { Router = LlmRouterIds.OpenRouter, Model = "lane/model" };
            Assert.Equal(("lane/model", "lane/model"), await Send(service));

            // Nothing set for Demiurge: the default route's.
            var fallback = new LlmRoutingDocument { Default = new LlmRoutePolicy { Router = LlmRouterIds.OpenRouter, Model = "default/model" } };
            Assert.Equal(("default/model", "default/model"), await Send(fallback));
        }

        [Fact]
        public async Task ACallersOwnModel_ThatItsRouterDoesNotServe_IsRedirected()
        {
            var doc = new LlmRoutingDocument();
            doc.Services["Stratum"] = new LlmRoutePolicy { Router = LlmRouterIds.OpenRouter, Model = "openai/gpt-5" };
            var service = Service(doc);
            Seed(service, "stratum-engineer-p-5", LlmConsumerCatalog.Callers.StratumEngineer);
            // "Qwen3.8" is AIRouter's name for a model; OpenRouter would refuse it.
            var response = await service.QueryToolSessionAsync("stratum-engineer-p-5", new List<HFWrapper.HFTool>(), maxTokensOverride: 50, modelOverride: "Qwen3.8");
            Assert.True(response.Success);
            Assert.Contains("\"model\":\"openai/gpt-5\"", Assert.Single(requests).Body);
            await ledger.FlushAsync();
            var call = ledger.Db.QueryCalls(new LlmCallFilter { FromMs = 0, ToMs = long.MaxValue }, out _).Single();
            Assert.True(call.Has(LlmCallFlags.Redirected));
            Assert.Equal("Qwen3.8", call.ModelRequested);
        }

        private static LlmRequest GatewayRequest(string session, AIRouterWorkClass workClass) => Omnipotent.Services.OmniscienceV3.Llm.KliveLlmClient.Named(new LlmRequest
        {
            Purpose = "extract.slice", SessionKey = session, SystemPrompt = "SYSTEM", Turns = new[] { new LlmTurn("user", "Read this.") }, WorkClass = workClass,
        });

        [Fact]
        public async Task AGatewayCall_IsRoutedAndLoggedAsItsCaller_NotAsKliveLLM()
        {
            // Omniscience v3 reaches the models through the gateway, whose own file is inside Services/KliveLLM. The caller
            // it passes on is what the plan, the spending rule and the ledger row hang off.
            var service = Service(new LlmRoutingDocument(), LlmService.LLMProvider.AIRouter);
            var result = await service.QueryAsync(GatewayRequest("omniscience-bg-routed-1", AIRouterWorkClass.Background));
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Single(requests);

            await ledger.FlushAsync();
            var call = ledger.Db.QueryCalls(new LlmCallFilter { FromMs = 0, ToMs = long.MaxValue }, out _).Single();
            Assert.Equal("OmniscienceV3", call.Service);
            Assert.Equal("background", call.Lane);
            Assert.Equal("extract.slice", call.Operation);
        }

        [Fact]
        public async Task AnEmptyToolList_IsSentAsTheCallerGaveIt_AndOnlyTheGatewayLeavesTheKeyOut()
        {
            // Demiurge's front desk and summaries and Stratum's summary pass an empty list, and always have: their
            // request stays what it was. The gateway must not send an empty array, so it passes no list at all.
            var service = Service(new LlmRoutingDocument(), LlmService.LLMProvider.AIRouter);
            Seed(service, "stratum-engineer-p-tools", LlmConsumerCatalog.Callers.StratumEngineer);
            var direct = await service.QueryToolSessionAsync("stratum-engineer-p-tools", new List<HFWrapper.HFTool>(), maxTokensOverride: 50);
            Assert.True(direct.Success);
            var sent = Newtonsoft.Json.Linq.JObject.Parse(requests.Single().Body)["tools"] as Newtonsoft.Json.Linq.JArray;
            Assert.NotNull(sent);
            Assert.Empty(sent!);

            lock (requests) requests.Clear();
            var result = await service.QueryAsync(GatewayRequest("omniscience-bg-tools-1", AIRouterWorkClass.Background));
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Null(Newtonsoft.Json.Linq.JObject.Parse(requests.Single().Body)["tools"]);
        }

        [Fact]
        public async Task TheWindowAPromptIsPackedFor_IsThatOfTheModelTheCallersLaneIsRoutedTo()
        {
            // Omniscience v3 packs each prompt to the model's context window. Asked without a caller, the answer was
            // always the default route's model: a lane routed elsewhere was packed for a model it is never sent to.
            var doc = new LlmRoutingDocument();
            doc.Routers.Add(Router("wide", LlmBilling.Flat));
            doc.Lanes["OmniscienceV3/background"] = new LlmRoutePolicy { Router = "wide", Model = "wide-large" };
            var service = Service(doc, LlmService.LLMProvider.AIRouter);

            var (routed, routedModel) = await service.ServedByAsync(LlmConsumerCatalog.Callers.OmniscienceV3Background, null, default);
            Assert.Equal("wide", routed.RouterId);
            Assert.Equal("wide-large", routedModel);

            // The lane that is not routed goes where everything goes by default.
            var (unrouted, unroutedModel) = await service.ServedByAsync(LlmConsumerCatalog.Callers.OmniscienceV3Interactive, null, default);
            Assert.Equal(LlmRouterIds.AIRouter, unrouted.RouterId);
            Assert.Equal(unrouted.Model, unroutedModel);

            // And it is the model the call itself is sent with.
            var result = await service.QueryAsync(GatewayRequest("omniscience-bg-window-1", AIRouterWorkClass.Background));
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("wide.test", requests.Single().Host);
            Assert.Equal(routedModel, result.Model);
        }

        [Fact]
        public async Task OmniscienceV3_OnAPerTokenProvider_IsStoppedBeforeAnythingIsSent()
        {
            // Neither v3 lane spends per token unless that is changed on the KliveLLM page: on a billed router the call
            // is refused with the reason, and nothing leaves the machine.
            var service = Service(new LlmRoutingDocument(), LlmService.LLMProvider.OpenRouter);
            foreach (var workClass in new[] { AIRouterWorkClass.Background, AIRouterWorkClass.Interactive })
            {
                var result = await service.QueryAsync(GatewayRequest("omniscience-routed-" + workClass, workClass));
                Assert.False(result.Success);
                Assert.Contains("free or flat-fee", result.ErrorMessage);
            }
            Assert.Empty(requests);
        }
    }
}
