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
            limiter.SetShortQuestionsCatchUp(true); // off unless asked for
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
            limiter.SetNewcomersUseIdleSlots(false); // or it would have gone ahead of the commander after three minutes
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
            (await AtOnce(limiter, Agent("other-agent"))).Dispose();
            clock.Advance(TimeSpan.FromMinutes(1));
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
        public async Task WhileASlotIsKeptForKlives_SlackCallsShareOnePermit_AsBefore()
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
            Assert.Empty(clock.Settle()); // that call's prompt was read under the old rule, so it keeps the cold permit
            reading.Dispose();
            Assert.Same(caption, Assert.Single(clock.Settle()));
            (await caption.Lease).Dispose();

            // From then on the two have a permit each again.
            var later = await AtOnce(limiter, Background("later-reading"));
            later.PrefillIsOver();
            var beside = clock.Enqueue(limiter, 1_000, OneShot("later-caption"));
            Assert.Same(beside, Assert.Single(clock.Settle()));
            (await beside.Lease).Dispose();
            later.Dispose();
            Assert.Equal(0, limiter.Describe().InFlight);
        }

        /// <summary>One agent is reading its prompt and one slot is free for others. He may talk for hours, and with new
        /// conversations in the idle slots a question would find none for as long.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task WhileASlotIsKeptForKlives_AShortQuestionCatchesUp_OnlyIfNewcomersFillTheSlots(bool on)
        {
            var limiter = Limiter();
            limiter.SetNewcomersUseIdleSlots(on);
            var agent = await AtOnce(limiter, Agent("agent-1"));
            limiter.EngageInteractiveReserve("talk", TimeSpan.FromMinutes(5));
            var question = clock.Enqueue(limiter, 1_000, Question("triage"));
            clock.Advance(TimeSpan.FromSeconds(59));
            Assert.Empty(clock.Settle());
            clock.Advance(TimeSpan.FromMinutes(3));
            if (!on)
            {
                Assert.Empty(clock.Settle());
                clock.Advance(TimeSpan.FromMinutes(2)); // the talk is over without anyone saying so
            }
            Assert.Same(question, Assert.Single(clock.Settle()));
            (await question.Lease).Dispose();
            agent.Dispose();
        }

        [Theory]
        [InlineData(10, true, true)]    // the provider still has the prefix: nothing to prefill
        [InlineData(130, true, false)]  // it does not: a cold prefill like any other
        [InlineData(10, false, false)]  // the first try was refused, so its prompt was never read
        public async Task AContinuationWithoutASeat_TakesTheColdPermit_UnlessItsPrefixWasReadJustNow(int gapSeconds, bool answered, bool runsBeside)
        {
            var limiter = Limiter();
            for (int i = 0; i < 4; i++)
            {
                var turn = await AtOnce(limiter, Agent($"agent-{i}"));
                turn.Dispose();
                clock.Advance(TimeSpan.FromSeconds(3));
            }
            clock.Advance(TimeSpan.FromSeconds(60)); // every seat is taken, and nobody is about to come back
            var first = await AtOnce(limiter, Background("reading"));
            if (answered) first.ReportCacheOutcome(50_000, 0);
            first.Dispose();
            Assert.Equal(4, limiter.Describe().Residents);

            clock.Advance(TimeSpan.FromSeconds(gapSeconds));
            var next = await AtOnce(limiter, Background("reading"));
            var caption = clock.Enqueue(limiter, 1_000, OneShot("caption"));
            if (runsBeside) { Assert.Same(caption, Assert.Single(clock.Settle())); (await caption.Lease).Dispose(); }
            else Assert.Empty(clock.Settle());
            next.Dispose();
        }

        [Fact]
        public async Task ARetriedOneShot_TakesTheColdPermitAgain()
        {
            var limiter = Limiter();
            (await AtOnce(limiter, OneShot("caption"))).Dispose(); // refused: no usage came back
            clock.Advance(TimeSpan.FromSeconds(5));
            var retry = await AtOnce(limiter, new("caption", AIRouterWorkClass.OneShot, AIRouterSlotIntent.Retry));
            Assert.True(retry.HoldsColdPermit);
            retry.Dispose();
        }

        [Fact]
        public async Task ShortQuestionsBefore_DoNotShortenTheTimeALargeBufferedPromptIsGiven()
        {
            var limiter = Limiter();
            for (int i = 0; i < 10; i++)
            {
                var question = await AtOnce(limiter, OneShot($"question-{i}"));
                clock.Advance(TimeSpan.FromSeconds(4));
                question.ReportCacheOutcome(350, 0);
                question.Dispose();
            }
            var reading = await AtOnce(limiter, Background("reading"));
            reading.AnswerIsBuffered();
            var caption = clock.Enqueue(limiter, 1_000, OneShot("caption"));
            clock.Advance(TimeSpan.FromSeconds(58));
            Assert.Empty(clock.Settle());
            clock.Advance(TimeSpan.FromSeconds(2));
            Assert.Same(caption, Assert.Single(clock.Settle()));
            (await caption.Lease).Dispose();
            reading.Dispose();
        }

        [Fact]
        public async Task ANewConversation_BesideACallThatOnlyFinishedReading_LeavesASlotForWarmTurns()
        {
            var limiter = Limiter();
            var agent = await AtOnce(limiter, Agent("agent"));
            agent.Dispose();
            agent = await AtOnce(limiter, Agent("agent")); // a warm turn
            var reading = await AtOnce(limiter, new("reading", AIRouterWorkClass.Burst, AIRouterSlotIntent.Turn));
            reading.PrefillIsOver();
            var newcomer = clock.Enqueue(limiter, 1_000, Agent("newcomer"));
            clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Empty(clock.Settle()); // the third slot is the last one, as it was when the permit was kept to the end
            reading.Dispose();
            clock.Advance(TimeSpan.FromSeconds(3));
            Assert.Same(newcomer, Assert.Single(clock.Settle())); // beside the warm turn alone it may have the last one
            (await newcomer.Lease).Dispose();
            agent.Dispose();
        }

        // ── a new conversation and idle slots ──

        /// <summary>A limiter that believes it has room for one warm conversation: one prefix in sixteen is lost, whatever its
        /// age, so the lifetime is at its floor, and turns take a minute.</summary>
        private AIRouterFairUseLimiter Crowded() => Crowded(out _);

        private AIRouterFairUseLimiter Crowded(out PrefixSurvivalMeter survival)
        {
            var meter = new PrefixSurvivalMeter();
            survival = meter;
            for (int i = 0; i < 8 * PrefixSurvivalMeter.MinSamplesToSchedule; i++) Pair(meter, $"earlier-{i}", TimeSpan.FromSeconds(20), kept: i % 16 != 5, T0);
            var limiter = new AIRouterFairUseLimiter(3, 240, 10_000_000, clock.Now, clock.DelayAsync, meter);
            limiter.SetMode(AIRouterSchedulerMode.Enforce);
            return limiter;
        }

        /// <summary>A conversation's first prompt, and its next after <paramref name="gap"/>.</summary>
        private static void Pair(PrefixSurvivalMeter meter, string key, TimeSpan gap, bool kept, DateTime at)
        {
            meter.RecordOutcome(key, null, 50_000, 0, wasResident: false, outsideCohort: false, TimeSpan.FromSeconds(60), at);
            meter.RecordOutcome(key, gap, 50_000, kept ? 50_000 : 0, wasResident: true, outsideCohort: false, TimeSpan.FromSeconds(60), at);
        }

        /// <summary>More conversations at once are only worth it while what they sent is kept: read from nothing again and
        /// again, their prompts cost more than the idle slots, and got the key suspended once.</summary>
        [Fact]
        public async Task WhileTheProviderForgets_ANewConversationWaitsForItsSeatAgain()
        {
            var limiter = Crowded(out var meter);
            Assert.True(limiter.FillsIdleSlots);
            for (int i = 0; i < 6; i++) Pair(meter, $"lost-{i}", TimeSpan.FromSeconds(70), kept: false, clock.UtcNow);
            Assert.False(limiter.FillsIdleSlots);
            Assert.InRange(limiter.ConversationBudget(), 1, 2);

            var first = await AtOnce(limiter, Agent("first"));
            first.PrefillIsOver();
            var second = clock.Enqueue(limiter, 1_000, Agent("second"));
            Assert.Empty(clock.Settle());
            first.Dispose();
            clock.Advance(TimeSpan.FromMinutes(2));
            clock.Settle();
            (await second.Lease).Dispose();

            // Trusted again only a while after the last time: until then short pauses alone are tried, and those say little.
            for (int i = 0; i < 100; i++) Pair(meter, $"kept-{i}", TimeSpan.FromSeconds(20), kept: true, clock.UtcNow);
            Assert.False(limiter.FillsIdleSlots);
            clock.Advance(PrefixSurvivalMeter.ForgottenFor);
            Pair(meter, "kept-last", TimeSpan.FromSeconds(20), kept: true, clock.UtcNow);
            Assert.True(limiter.FillsIdleSlots);
            limiter.SetNewcomersUseIdleSlots(false);
            Assert.False(limiter.FillsIdleSlots);
        }

        /// <summary>After half an hour a prefix may be gone or not. Neither says that one in use is lost.</summary>
        [Fact]
        public void WhatIsLostAfterAVeryLongPause_SaysNothingOfTheLifetime()
        {
            Crowded(out var meter);
            TimeSpan lifetime = meter.EffectiveLifetime(), band = meter.BandLifetime();
            for (int i = 0; i < 40; i++) Pair(meter, $"late-{i}", TimeSpan.FromMinutes(30), kept: false, T0);
            Assert.True(meter.KeepsPrefixes);
            Assert.Equal((lifetime, band), (meter.EffectiveLifetime(), meter.BandLifetime()));
        }

        /// <summary>A council is asked for in the middle of a Steward's turn, which stands still until it has its seats.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACouncilSeat_TakesOneOfTwoIdleSlots_LikeANewConversation(bool on)
        {
            var limiter = Crowded();
            limiter.SetNewcomersUseIdleSlots(on);
            var agent = await AtOnce(limiter, Agent("agent"));
            agent.PrefillIsOver();
            var seat = clock.Enqueue(limiter, 1_000, new AIRouterWorkTicket("council", AIRouterWorkClass.Burst, AIRouterSlotIntent.Turn));
            Assert.Equal(on ? 1 : 0, clock.Settle().Count);
            agent.Dispose();
            clock.Advance(TimeSpan.FromMinutes(5));
            clock.Settle();
            (await seat.Lease).Dispose();
        }

        /// <summary>With three slots always full of agents, a background reading waited for as long as they had work.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ABackgroundCall_GetsItsTurn_AlsoWhenTheAgentsNeverPause(bool on)
        {
            var limiter = Limiter();
            var agents = new List<(string Key, AIRouterFairUseLease Lease)>();
            foreach (string key in new[] { "a", "b", "c" })
            {
                var request = clock.Enqueue(limiter, 1_000, Agent(key));
                if (clock.Settle().Count == 0) { clock.Advance(TimeSpan.FromSeconds(95)); clock.Settle(); } // the last slot
                var lease = await request.Lease.WaitAsync(TimeSpan.FromSeconds(10));
                lease.PrefillIsOver();
                agents.Add((key, lease));
            }
            limiter.SetNewcomersUseIdleSlots(on);
            var waiting = agents.Select(a => (a.Key, Request: clock.Enqueue(limiter, 1_000, Agent(a.Key)))).ToList(); // the next turn of each is there at once
            var reading = clock.Enqueue(limiter, 1_000, Background("reading"));
            DateTime asked = clock.UtcNow;
            DateTime? began = null;
            for (int turn = 0; turn < 40 && began == null; turn++)
            {
                clock.Advance(TimeSpan.FromSeconds(10));
                agents[0].Lease.Dispose();
                agents.RemoveAt(0);
                foreach (var granted in clock.Settle())
                {
                    var lease = await granted.Lease;
                    lease.PrefillIsOver();
                    if (granted == reading) { began = clock.UtcNow; lease.Dispose(); continue; }
                    string key = waiting.Single(w => w.Request == granted).Key;
                    waiting.RemoveAll(w => w.Request == granted);
                    agents.Add((key, lease));
                    waiting.Add((key, clock.Enqueue(limiter, 1_000, Agent(key))));
                }
            }
            if (on) Assert.InRange(began!.Value - asked, AIRouterResidencyScheduler.SlackPatience, AIRouterResidencyScheduler.SlackPatience + TimeSpan.FromMinutes(1));
            else Assert.Null(began);
        }

        /// <summary>One in twenty prefixes is lost by chance on a good day. That is not a provider that forgets.</summary>
        [Fact]
        public void PrefixesLostByChance_AreNotTakenForAProviderThatForgets()
        {
            var meter = new PrefixSurvivalMeter();
            var chance = new Random(7);
            int forgetting = 0;
            const int turns = 5_000;
            for (int i = 0; i < turns; i++)
            {
                Pair(meter, $"p{i}", TimeSpan.FromSeconds(20), kept: chance.NextDouble() >= 0.05, T0.AddSeconds(i * 36));
                if (!meter.KeepsPrefixes) forgetting++;
            }
            Assert.InRange(forgetting, 0, turns / 10);
        }

        /// <summary>Speech for background work goes ahead after 90 seconds, also of a slot kept for a returning conversation.
        /// A background answer that is still being written does not change that.</summary>
        [Fact]
        public async Task SpeechPastItsLimit_TakesAKeptSlot_BesideABackgroundCall()
        {
            var limiter = Limiter();
            (await AtOnce(limiter, Agent("second"))).Dispose(); // a returning conversation may take the last slot
            clock.Advance(TimeSpan.FromSeconds(61));
            var reading = await AtOnce(limiter, Background("reading"));
            reading.PrefillIsOver();
            var first = await AtOnce(limiter, Agent("first"));
            first.PrefillIsOver();
            var second = await AtOnce(limiter, Agent("second"));
            second.PrefillIsOver();
            var speech = clock.Enqueue(limiter, 1, new("speech", AIRouterWorkClass.Background, AIRouterSlotIntent.Turn) { NoPrefix = true, ParkCeiling = TimeSpan.FromSeconds(90) });
            clock.Advance(TimeSpan.FromSeconds(91));
            Assert.Empty(clock.Settle());
            second.Dispose(); // and its slot is kept for its next turn
            Assert.Same(speech, Assert.Single(clock.Settle()));
            (await speech.Lease).Dispose();
            first.Dispose();
            reading.Dispose();
            Assert.Equal(0, limiter.Describe().InFlight);
        }

        /// <summary>The next turn of a background conversation waits for no seat. With an answer of minutes in every slot
        /// Klives would wait for all of that.</summary>
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task BackgroundConversations_LeaveASlotFree_BesideEachOther(bool on)
        {
            var limiter = Limiter();
            limiter.SetNewcomersUseIdleSlots(on);
            foreach (string key in new[] { "one", "two", "three" })
            {
                (await AtOnce(limiter, Background(key))).Dispose();
                clock.Advance(TimeSpan.FromSeconds(61)); // a first turn waits while another conversation has only just ended
            }
            var turns = new[] { "one", "two", "three" }.Select(key => clock.Enqueue(limiter, 1_000, Background(key))).ToList();
            var granted = clock.Settle().Concat(turns.Where(t => t.Lease.IsCompleted)).Distinct().ToList();
            Assert.Equal(on ? 2 : 3, granted.Count);
            foreach (var turn in granted) (await turn.Lease).Dispose();
            clock.Settle();
            foreach (var turn in turns.Except(granted)) (await turn.Lease).Dispose();
            Assert.Equal(0, limiter.Describe().InFlight);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ANewConversation_TakesOneOfTwoIdleSlots_WhateverTheSeats(bool on)
        {
            var limiter = Crowded();
            limiter.SetNewcomersUseIdleSlots(on);
            var first = await AtOnce(limiter, Agent("first"));
            first.PrefillIsOver();
            Assert.Equal(1, limiter.Describe().WarmCohortSize);

            var second = clock.Enqueue(limiter, 1_000, Agent("second"));
            if (on) Assert.Same(second, Assert.Single(clock.Settle()));
            else Assert.Empty(clock.Settle());
            first.Dispose();
            clock.Advance(TimeSpan.FromMinutes(2));
            clock.Settle();
            (await second.Lease).Dispose();
        }

        [Fact]
        public async Task TheLastFreeSlot_IsLeftToWarmTurnsForAMinuteAndAHalf()
        {
            var limiter = Crowded();
            var first = await AtOnce(limiter, Agent("first"));
            first.PrefillIsOver();
            var second = await AtOnce(limiter, Agent("second"));
            second.PrefillIsOver();
            var third = clock.Enqueue(limiter, 1_000, Agent("third"));

            clock.Advance(TimeSpan.FromSeconds(80));
            Assert.Empty(clock.Settle());
            clock.Advance(TimeSpan.FromSeconds(15));
            Assert.Same(third, Assert.Single(clock.Settle()));
            first.Dispose();
            second.Dispose();
            (await third.Lease).Dispose();
        }

        [Fact]
        public async Task ANewConversation_StaysOutOfTheSlotKeptForKlives_HoweverIdle()
        {
            var limiter = Crowded();
            (await AtOnce(limiter, Agent("first"))).Dispose();
            limiter.EngageInteractiveReserve("chat", TimeSpan.FromHours(1));
            var first = await AtOnce(limiter, Agent("first")); // warm, so the one cold prompt at a time is not what holds the next
            var second = clock.Enqueue(limiter, 1_000, Agent("second"));
            Assert.Empty(clock.Settle()); // one of the two slots he leaves is free, and it is the last
            clock.Advance(TimeSpan.FromSeconds(95));
            Assert.Same(second, Assert.Single(clock.Settle()));
            (await second.Lease).PrefillIsOver();
            var third = clock.Enqueue(limiter, 1_000, Agent("third"));
            clock.Advance(TimeSpan.FromMinutes(5));
            Assert.Empty(clock.Settle());
            first.Dispose();
            (await second.Lease).Dispose();
            clock.Advance(TimeSpan.FromMinutes(2));
            clock.Settle();
            (await third.Lease).Dispose();
        }

        [Fact]
        public async Task TheBudgetForLiveConversations_IsNeverBelowTheSlots_AndIgnoresHowLongABackgroundAnswerTook()
        {
            var limiter = Crowded();
            Assert.InRange(limiter.ConversationBudget(), 3, 5);
            limiter.SetNewcomersUseIdleSlots(false);
            Assert.InRange(limiter.ConversationBudget(), 1, 2);
            limiter.SetNewcomersUseIdleSlots(true);

            var plain = Limiter();
            int room = plain.ConversationBudget();
            var reading = await AtOnce(plain, Background("reading"));
            for (int i = 0; i < 20; i++) plain.RecordCacheOutcome(reading, 50_000, 0, TimeSpan.FromMinutes(4));
            reading.Dispose();
            Assert.InRange(plain.ConversationBudget(), room - 1, room + 1);
        }

        [Fact]
        public async Task TurningTheSwitchOffAndOnInMidFlight_LosesNoPermit()
        {
            var limiter = Limiter();
            var reading = await AtOnce(limiter, Background("reading"));
            reading.AnswerIsBuffered();
            limiter.SetSeparatePermits(false);
            clock.Advance(TimeSpan.FromSeconds(61)); // the timer ends while the switch is off: the permit stays
            Assert.True(reading.HoldsColdPermit);
            limiter.SetSeparatePermits(true);
            var caption = clock.Enqueue(limiter, 1_000, OneShot("caption"));
            Assert.Empty(clock.Settle());
            reading.PrefillIsOver();
            Assert.Same(caption, Assert.Single(clock.Settle()));
            limiter.SetSeparatePermits(false);
            (await caption.Lease).Dispose();
            reading.Dispose();
            limiter.SetSeparatePermits(true);
            Assert.Equal(0, limiter.Describe().InFlight);

            // Every permit is back: each kind of cold call starts at once, and still only one at a time.
            clock.Advance(TimeSpan.FromMinutes(3));
            (await AtOnce(limiter, OneShot("later-caption"))).Dispose();
            (await AtOnce(limiter, Background("later-reading"))).Dispose();
            var agent = await AtOnce(limiter, Agent("later-agent"));
            var second = clock.Enqueue(limiter, 1_000, Agent("second-agent"));
            Assert.Empty(clock.Settle());
            agent.PrefillIsOver();
            Assert.Same(second, Assert.Single(clock.Settle()));
            (await second.Lease).Dispose();
            agent.Dispose();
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
            limiter.SetNewcomersUseIdleSlots(on); // which has the short questions catch up too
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
            var turns = await BusyAgents(limiter);
            limiter.EngageInteractiveReserve("talk", TimeSpan.FromHours(1));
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

        [Theory]
        [InlineData(62, false)] // its prefix has 55 s left, longer than one more call takes
        [InlineData(110, true)] // 7 s left: waiting for the question would cost it 50,000 tokens
        public async Task AnOverdueShortQuestion_LetsAWarmTurnPassWhosePrefixIsAboutToBeLost(int secondsIdle, bool turnFirst)
        {
            var limiter = Limiter();
            string[] agents = { "agent-1", "agent-2", "agent-3", "agent-4" };
            foreach (string agent in agents) (await AtOnce(limiter, Agent(agent))).Dispose();
            var busy = new List<AIRouterFairUseLease>();
            foreach (string agent in agents.Take(3)) busy.Add(await AtOnce(limiter, Agent(agent)));
            var question = clock.Enqueue(limiter, 1_000, Question("triage"));
            clock.Advance(TimeSpan.FromSeconds(secondsIdle));
            var turn = clock.Enqueue(limiter, 1_000, Agent("agent-4"));
            Assert.Empty(clock.Settle());

            busy[0].Dispose();
            clock.Advance(TimeSpan.FromSeconds(3));
            var first = Assert.Single(clock.Settle());
            Assert.Same(turnFirst ? turn : question, first);
            (await first.Lease).Dispose();
            clock.Advance(TimeSpan.FromSeconds(3));
            var next = Assert.Single(clock.Settle());
            (await next.Lease).Dispose();
            busy.Skip(1).ToList().ForEach(b => b.Dispose());
        }

        [Fact]
        public void PicturesDigestRebuildsAndLongAnswers_AreNeverShortQuestions()
        {
            static HFWrapper.HFLLMInferenceRequest Asks(object content, int? answer = 1_800)
                => new() { max_tokens = answer, messages = new[] { new HFWrapper.HFMessage { role = "user", content = content } } };

            Assert.Null(LlmService.ShortQuestionEstimate(Asks("Write the store page", 8_000), "omniblox-store-1#e", 20));
            Assert.Null(LlmService.ShortQuestionEstimate(Asks("Say what you like", null), "omniblox-store-1#e", 20));

            Assert.Equal((long?)20, LlmService.ShortQuestionEstimate(Asks("Is this relevant?"), "demiurge-stimulus-triage-1#e", 20));
            Assert.Null(LlmService.ShortQuestionEstimate(Asks("Sum this up"), "demiurge-digest-rebuild-1#e", 20));
            var picture = new List<object> { new HFWrapper.HFTextPart { text = "Write a caption" }, new HFWrapper.HFImagePart() };
            Assert.Null(LlmService.ShortQuestionEstimate(Asks(picture), "caption#e", 20));
        }

        // ── a held slot is offered again when its hold ends ──

        private static async Task<List<AIRouterFairUseLease>> ThreeWarmTurns(AIRouterFairUseLimiter limiter)
        {
            for (int i = 1; i <= 3; i++) (await AtOnce(limiter, Agent($"agent-{i}"))).Dispose();
            var turns = new List<AIRouterFairUseLease>();
            for (int i = 1; i <= 3; i++) turns.Add(await AtOnce(limiter, Agent($"agent-{i}")));
            return turns;
        }

        /// <summary>Every slot is taken, a newcomer has begun its 5 s sleep, and then one conversation finishes a turn: its
        /// slot is held for it for 2.5 s. Nothing below makes the newcomer look by itself.</summary>
        private async Task<(AIRouterFairUseLimiter Limiter, Task<AIRouterFairUseLease> Newcomer, List<AIRouterFairUseLease> Busy)>
            HeldWhileANewcomerSleeps(bool reoffer)
        {
            var limiter = Limiter();
            limiter.SetReofferHeldSlots(reoffer);
            var turns = await ThreeWarmTurns(limiter);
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

        [Fact]
        public async Task TwoHoldsThatEndApart_EachLetOneSleeperIn()
        {
            var limiter = Limiter();
            var turns = await ThreeWarmTurns(limiter);
            // Calls without a prefix wait for nothing but a slot.
            var sleepers = new[] { "one", "two" }.Select(k => limiter.AcquireAsync(1_000, Agent(k) with { NoPrefix = true })).ToList();
            clock.Advance(TimeSpan.FromSeconds(1));
            turns[0].Dispose(); // held until 3.5 s
            clock.Advance(TimeSpan.FromSeconds(1));
            turns[1].Dispose(); // held until 4.5 s
            clock.Advance(TimeSpan.FromSeconds(1.4));
            Assert.Equal(2, limiter.Describe().Waiting);
            clock.Advance(TimeSpan.FromSeconds(0.2));
            Assert.Equal(1, limiter.Describe().Waiting);
            clock.Advance(TimeSpan.FromSeconds(1)); // 4.6 s, before either would look by itself
            Assert.Equal(0, limiter.Describe().Waiting);
            foreach (var sleeper in sleepers) (await sleeper.WaitAsync(TimeSpan.FromSeconds(10))).Dispose();
            turns[2].Dispose();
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
            turns[1].PrefillIsOver();                // now it is, but the free slot is the last one
            clock.Advance(TimeSpan.FromSeconds(5));
            turns[0].Dispose();
            clock.Advance(TimeSpan.FromSeconds(3));

            Assert.Same(newcomer, Assert.Single(clock.Settle()));
            var lease = await newcomer.Lease;
            Assert.Equal(new[] { ("cold-stagger", 20_000L), ("leaves-a-slot", 8_000L), ("slots-full", 10_000L) },
                lease.ParkedMs!.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (p.Key, p.Value)));
            Assert.Equal(38_000, lease.QueueDurationMs);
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

        /// <summary>The meter after that many continuations of one conversation, the i-th this long after the one before
        /// it and served from cache or not.</summary>
        private static PrefixSurvivalMeter Watched(int calls, Func<int, int> gapSeconds, Func<int, int, bool> served, int secondsApart = 5)
        {
            var meter = new PrefixSurvivalMeter();
            for (int i = 0; i < calls; i++)
                meter.RecordOutcome("commander", TimeSpan.FromSeconds(gapSeconds(i)), 50_000, served(i, gapSeconds(i)) ? 49_900 : 0,
                    wasResident: true, outsideCohort: false, TimeSpan.FromSeconds(5), T0.AddSeconds(i * secondsApart));
            return meter;
        }

        /// <summary>600 of them, 20, 50 and 100 s apart in turn, on a provider that keeps a prefix this long; one in so many
        /// misses whatever its age.</summary>
        private static PrefixSurvivalMeter Watched(int keptSeconds, int oneMissIn = 32)
            => Watched(600, i => (i % 3) switch { 0 => 20, 1 => 50, _ => 100 }, (i, gap) => gap <= keptSeconds && i % oneMissIn != oneMissIn - 1);

        [Fact]
        public void MissesOfEveryAge_DoNotShortenTheLifetimeTheQueueSchedulesOn()
        {
            var meter = Watched(keptSeconds: 300);
            Assert.Equal(TimeSpan.FromSeconds(120), meter.BandLifetime()); // its cap, though the provider keeps longer
            Assert.Equal(TimeSpan.FromSeconds(120), meter.VerifiedLifetime());
            // Prompt assembly goes by this one, so it must read as it always did.
            Assert.Equal(PrefixSurvivalMeter.MinLifetime, meter.EffectiveLifetime());
        }

        [Fact]
        public void ABandThatReallyMisses_ShortensIt()
        {
            // One continuation in 24 comes 100 s after the last, when the prefix is gone.
            var meter = Watched(600, i => i % 24 == 23 ? 100 : i % 2 == 0 ? 20 : 50, (i, gap) => gap <= 60 && i % 31 != 30);
            Assert.Equal(TimeSpan.FromSeconds(60), meter.BandLifetime());
            Assert.Equal(TimeSpan.FromSeconds(60), meter.VerifiedLifetime());
        }

        [Theory]
        [InlineData(10, 32)] // gone at once
        [InlineData(60, 32)] // every third one is sent to a prefix that is gone
        [InlineData(300, 9)]  // and whatever their age: more than a background rate
        [InlineData(300, 7)]
        [InlineData(300, 4)]
        public void AProviderThatDropsMoreThanATenthOfThePrefixes_GetsTheShortestLifetime(int keptSeconds, int oneMissIn)
        {
            var meter = Watched(keptSeconds, oneMissIn);
            Assert.Equal(PrefixSurvivalMeter.MinLifetime, meter.BandLifetime());
            Assert.Equal(PrefixSurvivalMeter.MinLifetime, meter.VerifiedLifetime());
        }

        [Fact]
        public void FewSamples_DoNotExcuseABandThatLosesAQuarter()
        {
            // Nine in ten come 20 s apart and one in 16 of those misses. Of the 22 that come 50 s apart, and of the 22 that
            // come 100 s apart, one in four does. Over all of them that is still under a tenth.
            var meter = Watched(440, i => (i % 20) switch { 18 => 50, 19 => 100, _ => 20 },
                (i, gap) => gap > 20 ? i / 20 % 4 != 3 : i % 16 != 5, secondsApart: 1);
            Assert.Equal(PrefixSurvivalMeter.MinLifetime, meter.BandLifetime());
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
            limiter.SetNewcomersUseIdleSlots(false); // or the budget looks at the bands whatever this switch says
            int asBefore = limiter.ConversationBudget();
            Assert.Equal(45, limiter.Describe().EffectiveLifetimeSeconds); // off unless it is asked for
            limiter.SetLifetimeByBand(true);
            Assert.Equal(120, limiter.Describe().EffectiveLifetimeSeconds);
            Assert.True(asBefore < limiter.ConversationBudget(), $"{asBefore} against {limiter.ConversationBudget()}");
        }
    }
}
