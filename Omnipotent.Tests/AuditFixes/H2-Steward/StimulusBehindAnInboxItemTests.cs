using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Omnipotent.Service_Manager;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;
using Omnipotent.Services.KliveLLM;
using DemiurgeService = Omnipotent.Services.Demiurge.Demiurge;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.AuditFixes.H2_Steward
{
    /// <summary>A stimulus that wakes a Commander whose inbox holds something else is not taken for delivered by
    /// that wake: the queue keeps it until a wake has really had it, and then no longer.</summary>
    [Collection("DemiurgeSerial")]
    public sealed class StimulusBehindAnInboxItemTests : IDisposable
    {
        private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        private readonly string temp = Path.Combine(Path.GetTempPath(), "h2-steward", Guid.NewGuid().ToString("N"));
        private readonly DemiurgeService svc = new();
        private readonly Steward steward;
        private readonly List<string> asked = new();
        private readonly TaskCompletionSource answers = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public StimulusBehindAnInboxItemTests()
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
            Set(nameof(DemiurgeService.SubAgents), new StewardSubAgentManager(svc.Store, svc.EventLog));
            Set(nameof(DemiurgeService.WakeAdmission), new StewardWakeAdmission(() => 3));
            Set(nameof(DemiurgeService.CacheHealth), new StewardCacheHealthMonitor(temp));
            Set(nameof(DemiurgeService.Budget), new StewardBudgetLedger(svc.Store, svc.EventLog,
                new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { }));
            Set(nameof(DemiurgeService.GrandPlans), new StewardGrandPlanStore(_ => { }));
            Set(nameof(DemiurgeService.WakeCycle), new StewardWakeCycle(svc.EventLog, svc.Digests, new StewardRetrievalIndex(svc.EventLog))
                { DescribeTaskForce = svc.DescribeTaskForceForSeed });
            Set(nameof(DemiurgeService.StimulusQueue), new StimulusQueue(_ => { }) { OnClaim = Deliver });
            Set(nameof(DemiurgeService.CommanderRunner), new StewardCommanderRunner(svc));
            Set(nameof(DemiurgeService.SubAgentRunner), new StewardSubAgentRunner(svc));
            steward = svc.Store.CreateSteward("t", "goal", 100, 100, 10, subAgentCap: 4);
            steward.Status = StewardStatus.Active;
            svc.Store.SaveSteward(steward);
            svc.SubAgents.EnsureCommander(steward.StewardID);
            svc.Settings.Update(steward.StewardID, s => s.LiveActivityStreaming = false);
        }

        public void Dispose()
        {
            answers.TrySetResult();
            svc.StimulusQueue.Stop();
            svc.CommanderRunner.CancelAllActiveWakes("test over");
            SpinWait.SpinUntil(() => svc.RuntimeState.Get(steward.StewardID).ActiveWakeLease == null, TimeSpan.FromSeconds(20));
            try { Directory.Delete(temp, recursive: true); } catch { }
        }

        private void Set(string name, object value) => typeof(DemiurgeService).GetProperty(name)!.SetValue(svc, value);

        private Task<string?> Deliver(StimulusEnvelope env) =>
            (Task<string?>)typeof(DemiurgeService).GetMethod("DeliverStimulusAsync", Private)!.Invoke(svc, new object[] { env })!;

        private void Hold(string payload) =>
            svc.RuntimeState.EnqueueTrigger(steward.StewardID, new StewardWakeTrigger { Payload = payload, Durable = true });

        private StimulusEnvelope Envelope(string kind, string payload) => new()
        {
            StewardID = steward.StewardID, HookID = "h", SourceKind = kind, Payload = payload, DestinationAgentID = "commander",
        };

        private List<StewardEvent> Wakes() =>
            svc.EventLog.ReadTail(steward.StewardID, 400).Where(e => e.Type == StewardEventTypes.CommanderWake).ToList();

        /// <summary>Every model turn is answered with one line of prose, which ends a wake.</summary>
        private void WireModel()
        {
            var doc = new LlmRoutingDocument();
            doc.Routers.Add(new LlmRouterDefinition { Id = "flat", Name = "flat", BaseUrl = "https://flat.test/v1", DefaultModel = "flat-model", Billing = LlmBilling.Flat });
            doc.Services["Demiurge"] = new LlmRoutePolicy { Router = "flat" };
            var llm = new LlmService(new HttpClient(new ModelHandler(asked, answers.Task)))
            {
                Routing = LlmRoutingStore.InMemory(doc), ActiveProviderOverride = LlmService.LLMProvider.CustomOpenAI,
                RouterConfigurationOverride = router => new LlmService.RemoteLLMProviderConfiguration(
                    LlmService.LLMProvider.CustomOpenAI, router.Name, "https://flat.test/v1/chat/completions", "key", "flat-model"),
            };
            typeof(OmniService).GetField("ServiceActive", Private)!.SetValue(llm, true);
            var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            manager.activeServices = new List<OmniService> { llm };
            svc.ReplaceDataManager(manager);
        }

        private sealed class ModelHandler(List<string> asked, Task mayAnswer) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
                lock (asked) asked.Add(body);
                await mayAnswer.WaitAsync(ct);
                const string answer = "{\"id\":\"gen\",\"model\":\"flat-model\",\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}],"
                    + "\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":1,\"total_tokens\":11}}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
            }
        }

        [Fact]
        public async Task TheStimulusReachesTheCommander_AfterTheInboxItem_AndOnlyOnce()
        {
            WireModel();
            answers.SetResult();
            Hold("Finish the held instruction.");
            var env = Envelope("webhook", new string('x', 1500) + " END-OF-THE-MAIL");
            await svc.StimulusQueue.EnqueueAsync(env, "commander");

            bool Had(string text) { lock (asked) return asked.Any(b => b.Contains(text)); }
            Assert.True(SpinWait.SpinUntil(() => Had("END-OF-THE-MAIL"), TimeSpan.FromSeconds(60)), string.Join("\n",
                svc.EventLog.ReadTail(steward.StewardID, 40).Select(e => e.Type + ": " + e.Text)));
            Assert.True(Had("Finish the held instruction."));
            string journal = Path.Combine(Omnipotent.Data_Handling.OmniPaths.GetPath(
                Omnipotent.Data_Handling.OmniPaths.GlobalPaths.DemiurgeStimulusDirectory), steward.StewardID + "__h.queue.jsonl");
            Assert.True(SpinWait.SpinUntil(() => !File.Exists(journal), TimeSpan.FromSeconds(60)));

            await Task.Delay(TimeSpan.FromSeconds(5)); // two retries' worth
            Assert.Collection(Wakes(), w => Assert.Contains("held instruction", w.Text), w => Assert.Contains("webhook", w.Text));
        }

        [Theory]
        [InlineData("webhook", "commander")]
        [InlineData("inter-agent", "commander")]
        [InlineData("webhook", "a-retired-worker")]
        public async Task AWakeThatRanTheInboxItem_IsNoReceipt(string kind, string destination)
        {
            Hold("Finish the held instruction.");
            var env = Envelope(kind, "the mail");
            env.DestinationAgentID = destination;

            Assert.Null(await Deliver(env));

            Assert.Contains("held instruction", Wakes()[0].Text); // the wake did start
        }

        [Fact]
        public async Task AWakeThatRanTheStimulus_IsItsReceipt()
        {
            string? receipt = await Deliver(Envelope("webhook", "the mail"));
            Assert.Equal(Assert.Single(Wakes()).WakeID, receipt);
        }

        [Fact]
        public async Task TheInboxCopyOfTheSameMessage_IsItsReceipt_ThoughItsAgeReadsDifferently()
        {
            var env = Envelope("inter-agent", "page 3 is done");
            env.CreatedAt = DateTime.UtcNow.AddMinutes(-10);
            string now = DemiurgeService.StimulusTriggerText(env), earlier = now.Replace("(10m ago)", "(just now)");
            Assert.NotEqual(now, earlier);
            Hold(earlier);

            string? receipt = await Deliver(env);

            Assert.NotNull(receipt);
            Assert.Equal(receipt, Wakes()[0].WakeID);
        }

        /// <summary>One permit for the whole fleet, and another Steward has it.</summary>
        private void FillTheFleet()
        {
            svc.WakeAdmission.Configure(cap: 1);
            Assert.True(svc.WakeAdmission.TryAdmit("another", "commander", "busy", out _));
        }

        private void FreeThePermit() => svc.ResumeDeferredWakes(svc.WakeAdmission.Release("another", "commander"));

        private List<StewardEvent> WakesOf(string agentID) => svc.EventLog.ReadTail(steward.StewardID, 400)
            .Where(e => e.Type is StewardEventTypes.CommanderWake or StewardEventTypes.AgentWake && e.AgentID == agentID).ToList();

        private string Destination(bool worker) => !worker ? "commander"
            : svc.SubAgents.Spawn(steward.StewardID, "commander", StewardAgentTier.Text, "clerk", "files the mail").AgentID;

        [Theory]
        [InlineData("webhook", false, true)]
        [InlineData("webhook", false, false)] // the wake is over before the queue asks again
        [InlineData("inter-agent", false, true)]
        [InlineData("webhook", true, false)]
        [InlineData("inter-agent", true, true)]
        public async Task AStimulusHeldForCapacity_IsRunByOneWake(string kind, bool worker, bool longWake)
        {
            WireModel();
            if (!longWake) answers.SetResult();
            string agentID = Destination(worker);
            FillTheFleet();
            var env = Envelope(kind, "END-OF-THE-MAIL");
            env.DestinationAgentID = agentID;
            env.CreatedAt = DateTime.UtcNow.AddMinutes(-10).AddSeconds(-58); // its stated age changes while it waits
            await svc.StimulusQueue.EnqueueAsync(env, agentID);
            Assert.True(SpinWait.SpinUntil(() => svc.WakeAdmission.IsDeferred(steward.StewardID, agentID), TimeSpan.FromSeconds(20)));
            Assert.Empty(WakesOf(agentID));

            FreeThePermit();

            if (longWake) await Task.Delay(TimeSpan.FromSeconds(3)); // the queue offers it every 2 s
            answers.TrySetResult();
            string journal = Path.Combine(Omnipotent.Data_Handling.OmniPaths.GetPath(
                Omnipotent.Data_Handling.OmniPaths.GlobalPaths.DemiurgeStimulusDirectory), steward.StewardID + "__h.queue.jsonl");
            Assert.True(SpinWait.SpinUntil(() => !File.Exists(journal), TimeSpan.FromSeconds(60)), string.Join("\n",
                svc.EventLog.ReadTail(steward.StewardID, 40).Select(e => e.Type + ": " + e.Text)));
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.Contains(kind, Assert.Single(WakesOf(agentID)).Text);
            lock (asked)
            {
                Assert.Contains(asked, b => b.Contains("END-OF-THE-MAIL"));
                Assert.DoesNotContain(asked, b => b.Contains("NEW MESSAGE (mid-wake") || b.Contains("MESSAGE FROM A SUB-AGENT"));
            }
        }

        [Theory]
        [InlineData("webhook", false)]
        [InlineData("inter-agent", false)]
        [InlineData("webhook", true)]
        [InlineData("inter-agent", true)]
        public async Task TheResumedWake_IsTheReceipt_ForOneStimulusOnly(string kind, bool worker)
        {
            WireModel();
            FillTheFleet();
            var env = Envelope(kind, "the mail");
            env.DestinationAgentID = Destination(worker);
            Assert.Null(await Deliver(env));

            FreeThePermit();

            string wakeID = Assert.Single(WakesOf(env.DestinationAgentID)).WakeID!;
            var other = Envelope(kind, "another mail");
            other.DestinationAgentID = env.DestinationAgentID;
            if (kind == "webhook") Assert.Null(await Deliver(other)); // waits for its own wake
            Assert.Equal(wakeID, await Deliver(env));
            if (kind == "webhook") Assert.Null(await Deliver(env)); // a second event with the same words
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AResumedWakeThatFailed_IsNoReceipt(bool worker)
        {
            FillTheFleet(); // and no model is wired, so the wake fails at once
            var env = Envelope("webhook", "the mail");
            env.DestinationAgentID = Destination(worker);
            Assert.Null(await Deliver(env));
            FreeThePermit();
            string failed = Assert.Single(WakesOf(env.DestinationAgentID)).WakeID!;
            Assert.True(SpinWait.SpinUntil(() => svc.EventLog.ReadTail(steward.StewardID, 400)
                .Any(e => e.WakeID == failed && e.Type == StewardEventTypes.WakeFailed), TimeSpan.FromSeconds(30)));

            string? receipt = null;
            Assert.True(SpinWait.SpinUntil(() => (receipt = Deliver(env).Result) != null && receipt != failed, TimeSpan.FromSeconds(30)));

            Assert.NotEqual(StimulusQueue.DiscardReceipt, receipt);
            Assert.Contains(WakesOf(env.DestinationAgentID), w => w.WakeID == receipt);
        }

        [Fact]
        public async Task AWorkerMessageRefusedByABackoff_IsKeptByTheQueueAlone()
        {
            var env = Envelope("inter-agent", "page 3 is done");
            env.DestinationAgentID = Destination(worker: true);
            svc.RuntimeState.DeferProviderAdmission(steward.StewardID, env.DestinationAgentID, DateTime.UtcNow.AddMinutes(5));
            Assert.Null(await Deliver(env));

            // A copy here would reach the worker beside the queue's own delivery.
            var held = (System.Collections.IDictionary)typeof(StewardSubAgentRunner).GetField("steerQueue", Private)!.GetValue(svc.SubAgentRunner)!;
            Assert.Empty(held);
            svc.RuntimeState.ClearProviderAdmission(steward.StewardID);
            Assert.Equal(await Deliver(env), Assert.Single(WakesOf(env.DestinationAgentID)).WakeID);
        }

        [Fact]
        public void OnlyTheHeadersAgeIsIgnored()
        {
            const string header = "[inter-agent · received 2026-12-01 09:00 UTC ";
            Assert.True(StewardCommanderRunner.SameStimulus(header + "(just now)] done (a)", header + "(2h 5m ago)] done (a)"));
            Assert.False(StewardCommanderRunner.SameStimulus(header + "(just now)] done (a)", header + "(just now)] done (b)"));
            Assert.False(StewardCommanderRunner.SameStimulus("Finish (a)", "Finish (b)"));
            Assert.True(StewardCommanderRunner.SameStimulus("[undeliverable stimulus for w1] " + header + "(1m ago)] x",
                "[undeliverable stimulus for w1] " + header + "(3m ago)] x"));
        }
    }
}
