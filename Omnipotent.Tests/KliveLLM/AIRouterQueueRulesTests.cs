using Newtonsoft.Json;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.KliveLLM.Telemetry;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>
    /// What may run beside what in the AIRouter queue, and when a waiting call is looked at again. Each rule has a
    /// switch, and the tests pin both sides of it. The clock is the test's own and nothing reaches a network.
    /// </summary>
    public class AIRouterQueueRulesTests
    {
        private static readonly DateTime T0 = new(2026, 12, 24, 2, 0, 0, DateTimeKind.Utc);

        private readonly LimiterClock clock = new(T0);

        private static AIRouterWorkTicket Agent(string key) => new(key, AIRouterWorkClass.Agent, AIRouterSlotIntent.Turn);
        private static AIRouterWorkTicket OneShot(string key) => new(key, AIRouterWorkClass.OneShot, AIRouterSlotIntent.Turn);
        private static AIRouterWorkTicket Background(string key) => new(key, AIRouterWorkClass.Background, AIRouterSlotIntent.Turn);

        /// <summary>A limiter that schedules: lifetime 120 s, warm calls 52.5 s, cold calls 90 s, room for four warm conversations.</summary>
        private AIRouterFairUseLimiter Limiter()
        {
            var meter = new PrefixSurvivalMeter();
            for (int i = 0; i < PrefixSurvivalMeter.MinSamplesToSchedule; i++)
                meter.RecordOutcome($"earlier-{i}", null, 50_000, 0, wasResident: false, outsideCohort: false, TimeSpan.Zero, T0);
            var limiter = new AIRouterFairUseLimiter(3, 240, 10_000_000, clock.Now, clock.DelayAsync, meter);
            limiter.SetMode(AIRouterSchedulerMode.Enforce);
            return limiter;
        }

        private static Task<AIRouterFairUseLease> AtOnce(AIRouterFairUseLimiter limiter, AIRouterWorkTicket ticket)
            => limiter.AcquireAsync(1_000, ticket).WaitAsync(TimeSpan.FromSeconds(10));

        // ── a permit each, and the cold permit back when the prompt has been read ──

        [Fact]
        public async Task AOneShot_RunsBesideALongBackgroundCall_OnceThatCallsPromptIsRead()
        {
            var limiter = Limiter();
            var reading = await AtOnce(limiter, Background("reading"));
            reading.AnswerIsBuffered();
            var caption = clock.Enqueue(limiter, 1_000, OneShot("caption"));
            var second = clock.Enqueue(limiter, 1_000, OneShot("second"));

            Assert.Empty(clock.Settle());
            clock.Advance(TimeSpan.FromSeconds(58));
            Assert.Empty(clock.Settle()); // one cold prefill at a time
            clock.Advance(TimeSpan.FromSeconds(2));
            Assert.Same(caption, Assert.Single(clock.Settle())); // 60 s at the most, though cold calls take 90 s
            Assert.Equal(2, limiter.Describe().InFlight);

            (await caption.Lease).PrefillIsOver();
            Assert.Empty(clock.Settle()); // one one-shot at a time
            (await caption.Lease).Dispose();
            Assert.Same(second, Assert.Single(clock.Settle()));
            (await second.Lease).Dispose();
            reading.Dispose();
            Assert.Equal(0, limiter.Describe().InFlight);
        }

        [Fact]
        public async Task WithTheSwitchOff_TheOneShotWaitsForTheWholeBackgroundCall()
        {
            var limiter = Limiter();
            limiter.SetSeparatePermits(false);
            var reading = await AtOnce(limiter, Background("reading"));
            reading.AnswerIsBuffered();
            var caption = clock.Enqueue(limiter, 1_000, OneShot("caption"));
            var commander = clock.Enqueue(limiter, 1_000, Agent("new-commander"));

            clock.Advance(TimeSpan.FromMinutes(10));
            reading.PrefillIsOver();
            Assert.Empty(clock.Settle());
            reading.Dispose();
            Assert.Same(commander, Assert.Single(clock.Settle()));
            (await commander.Lease).Dispose();
        }

        [Fact]
        public async Task ANewConversation_StartsAtTheFirstOutputOfABackgroundCall()
        {
            var limiter = Limiter();
            var reading = await AtOnce(limiter, Background("reading"));
            var commander = clock.Enqueue(limiter, 1_000, Agent("new-commander"));
            clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Empty(clock.Settle()); // a stream says itself when its prompt is read, however long that takes

            reading.PrefillIsOver();
            Assert.Same(commander, Assert.Single(clock.Settle()));
            (await commander.Lease).Dispose();
            reading.Dispose();
        }

        [Fact]
        public async Task TheColdPermit_ComesBackOnlyOnce()
        {
            var limiter = Limiter();
            var first = await AtOnce(limiter, Agent("first"));
            first.AnswerIsBuffered();
            first.PrefillIsOver();
            first.PrefillIsOver();
            var second = await AtOnce(limiter, Agent("second")); // holds the permit now
            clock.Advance(TimeSpan.FromSeconds(61));             // the first call's timer ends as well
            first.Dispose();
            clock.Advance(TimeSpan.FromSeconds(3));              // and the slot kept for it is free again

            var third = clock.Enqueue(limiter, 1_000, Agent("third"));
            Assert.Empty(clock.Settle());
            second.PrefillIsOver();
            Assert.Same(third, Assert.Single(clock.Settle()));
            second.Dispose();
            (await third.Lease).Dispose();
        }

        [Fact]
        public async Task TheSecondSlackCall_NeverTakesTheLastFreeSlot()
        {
            var limiter = Limiter();
            var reading = await AtOnce(limiter, Background("reading"));
            reading.PrefillIsOver();
            var turn = await AtOnce(limiter, Agent("agent"));
            turn.PrefillIsOver();

            var caption = clock.Enqueue(limiter, 1_000, OneShot("caption"));
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Empty(clock.Settle());
            var other = await AtOnce(limiter, Agent("other-agent")); // the slot was left for work like this
            other.Dispose();
            turn.Dispose();
            clock.Advance(TimeSpan.FromMinutes(1)); // nobody is about to come back
            Assert.Same(caption, Assert.Single(clock.Settle()));
            (await caption.Lease).Dispose();
            reading.Dispose();
        }

        [Fact]
        public async Task TheSlotKeptForKlives_IsNotTheFreeSlotASecondSlackCallLeaves()
        {
            var limiter = Limiter();
            limiter.EngageInteractiveReserve("talk", TimeSpan.FromHours(1));
            var reading = await AtOnce(limiter, Background("reading"));
            reading.PrefillIsOver();
            var caption = clock.Enqueue(limiter, 1_000, OneShot("caption"));
            Assert.Empty(clock.Settle());
            var klives = await AtOnce(limiter, new("kliveagent-1", AIRouterWorkClass.Interactive, AIRouterSlotIntent.Turn));
            klives.Dispose();

            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Empty(clock.Settle());
            limiter.ReleaseInteractiveReserve("talk");
            Assert.Same(caption, Assert.Single(clock.Settle()));
            (await caption.Lease).Dispose();
            reading.Dispose();
        }

        [Theory]
        [InlineData(10, true)]   // the provider still has the prefix: nothing to prefill
        [InlineData(130, false)] // it does not: a cold prefill like any other
        public async Task AContinuationWithoutASeat_TakesTheColdPermitOnlyWhenItsPrefixIsOld(int gapSeconds, bool runsBeside)
        {
            var limiter = Limiter();
            for (int i = 0; i < 4; i++)
            {
                var turn = await AtOnce(limiter, Agent($"agent-{i}"));
                turn.Dispose();
                clock.Advance(TimeSpan.FromSeconds(3));
            }
            clock.Advance(TimeSpan.FromSeconds(60)); // every seat is taken, and nobody is about to come back
            (await AtOnce(limiter, Background("reading"))).Dispose();
            Assert.Equal(4, limiter.Describe().Residents);

            clock.Advance(TimeSpan.FromSeconds(gapSeconds));
            var next = await AtOnce(limiter, Background("reading"));
            var caption = clock.Enqueue(limiter, 1_000, OneShot("caption"));
            if (runsBeside) { Assert.Same(caption, Assert.Single(clock.Settle())); (await caption.Lease).Dispose(); }
            else Assert.Empty(clock.Settle());
            next.Dispose();
        }

        // ── short questions ──

        private static AIRouterWorkTicket Question(string key, long tokens = 350) => OneShot(key) with { PromptTokens = tokens };

        /// <summary>Two conversations hold two of the three slots.</summary>
        private async Task<List<AIRouterFairUseLease>> BusyAgents(AIRouterFairUseLimiter limiter)
        {
            var turns = new List<AIRouterFairUseLease> { await AtOnce(limiter, Agent("agent-1")) };
            turns[0].PrefillIsOver();
            turns.Add(await AtOnce(limiter, Agent("agent-2")));
            return turns; // the second is still reading its prompt, so it holds the cold permit
        }

        [Theory]
        [InlineData(350, true, true)]
        [InlineData(3_999, true, true)]
        [InlineData(4_000, true, false)]  // not small
        [InlineData(350, false, false)]   // switched off
        public async Task AShortQuestion_RunsBesideAColdPrefill_AfterAMinute(long tokens, bool on, bool runs)
        {
            var limiter = Limiter();
            limiter.SetShortQuestionsCatchUp(on);
            var turns = await BusyAgents(limiter);
            var question = clock.Enqueue(limiter, 1_000, Question("triage", tokens));
            clock.Advance(TimeSpan.FromSeconds(59));
            Assert.Empty(clock.Settle());
            clock.Advance(TimeSpan.FromSeconds(1));
            if (runs) { Assert.Same(question, Assert.Single(clock.Settle())); (await question.Lease).Dispose(); }
            else Assert.Empty(clock.Settle());
            turns.ForEach(t => t.Dispose());
        }

        [Fact]
        public async Task AnOverdueShortQuestion_StaysOutOfTheSlotKeptForKlives()
        {
            var limiter = Limiter();
            limiter.EngageInteractiveReserve("talk", TimeSpan.FromHours(1));
            var turns = await BusyAgents(limiter);
            var question = clock.Enqueue(limiter, 1_000, Question("triage"));
            clock.Advance(TimeSpan.FromMinutes(10));
            Assert.Empty(clock.Settle());
            var klives = await AtOnce(limiter, new("kliveagent-1", AIRouterWorkClass.Interactive, AIRouterSlotIntent.Turn));
            klives.Dispose();
            clock.Advance(TimeSpan.FromSeconds(3));
            Assert.Empty(clock.Settle());

            limiter.ReleaseInteractiveReserve("talk");
            Assert.Same(question, Assert.Single(clock.Settle()));
            (await question.Lease).Dispose();
            turns.ForEach(t => t.Dispose());
        }

        [Fact]
        public async Task OverdueShortQuestions_GoOneAtATime_AndAheadOfAgentsWhosePrefixHasTime()
        {
            var limiter = Limiter();
            var turns = await BusyAgents(limiter);
            var third = await AtOnce(limiter, new("audio", AIRouterWorkClass.Audio, AIRouterSlotIntent.Turn));
            var question = clock.Enqueue(limiter, 1_000, Question("triage-1"));
            var next = clock.Enqueue(limiter, 1_000, Question("triage-2"));
            clock.Advance(TimeSpan.FromSeconds(70));
            turns[1].PrefillIsOver();
            var agent = clock.Enqueue(limiter, 1_000, Agent("agent-3"));
            Assert.Empty(clock.Settle());

            third.Dispose();
            Assert.Same(question, Assert.Single(clock.Settle()));
            turns[0].Dispose();
            turns[1].Dispose();
            clock.Advance(TimeSpan.FromSeconds(3));
            (await question.Lease).PrefillIsOver();
            Assert.Same(agent, Assert.Single(clock.Settle())); // the second question waits for the first
            (await question.Lease).Dispose();
            Assert.Same(next, Assert.Single(clock.Settle()));
            (await next.Lease).Dispose();
            (await agent.Lease).Dispose();
        }

        [Fact]
        public void PicturesAndDigestRebuilds_AreNeverShortQuestions()
        {
            static HFWrapper.HFLLMInferenceRequest Asks(object content)
                => new() { messages = new[] { new HFWrapper.HFMessage { role = "user", content = content } } };

            Assert.Equal((long?)20, LlmService.ShortQuestionEstimate(Asks("Is this relevant?"), "demiurge-stimulus-triage-1#e", 20));
            Assert.Null(LlmService.ShortQuestionEstimate(Asks("Sum this up"), "demiurge-digest-rebuild-1#e", 20));
            var picture = new List<object> { new HFWrapper.HFTextPart { text = "Write a caption" }, new HFWrapper.HFImagePart() };
            Assert.Null(LlmService.ShortQuestionEstimate(Asks(picture), "caption#e", 20));
        }

        // ── a held slot is offered again when its hold ends ──

        /// <summary>Every slot is taken, a newcomer has begun its 5 s sleep, and then one conversation finishes a turn: its
        /// slot is held for it for 2.5 s. Nothing below makes the newcomer look by itself.</summary>
        private async Task<(AIRouterFairUseLimiter Limiter, Task<AIRouterFairUseLease> Newcomer, List<AIRouterFairUseLease> Busy)>
            HeldWhileANewcomerSleeps(bool reoffer)
        {
            var limiter = Limiter();
            limiter.SetReofferHeldSlots(reoffer);
            var turns = new List<AIRouterFairUseLease>();
            for (int i = 1; i <= 3; i++)
            {
                turns.Add(await AtOnce(limiter, Agent($"agent-{i}")));
                turns[^1].PrefillIsOver();
            }
            var newcomer = limiter.AcquireAsync(1_000, Agent("newcomer"));
            clock.Advance(TimeSpan.FromSeconds(1));
            turns[0].Dispose();
            turns.RemoveAt(0);
            Assert.Equal(1, limiter.Describe().Waiting);
            return (limiter, newcomer, turns);
        }

        [Theory]
        [InlineData(true, 0)]
        [InlineData(false, 1)] // only its own sleep, still 1.5 s long, would let it in
        public async Task AHeldSlot_IsOfferedTheMomentItsHoldEnds(bool reoffer, int stillWaiting)
        {
            var (limiter, newcomer, busy) = await HeldWhileANewcomerSleeps(reoffer);
            clock.Advance(TimeSpan.FromSeconds(2.4));
            Assert.Equal(1, limiter.Describe().Waiting);
            clock.Advance(TimeSpan.FromSeconds(0.2));
            Assert.Equal(stillWaiting, limiter.Describe().Waiting);

            clock.Advance(TimeSpan.FromSeconds(5));
            var lease = await newcomer.WaitAsync(TimeSpan.FromSeconds(10));
            if (reoffer) Assert.InRange(lease.QueueDurationMs, 3_500, 3_600);
            else Assert.True(lease.QueueDurationMs >= 5_000, $"{lease.QueueDurationMs} ms");
            lease.Dispose();
            busy.ForEach(b => b.Dispose());
        }

        [Fact]
        public async Task AConversationBackWithinItsHold_StillGetsItsSlot()
        {
            var (limiter, newcomer, busy) = await HeldWhileANewcomerSleeps(reoffer: true);
            clock.Advance(TimeSpan.FromSeconds(1));
            var back = await AtOnce(limiter, Agent("agent-1"));
            Assert.Equal(0, back.QueueDurationMs);
            clock.Advance(TimeSpan.FromSeconds(2)); // the timer of the hold it used ends: nothing is free
            Assert.False(newcomer.IsCompleted);
            Assert.Equal(1, limiter.Describe().Waiting);

            back.Dispose();
            clock.Advance(TimeSpan.FromSeconds(3));
            (await newcomer.WaitAsync(TimeSpan.FromSeconds(10))).Dispose();
            busy.ForEach(b => b.Dispose());
        }

        // ── why a call was parked, and for how long ──

        [Fact]
        public async Task TheLease_SaysWhatTheCallWaitedFor()
        {
            var limiter = Limiter();
            var turns = await BusyAgents(limiter);
            var audio = await AtOnce(limiter, new("audio", AIRouterWorkClass.Audio, AIRouterSlotIntent.Turn));
            Assert.Null(audio.ParkedMs); // it never waited
            var newcomer = clock.Enqueue(limiter, 1_000, Agent("newcomer"));
            clock.Advance(TimeSpan.FromSeconds(10));
            audio.Dispose();                         // a slot is free, but another cold prompt is being read
            clock.Advance(TimeSpan.FromSeconds(20));
            turns[1].PrefillIsOver();

            Assert.Same(newcomer, Assert.Single(clock.Settle()));
            var lease = await newcomer.Lease;
            Assert.Equal(new[] { ("cold-stagger", 20_000L), ("slots-full", 10_000L) },
                lease.ParkedMs!.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, p.Value)));
            Assert.Equal(30_000, lease.QueueDurationMs);
            lease.Dispose();
            turns.ForEach(t => t.Dispose());
        }

        [Fact]
        public void TheCallsTrace_KeepsItWithTheAttemptItBelongsTo()
        {
            var trace = new LlmCallTrace(1, LlmConsumerCatalog.Callers.DemiurgeUtility, "tool");
            trace.NoteParked(new Dictionary<string, long> { ["cohort-full"] = 90_000 });
            trace.NoteAttempt(LlmOutcome.Unavailable, 503, 90_000, 100);
            trace.NoteParked(null);
            trace.NoteAttempt(LlmOutcome.Ok, 200, 0, 900);

            var attempts = trace.Finish(LlmOutcome.Ok, null).AttemptLog!;
            Assert.Equal(90_000, attempts[0].ParkedMs!["cohort-full"]);
            string stored = JsonConvert.SerializeObject(attempts);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(stored, "ParkedMs")); // nothing where nothing was parked
            Assert.Equal(90_000, JsonConvert.DeserializeObject<List<LlmAttempt>>(stored)![0].ParkedMs!["cohort-full"]);
        }

        // ── the cache lifetime, judged by gap band ──

        /// <summary>600 continuations of one conversation, 20, 50 and 100 s apart in turn, on a provider that keeps a
        /// prefix this long; one in 32 misses whatever its age.</summary>
        private static PrefixSurvivalMeter Watched(int keptSeconds)
        {
            var meter = new PrefixSurvivalMeter();
            int[] gaps = { 20, 50, 100 };
            for (int i = 0; i < 600; i++)
            {
                int gap = gaps[i % 3];
                bool hit = gap <= keptSeconds && i % 32 != 31;
                meter.RecordOutcome("commander", TimeSpan.FromSeconds(gap), 50_000, hit ? 49_900 : 0, wasResident: true,
                    outsideCohort: false, TimeSpan.FromSeconds(5), T0.AddSeconds(i * 5));
            }
            return meter;
        }

        [Fact]
        public void MissesOfEveryAge_DoNotShortenTheLifetimeTheQueueSchedulesOn()
        {
            var meter = Watched(keptSeconds: 300);
            Assert.Equal(TimeSpan.FromSeconds(120), meter.BandLifetime()); // its cap, though the provider keeps longer
            Assert.Equal(TimeSpan.FromSeconds(120), meter.VerifiedLifetime());
            // Prompt assembly goes by this one, so it must read as it always did.
            Assert.Equal(PrefixSurvivalMeter.MinLifetime, meter.EffectiveLifetime());
        }

        [Theory]
        [InlineData(60, 60)] // 100 s apart: gone
        [InlineData(10, 45)] // gone at once: the shortest there is
        public void ABandThatReallyMisses_ShortensIt(int keptSeconds, int lifetimeSeconds)
        {
            var meter = Watched(keptSeconds);
            Assert.Equal(TimeSpan.FromSeconds(lifetimeSeconds), meter.BandLifetime());
            Assert.Equal(TimeSpan.FromSeconds(lifetimeSeconds), meter.VerifiedLifetime());
        }

        [Fact]
        public void SixResidentMissesInARow_HalveIt_LikeBefore()
        {
            var meter = Watched(keptSeconds: 300);
            for (int i = 0; i < 6; i++)
                meter.RecordOutcome("commander", TimeSpan.FromSeconds(20), 50_000, 0, wasResident: true,
                    outsideCohort: false, TimeSpan.FromSeconds(5), T0.AddSeconds(3_000 + i));
            Assert.Equal(TimeSpan.FromSeconds(60), meter.BandLifetime());
        }

        [Fact]
        public void TheBudgetForLiveConversations_FollowsTheSwitch()
        {
            var limiter = new AIRouterFairUseLimiter(3, 240, 10_000_000, clock.Now, clock.DelayAsync, Watched(keptSeconds: 300));
            int byBand = limiter.ConversationBudget();
            Assert.Equal(120, limiter.Describe().EffectiveLifetimeSeconds);
            limiter.SetLifetimeByBand(false);
            Assert.Equal(45, limiter.Describe().EffectiveLifetimeSeconds);
            Assert.True(limiter.ConversationBudget() < byBand, $"{limiter.ConversationBudget()} against {byBand}");
        }
    }
}
