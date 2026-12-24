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
        private TaskCompletionSource answers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool providerRefuses, callsATool;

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

        /// <summary>Every model turn is answered with one line of prose, which ends a wake, or refused.</summary>
        private void WireModel()
        {
            var doc = new LlmRoutingDocument();
            doc.Routers.Add(new LlmRouterDefinition { Id = "flat", Name = "flat", BaseUrl = "https://flat.test/v1", DefaultModel = "flat-model", Billing = LlmBilling.Flat });
            doc.Services["Demiurge"] = new LlmRoutePolicy { Router = "flat" };
            var llm = new LlmService(new HttpClient(new ModelHandler(asked, () => answers.Task, () => providerRefuses, () => callsATool)))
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

        private sealed class ModelHandler(List<string> asked, Func<Task> mayAnswer, Func<bool> refuses, Func<bool> callsATool) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
                lock (asked) asked.Add(body);
                await mayAnswer().WaitAsync(ct);
                if (refuses())
                    return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":{\"message\":\"no\"}}", Encoding.UTF8, "application/json") };
                string message = callsATool() // no such tool: the wake is told so and goes on to its next turn
                    ? "\"finish_reason\":\"tool_calls\",\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"no_such_tool\",\"arguments\":\"{}\"}}]}"
                    : "\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}";
                string answer = "{\"id\":\"gen\",\"model\":\"flat-model\",\"choices\":[{\"index\":0," + message + "}],"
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

        private StimulusEnvelope Timer(string hookID, string payload)
        {
            var env = Envelope("timer", payload);
            env.HookID = hookID;
            return env;
        }

        [Fact]
        public async Task Timers_TakeTurnsWithTheInbox()
        {
            WireModel();
            foreach (string item in new[] { "one", "two", "three" }) Hold("held " + item);
            await svc.StimulusQueue.EnqueueAsync(Timer("a", "timer A"), "commander");
            await svc.StimulusQueue.EnqueueAsync(Timer("b", "timer B"), "commander");
            Assert.True(SpinWait.SpinUntil(() => { lock (asked) return asked.Count > 0; }, TimeSpan.FromSeconds(30)));
            await Task.Delay(TimeSpan.FromSeconds(3)); // the queue offers both every 2 s

            answers.SetResult();

            Assert.True(SpinWait.SpinUntil(() => Wakes().Count >= 5, TimeSpan.FromSeconds(60)));
            await Task.Delay(TimeSpan.FromSeconds(5)); // two retries' worth
            Assert.Collection(Wakes(), w => Assert.Contains("timer A", w.Text), w => Assert.Contains("held one", w.Text),
                w => Assert.Contains("timer B", w.Text), w => Assert.Contains("held two", w.Text), w => Assert.Contains("held three", w.Text));
        }

        [Fact]
        public async Task AWakeKlivesWaitsFor_DoesNotGoToATimer()
        {
            FillTheFleet();
            Hold("Finish the held instruction.");
            Assert.Null(await Deliver(Timer("a", "timer A")));

            Assert.NotNull(svc.CommanderRunner.Wake(steward, "Klives pressed resume.", urgent: true));

            Assert.Contains("held instruction", Wakes()[0].Text);
        }

        [Fact]
        public async Task ResumePressedWhileAWakeIsEnding_DoesNotGoToATimer()
        {
            WireModel();
            Assert.NotNull(await Deliver(Envelope("webhook", "the first")));
            Assert.Null(await Deliver(Timer("a", "timer A")));
            Assert.Null(svc.CommanderRunner.Wake(steward, "Klives pressed resume.", urgent: true));

            answers.SetResult();

            Assert.True(SpinWait.SpinUntil(() => Wakes().Count >= 2, TimeSpan.FromSeconds(60)));
            Assert.Contains("Klives pressed resume.", Wakes()[1].Text);
        }

        [Fact]
        public async Task AWaitingRecovery_GoesBeforeATimer_WhoeverStartsTheWake()
        {
            FillTheFleet();
            Assert.Null(await Deliver(Timer("a", "timer A")));
            Hold("[watchdog recovery] The last wake was stuck.");
            svc.WakeAdmission.Configure(cap: 3);

            Assert.NotNull(svc.CommanderRunner.Wake(steward, "Something else to do."));

            Assert.Contains("watchdog recovery", Wakes()[0].Text);
        }

        [Theory]
        [InlineData(48, "timer A")] // he no longer waits for it: it takes turns
        [InlineData(1, "his second message")]
        public async Task AMessageOfHis_GoesBeforeATimer_WhileItIsRecent(int hoursOld, string second)
        {
            WireModel();
            foreach (string text in new[] { "his first message", "his second message" })
                svc.RuntimeState.EnqueueTrigger(steward.StewardID, new StewardWakeTrigger
                    { Payload = text, Kind = StewardWakeTriggerKind.HumanMessage, Priority = 100, CreatedAt = DateTime.UtcNow.AddHours(-hoursOld) });
            Assert.NotNull(svc.CommanderRunner.Wake(steward, "Go on."));
            Assert.Null(await Deliver(Timer("a", "timer A")));

            answers.SetResult();

            Assert.True(SpinWait.SpinUntil(() => Wakes().Count >= 2, TimeSpan.FromSeconds(60)));
            Assert.Contains(second, Wakes()[1].Text);
        }

        [Fact]
        public void ATimerNotedAfterItsOwnWakeStarted_IsNotWaiting()
        {
            var turns = new StewardTimerTurns();
            var timer = Timer("a", "timer A");
            turns.Waits(timer, "timer A");
            turns.Started(steward.StewardID, "timer A");
            turns.Waits(timer, "timer A");
            turns.Started(steward.StewardID, "an inbox item");
            Assert.Null(turns.Next(steward.StewardID, DateTime.UtcNow));
        }

        [Fact]
        public async Task AWakeThatGoesToATimer_KeepsWhatItWasStartedWith()
        {
            FillTheFleet();
            Assert.Null(await Deliver(Timer("a", "timer A")));
            svc.WakeAdmission.Configure(cap: 3);

            Assert.NotNull(svc.CommanderRunner.Wake(steward, "Something else to do."));

            Assert.Contains("timer A", Wakes()[0].Text);
            Assert.Contains(svc.RuntimeState.ListPendingTriggers(steward.StewardID), t => t.Payload == "Something else to do.");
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

        [Fact]
        public async Task StimuliForARetiredWorker_DoNotReadTheStateEither_WhileTheCommanderIsAwake()
        {
            WireModel();
            Assert.NotNull(await Deliver(Envelope("timer", "the first")));
            Assert.True(SpinWait.SpinUntil(() => { lock (asked) return asked.Count > 0; }, TimeSpan.FromSeconds(30)));
            var env = Envelope("timer", "for someone gone");
            env.DestinationAgentID = "a-retired-worker";
            using (new FileStream(svc.RuntimeState.GetStatePath(steward.StewardID), FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Null(await Deliver(env));
        }

        [Theory]
        [InlineData(true)]  // the Commander is awake
        [InlineData(false)] // it has no permit
        public async Task StimuliThatMustWait_DoNotEachReadTheStewardsState_AndAllArriveOnce(bool awake)
        {
            WireModel();
            if (awake)
            {
                Assert.NotNull(await Deliver(Envelope("timer", "the first")));
                Assert.True(SpinWait.SpinUntil(() => { lock (asked) return asked.Count > 0; }, TimeSpan.FromSeconds(30)));
            }
            else
            {
                Hold("Finish the held instruction."); // the state file exists from here on
                FillTheFleet();
                Assert.Null(await Deliver(Envelope("timer", "the first")));
            }

            using (new FileStream(svc.RuntimeState.GetStatePath(steward.StewardID), FileMode.Open, FileAccess.Read, FileShare.None))
                for (int i = 0; i < 20; i++) // a read of the locked file would throw
                    Assert.Null(await Deliver(Envelope("file-watch", $"file number {i};")));

            for (int i = 0; i < 4; i++) await svc.StimulusQueue.EnqueueAsync(Envelope("file-watch", $"file number {i};"), "commander");
            if (!awake) FreeThePermit();
            answers.TrySetResult();
            string journal = Path.Combine(Omnipotent.Data_Handling.OmniPaths.GetPath(
                Omnipotent.Data_Handling.OmniPaths.GlobalPaths.DemiurgeStimulusDirectory), steward.StewardID + "__h.queue.jsonl");
            Assert.True(SpinWait.SpinUntil(() => !File.Exists(journal), TimeSpan.FromSeconds(60)));
            for (int i = 0; i < 4; i++) Assert.Single(Wakes(), w => w.Text.Contains($"file number {i};"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AWake_IsChargedToDemiurgeUnderTheStewardsName_WhoeverSentWhatWokeIt(bool worker)
        {
            WireModel();
            answers.SetResult();
            steward.Name = "Gardener " + steward.StewardID;
            svc.Store.SaveSteward(steward);
            var env = Envelope("webhook", "the mail");
            env.DestinationAgentID = Destination(worker);

            await WorkMeter.RunAsync(WorkMeter.TagFor("KliveMail", "Reading new mail"), () => Deliver(env));

            Assert.True(SpinWait.SpinUntil(() => { lock (asked) return asked.Count > 0; }, TimeSpan.FromSeconds(60)));
            var wake = Assert.Single(WorkMeter.Read(out _, out _), r => r.Tag.Activity == "Steward " + steward.Name);
            Assert.Equal(svc.GetName(), wake.Tag.Service);
            Assert.True(wake.Cycles > 0);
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

        private string JournalPath => Path.Combine(Omnipotent.Data_Handling.OmniPaths.GetPath(
            Omnipotent.Data_Handling.OmniPaths.GlobalPaths.DemiurgeStimulusDirectory), steward.StewardID + "__h.queue.jsonl");

        private string[] Steering(string agentID) =>
            ((System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentQueue<string>>)
                typeof(StewardSubAgentRunner).GetField("steerQueue", Private)!.GetValue(svc.SubAgentRunner)!)
            .TryGetValue($"{steward.StewardID}/{agentID}", out var queued) ? queued.ToArray() : Array.Empty<string>();

        private void WaitForTheFailedWake(string agentID) =>
            Assert.True(SpinWait.SpinUntil(() => !svc.SubAgentRunner.IsAwake(steward.StewardID, agentID)
                && svc.EventLog.ReadTail(steward.StewardID, 400).Any(e => e.AgentID == agentID && e.Type == StewardEventTypes.WakeDeferred),
                TimeSpan.FromSeconds(60)), string.Join("\n", svc.EventLog.ReadTail(steward.StewardID, 40).Select(e => e.Type + ": " + e.Text)));

        /// <summary>Times the conversation in this request was told the message as something new.</summary>
        private static int MidWakeCopies(string request, string message) =>
            System.Text.RegularExpressions.Regex.Matches(request, @"NEW MESSAGE \(mid-wake[^""]*" + message).Count;

        [Fact]
        public async Task AWorkerMessageWhoseWakeTheProviderFailed_IsGivenOnceToTheNextWake()
        {
            WireModel();
            providerRefuses = true;
            answers.SetResult();
            string agentID = Destination(worker: true);
            var env = Envelope("inter-agent", "POST-PAGE-THREE");
            env.DestinationAgentID = agentID;
            env.CreatedAt = DateTime.UtcNow.AddMinutes(-10).AddSeconds(-58); // its stated age changes during the backoff
            await svc.StimulusQueue.EnqueueAsync(env, agentID);
            WaitForTheFailedWake(agentID);

            await Task.Delay(TimeSpan.FromSeconds(5)); // two of the queue's retries, refused by the backoff
            Assert.Empty(Steering(agentID)); // the queue has the only copy
            Assert.Single(WakesOf(agentID));
            int before;
            lock (asked) before = asked.Count;
            providerRefuses = false;
            svc.RuntimeState.ClearProviderAdmission(steward.StewardID);

            Assert.True(SpinWait.SpinUntil(() => !File.Exists(JournalPath), TimeSpan.FromSeconds(60)));
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.Equal(2, WakesOf(agentID).Count);
            Assert.All(WakesOf(agentID), w => Assert.Contains("POST-PAGE-THREE", w.Text));
            lock (asked)
            {
                Assert.True(asked.Count > before);
                Assert.All(asked.Skip(before), request =>
                {
                    Assert.Contains("POST-PAGE-THREE", request);
                    Assert.Equal(0, MidWakeCopies(request, "POST-PAGE-THREE"));
                });
            }
        }

        [Fact]
        public async Task AWorkerMessageSteeredIntoAWakeTheProviderFailed_IsLeftToTheQueue()
        {
            WireModel();
            string agentID = Destination(worker: true);
            var agent = svc.SubAgents.Get(steward.StewardID, agentID)!;
            Assert.NotNull(svc.SubAgentRunner.Wake(steward, agent, "Continue.", queueIfBusy: false));
            Assert.True(SpinWait.SpinUntil(() => { lock (asked) return asked.Count > 0; }, TimeSpan.FromSeconds(60)));
            var env = Envelope("inter-agent", "POST-PAGE-THREE");
            env.DestinationAgentID = agentID;
            env.CreatedAt = DateTime.UtcNow.AddMinutes(-10).AddSeconds(-58);
            await svc.StimulusQueue.EnqueueAsync(env, agentID);
            Assert.True(SpinWait.SpinUntil(() => Steering(agentID).Length == 1, TimeSpan.FromSeconds(20)));
            Assert.NotNull(svc.SubAgentRunner.Wake(steward, agent, "A direct word.")); // nothing else keeps this one

            var first = answers;
            answers = new(TaskCreationOptions.RunContinuationsAsynchronously);
            providerRefuses = true;
            first.SetResult(); // the first wake fails with both unread
            WaitForTheFailedWake(agentID);
            Assert.True(SpinWait.SpinUntil(() => Steering(agentID).Length > 0, TimeSpan.FromSeconds(20)));
            Assert.Equal("A direct word.", Assert.Single(Steering(agentID)));

            providerRefuses = false;
            svc.RuntimeState.ClearProviderAdmission(steward.StewardID);
            svc.SubAgentRunner.Wake(steward, agent, "Heartbeat.", queueIfBusy: false);
            await Task.Delay(TimeSpan.FromSeconds(3)); // the queue offers its message while this wake runs
            answers.SetResult();

            Assert.True(SpinWait.SpinUntil(() => !File.Exists(JournalPath), TimeSpan.FromSeconds(60)));
            await Task.Delay(TimeSpan.FromSeconds(3));
            string last;
            lock (asked) last = asked[^1];
            int asTrigger = WakesOf(agentID).Count(w => w.Text.Contains("POST-PAGE-THREE"));
            Assert.Equal(1, asTrigger + MidWakeCopies(last, "POST-PAGE-THREE"));
            Assert.Equal(1, MidWakeCopies(last, "A direct word"));
        }

        private string[] CommanderSteering() =>
            ((System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentQueue<string>>)
                typeof(StewardCommanderRunner).GetField("agentSteerQueue", Private)!.GetValue(svc.CommanderRunner)!)
            .TryGetValue(steward.StewardID, out var queued) ? queued.ToArray() : Array.Empty<string>();

        private static int CommanderMidWakeCopies(string request, string message) => System.Text.RegularExpressions.Regex.Matches(request,
            @"(?:MESSAGE FROM A SUB-AGENT|SYSTEM NOTICE) \(mid-wake(?:(?!MESSAGE FROM A SUB-AGENT|SYSTEM NOTICE \()[^""])*" + message).Count;

        private int Asked() { lock (asked) return asked.Count; }

        private string Log() => string.Join("\n", svc.EventLog.ReadTail(steward.StewardID, 40).Select(e => e.Type + ": " + e.Text));

        /// <summary>Starts a Commander wake and stops it inside a model call: its first, or the one after a model response.</summary>
        private string StartCommanderWake(string trigger, bool afterAResponse)
        {
            WireModel();
            callsATool = afterAResponse;
            string wakeID = svc.CommanderRunner.Wake(steward, trigger, queueIfBusy: false)!;
            Assert.NotNull(wakeID);
            Assert.True(SpinWait.SpinUntil(() => Asked() == 1, TimeSpan.FromSeconds(60)), Log());
            if (!afterAResponse) return wakeID;
            var first = answers;
            answers = new(TaskCreationOptions.RunContinuationsAsynchronously);
            first.SetResult();
            Assert.True(SpinWait.SpinUntil(() => Asked() == 2, TimeSpan.FromSeconds(60)), Log());
            return wakeID;
        }

        /// <summary>The model call that is waiting is refused, and the wake ends in a provider backoff.</summary>
        private async Task RefuseTheWaitingCall(string wakeID)
        {
            var waiting = answers;
            answers = new(TaskCreationOptions.RunContinuationsAsynchronously);
            providerRefuses = true;
            waiting.SetResult();
            Assert.True(SpinWait.SpinUntil(() => !svc.CommanderRunner.HasLiveWake(steward.StewardID)
                && svc.EventLog.ReadTail(steward.StewardID, 400).Any(e => e.WakeID == wakeID && e.Type == StewardEventTypes.WakeDeferred),
                TimeSpan.FromSeconds(60)), Log());
            await Task.Delay(TimeSpan.FromSeconds(3)); // its follow-up step, and one of the queue's retries
            Assert.Single(Wakes());
        }

        private void EndTheBackoff()
        {
            providerRefuses = callsATool = false;
            svc.RuntimeState.ClearProviderAdmission(steward.StewardID);
            svc.RuntimeState.CloseCircuit(steward.StewardID);
        }

        private async Task SteerIn(StimulusEnvelope env)
        {
            env.CreatedAt = DateTime.UtcNow.AddMinutes(-10).AddSeconds(-58); // its stated age changes during the backoff
            await svc.StimulusQueue.EnqueueAsync(env, "commander");
            Assert.True(SpinWait.SpinUntil(() => CommanderSteering().Length == 1, TimeSpan.FromSeconds(20)));
        }

        [Fact]
        public async Task AReportSteeredIntoACommanderWakeThatFailedAfterAResponse_IsGivenOnce()
        {
            string failed = StartCommanderWake("Continue.", afterAResponse: true);
            await SteerIn(Envelope("inter-agent", "POST-PAGE-THREE"));
            await RefuseTheWaitingCall(failed);

            Assert.Empty(CommanderSteering());
            Assert.Empty(svc.RuntimeState.ListPendingTriggers(steward.StewardID)); // the queue has the only copy
            int before = Asked();
            EndTheBackoff();
            answers.SetResult();

            Assert.True(SpinWait.SpinUntil(() => !File.Exists(JournalPath), TimeSpan.FromSeconds(60)), Log());
            await Task.Delay(TimeSpan.FromSeconds(5));
            Assert.Collection(Wakes(), w => Assert.Contains("Continue.", w.Text), w => Assert.Contains("POST-PAGE-THREE", w.Text));
            Assert.Empty(svc.RuntimeState.ListPendingTriggers(steward.StewardID));
            lock (asked) Assert.All(asked.Skip(before), request => Assert.Equal(0, CommanderMidWakeCopies(request, "POST-PAGE-THREE")));
        }

        [Fact]
        public async Task AReportSteeredIntoACommanderWakeThatFailedAtItsFirstCall_IsLeftToTheQueue_AndANudgeIsKept()
        {
            string failed = StartCommanderWake("Continue.", afterAResponse: false);
            await SteerIn(Envelope("inter-agent", "POST-PAGE-THREE"));
            Assert.True(svc.CommanderRunner.NudgeActiveWake(steward, "Two agents are idle.")); // nothing else keeps this one
            await RefuseTheWaitingCall(failed);
            Assert.Equal("[watchdog] Two agents are idle.", Assert.Single(CommanderSteering()));

            EndTheBackoff();
            svc.CommanderRunner.Wake(steward, "Heartbeat.", queueIfBusy: false);
            await Task.Delay(TimeSpan.FromSeconds(3)); // the queue offers its message while this wake runs
            answers.SetResult();

            Assert.True(SpinWait.SpinUntil(() => !File.Exists(JournalPath), TimeSpan.FromSeconds(60)), Log());
            await Task.Delay(TimeSpan.FromSeconds(5));
            string[] requests;
            lock (asked) requests = asked.ToArray();
            int asTrigger = Wakes().Count(w => w.Text.Contains("POST-PAGE-THREE"));
            Assert.True(1 == asTrigger + requests.Max(request => CommanderMidWakeCopies(request, "POST-PAGE-THREE")), Log());
            Assert.Equal(1, requests.Max(request => CommanderMidWakeCopies(request, "Two agents are idle")));
        }

        [Fact]
        public async Task AnInboxItemWhoseWakeFailedAfterAResponse_KeepsOneCopy()
        {
            Hold("Finish the held instruction.");
            string failed = StartCommanderWake("Continue.", afterAResponse: true);

            await RefuseTheWaitingCall(failed);

            var kept = Assert.Single(svc.RuntimeState.ListPendingTriggers(steward.StewardID));
            Assert.Equal("Finish the held instruction.", kept.Payload);
            Assert.Null(kept.ClaimedByWakeID);
        }

        [Fact]
        public void ATriggerRefusedAgainAndAgainByABackoff_IsHeldOnce()
        {
            svc.RuntimeState.DeferProviderAdmission(steward.StewardID, "commander", DateTime.UtcNow.AddMinutes(5));
            for (int i = 0; i < 3; i++) Assert.Null(svc.CommanderRunner.Wake(steward, "The approval was given."));
            Assert.Single(svc.RuntimeState.ListPendingTriggers(steward.StewardID));
        }

        [Fact]
        public async Task ATriggerQueuedBehindACommanderWakeThatFailedAtItsFirstCall_StartsOneWake()
        {
            string failed = StartCommanderWake("Continue.", afterAResponse: false);
            Assert.Null(svc.CommanderRunner.Wake(steward, "The approval was given."));
            await RefuseTheWaitingCall(failed);

            EndTheBackoff();
            answers.SetResult();
            Assert.NotNull(svc.CommanderRunner.Wake(steward, "Periodic keepalive: go on.", queueIfBusy: false));

            Assert.True(SpinWait.SpinUntil(() => !svc.CommanderRunner.HasLiveWake(steward.StewardID), TimeSpan.FromSeconds(60)), Log());
            await Task.Delay(TimeSpan.FromSeconds(5));
            Assert.Collection(Wakes(), w => Assert.Contains("Continue.", w.Text), w => Assert.Contains("approval was given", w.Text));
        }

        // Between giving back its lease and its place, an ending wake tells the stimulus queue. It is held there while
        // another caller starts the next wake.
        [Fact]
        public void TheNextWakeKeepsThePlace_WhenTheOneBeforeItEndsLast()
        {
            string place = StewardWakeAdmission.Key(steward.StewardID, StewardWakeAdmission.CommanderAgentID);
            StartCommanderWake("Continue.", afterAResponse: false);
            object claims = typeof(StimulusQueue).GetField("ClaimGate", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            lock (claims)
            {
                answers.SetResult();
                Assert.True(SpinWait.SpinUntil(() => svc.RuntimeState.Get(steward.StewardID).ActiveWakeLease == null, TimeSpan.FromSeconds(60)), Log());
                answers = new(TaskCreationOptions.RunContinuationsAsynchronously); // the next wake stays in its first call
                Assert.NotNull(svc.CommanderRunner.Wake(steward, "The next one.", queueIfBusy: false));
            }

            Assert.False(SpinWait.SpinUntil(() => !svc.WakeAdmission.Describe().LiveKeys.Contains(place), TimeSpan.FromSeconds(3)), Log());
        }

        [Fact]
        public void HisMessageRaisesTheWaitingCall_AndTheNextTurnLowersIt()
        {
            StartCommanderWake("Continue.", afterAResponse: false);
            svc.Settings.Update(steward.StewardID, s => s.InstantRepliesEnabled = false);
            Set(nameof(DemiurgeService.FrontDesk), new StewardFrontDesk(svc));
            object queue = typeof(LlmService).GetField("sharedAIRouterFairUse", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            var raised = (HashSet<string>)queue.GetType().GetField("raisedSessions", Private)!.GetValue(queue)!;
            string session = "demiurge-commander-" + steward.StewardID;
            try
            {
                Assert.False(raised.Contains(session));
                Assert.True(svc.MessageStewardWithReceipt(steward.StewardID, "How far are you?").Accepted);
                Assert.True(raised.Contains(session));

                callsATool = true;
                var first = answers;
                answers = new(TaskCreationOptions.RunContinuationsAsynchronously);
                first.SetResult();
                Assert.True(SpinWait.SpinUntil(() => Asked() == 2, TimeSpan.FromSeconds(60)), Log());
                lock (asked) Assert.Contains("How far are you?", asked[1]);
                Assert.False(raised.Contains(session)); // while that call still waits
            }
            finally
            {
                LlmService.AIRouterLowerSession(session);
                LlmService.AIRouterReleaseInteractiveReserve($"demiurge-chat:{steward.StewardID}");
            }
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
