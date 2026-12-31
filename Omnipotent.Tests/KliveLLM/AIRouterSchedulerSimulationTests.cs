using Omnipotent.Services.KliveLLM;
using Xunit.Abstractions;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>
    /// The failure this scheduler exists for cannot be caught by a unit test, because nothing in the
    /// app breaks when it happens: the same responses come back, the same tests pass, and the only
    /// symptom is the provider's prefill bill. It reached Klives once as a suspension email.
    ///
    /// So it is reproduced here instead. A discrete-event model of the real traffic shape — wakes of
    /// many turns seconds apart, separated by keepalive-length idle gaps, three parallel slots, a
    /// service time that grows when a prefix misses — run twice over an identical trace, once with
    /// arrival-order dispatch and once with the scheduler. Both are the limiter production uses, in Fifo and
    /// in Enforce, so its evidence gate, ordering and slot reservations are what is being measured.
    /// Deterministic: virtual clock, seeded RNG, no real waiting.
    /// </summary>
    public class AIRouterSchedulerSimulationTests
    {
        /// <summary>The default trace under the scheduler. Every run of it is the same, so the tests share one.</summary>
        private static readonly Lazy<Result> Scheduled = new(() => Simulation.Run(SimulationOptions.Default, AIRouterSchedulerMode.Enforce));

        private readonly ITestOutputHelper output;

        public AIRouterSchedulerSimulationTests(ITestOutputHelper output) => this.output = output;

        [Fact]
        public void ArrivalOrderCollapses_TheSchedulerDoesNot()
        {
            var fifo = Simulation.Run(SimulationOptions.Default, AIRouterSchedulerMode.Fifo);
            var scheduled = Scheduled.Value;

            output.WriteLine($"arrival-order : {fifo}");
            output.WriteLine($"scheduler     : {scheduled}");
            output.WriteLine($"curve         : {scheduled.Curve}");

            // 1. The collapse is real and reproduced. Turns land in the "dead zone" — past what the
            //    provider kept, short of what would have made our own client rebuild the prompt — so
            //    they are dispatched as continuations onto a prefix that is already gone.
            Assert.True(fifo.ReusableEfficiency < 0.60,
                $"expected arrival-order dispatch to waste warm prefixes, got {fifo.ReusableEfficiency:P1}");
            Assert.True(fifo.DeadZoneDispatches > 0, "the collapse should show up as dead-zone dispatches");

            // 2. The scheduler holds the bar it was built for.
            Assert.True(scheduled.ReusableEfficiency >= 0.99,
                $"expected >= 99% reusable-prefix efficiency, got {scheduled.ReusableEfficiency:P2} " +
                $"({scheduled.ReusableHits}/{scheduled.ReusableSamples})");

            // 3. And it is not buying that by doing less work. This is the counter-intuitive result
            //    that justifies parking anything at all: running FEWER conversations at once completes
            //    MORE turns, because a warm turn is materially cheaper to serve than a cold one.
            Assert.True(scheduled.CompletedTurns >= fifo.CompletedTurns,
                $"scheduler completed {scheduled.CompletedTurns} turns vs arrival-order {fifo.CompletedTurns}");
        }

        [Fact]
        public void EveryConversationGetsAFairShareAndTheCohortSettles()
        {
            var result = Scheduled.Value;

            output.WriteLine($"K={result.FinalK}, least-served conversation {result.LeastServedConversation} turns " +
                $"vs mean {result.MeanTurnsPerConversation:0.0}, longest silence {result.LongestSilence:g}");

            // The real anti-starvation property is not "nobody ever waits long" — at three slots against
            // a fleet wanting several times their capacity, long waits are simply what the arithmetic
            // says. It is that the waiting is SHARED: cold turns are admitted in arrival order, so no
            // conversation can be overtaken indefinitely while others cycle.
            Assert.Equal(0, result.StarvedConversations);
            Assert.True(result.LeastServedConversation > result.MeanTurnsPerConversation * 0.5,
                $"least-served conversation got {result.LeastServedConversation} turns against a mean of " +
                $"{result.MeanTurnsPerConversation:0.0} — the queue is not sharing fairly");

            // Silence is bounded by the park ceiling plus the wake it then has to wait out, not by luck.
            Assert.True(result.LongestSilence < AIRouterResidencyScheduler.HardParkCeiling + TimeSpan.FromMinutes(15),
                $"a conversation went quiet for {result.LongestSilence:g}");

            // The cohort must converge rather than oscillate: a flapping cohort churns residencies, and
            // a churning cohort misses on everything.
            Assert.True(result.FinalK >= 1);
            Assert.True(result.CohortChanges < result.CompletedTurns / 4,
                $"cohort size changed {result.CohortChanges} times over {result.CompletedTurns} turns");
        }

        [Fact]
        public void TheSchedulerStaysOutOfTheWayWhenThereIsNothingToSchedule()
        {
            // The common case must not pay for the uncommon one. One conversation on three slots should
            // behave exactly as it did before any of this existed.
            var options = SimulationOptions.Default with { Conversations = 1, Hours = 2 };
            var solo = Simulation.Run(options, AIRouterSchedulerMode.Enforce);

            output.WriteLine($"single conversation: {solo}");
            Assert.Equal(0, solo.ParkedDispatches);
            Assert.Equal(0, solo.DeadZoneDispatches);
            Assert.True(solo.ReusableEfficiency >= 0.99);
        }

        [Fact]
        public void AFewMissesOfAnyAge_NoLongerHoldNewConversationsBack()
        {
            // The provider keeps a prefix for five minutes, and 3% of continuations miss whatever their age. The
            // fleet-wide 99% bar reads that as a cache that dies at once and keeps only the smallest group warm.
            var trace = SimulationOptions.Default with
            {
                Conversations = 11, BaseService = TimeSpan.FromSeconds(30), PrefillPenalty = TimeSpan.FromSeconds(60),
                ProviderCacheLifetime = TimeSpan.FromMinutes(5), RandomMissShare = 0.03,
            };
            var before = Simulation.Run(trace with { LifetimeByBand = false }, AIRouterSchedulerMode.Enforce);
            var after = Simulation.Run(trace, AIRouterSchedulerMode.Enforce);
            output.WriteLine($"fleet-wide share: {before}; {before.Curve}");
            output.WriteLine($"by gap band     : {after}; {after.Curve}");

            Assert.True(after.MeanFirstTurnWait < before.MeanFirstTurnWait,
                $"first turns waited {after.MeanFirstTurnWait:0}s on average, {before.MeanFirstTurnWait:0}s before");
            Assert.True(after.ReusableEfficiency > before.ReusableEfficiency - 0.01);
            Assert.True(after.CompletedTurns >= before.CompletedTurns);
        }

        [Fact]
        public void AProviderThatKeepsAPrefixForOnlyAMinute_BringsTheLifetimeDown_WithoutACollapse()
        {
            var trace = SimulationOptions.Default with
            {
                Conversations = 11, BaseService = TimeSpan.FromSeconds(20), PrefillPenalty = TimeSpan.FromSeconds(30),
                ProviderCacheLifetime = TimeSpan.FromSeconds(60), RandomMissShare = 0.03,
            };
            var before = Runs(trace with { LifetimeByBand = false }, 4);
            var after = Runs(trace, 4);

            Assert.All(after, run => Assert.True(run.FinalLifetime <= TimeSpan.FromSeconds(60), $"still schedules on {run.FinalLifetime.TotalSeconds:0}s"));
            Assert.True(after.Sum(r => r.CompletedTurns) >= before.Sum(r => r.CompletedTurns) * 0.95);
            Assert.True(after.Average(r => r.ReusableEfficiency) >= before.Average(r => r.ReusableEfficiency) - 0.015);
        }

        [Fact]
        public void AProviderThatDropsPrefixesWhenManyConversationsAreLive_IsNotFedMore()
        {
            var trace = SimulationOptions.Default with
            {
                Conversations = 11, BaseService = TimeSpan.FromSeconds(20), PrefillPenalty = TimeSpan.FromSeconds(30),
                ProviderCacheLifetime = TimeSpan.FromMinutes(5), RandomMissShare = 0.03, CrowdedAt = 4,
            };
            var before = Runs(trace with { LifetimeByBand = false, NewcomersUseIdleSlots = false }, 4);
            var after = Runs(trace, 4);

            Assert.True(after.Sum(r => r.CompletedTurns) >= before.Sum(r => r.CompletedTurns) * 0.95);
            Assert.True(after.Average(r => r.ReusableEfficiency) >= before.Average(r => r.ReusableEfficiency) - 0.02);
        }

        [Theory]
        [InlineData(60)]
        [InlineData(300)]
        public void SeparatePermits_ShortenTheWaitOfNewWork_AtNoCostToWarmTurns(int keptSeconds)
        {
            // Agents, a chain of four-minute background readings and a short question every five minutes.
            var trace = SimulationOptions.Default with
            {
                Conversations = 6, Hours = 4, BaseService = TimeSpan.FromSeconds(10), PrefillPenalty = TimeSpan.FromSeconds(15),
                ProviderCacheLifetime = TimeSpan.FromSeconds(keptSeconds), RandomMissShare = 0.03,
                BackgroundAnswer = TimeSpan.FromMinutes(4), QuestionEvery = TimeSpan.FromMinutes(5),
            };
            var before = Runs(trace with { SeparatePermits = false }, 3);
            var after = Runs(trace, 3);

            Assert.True(after.Average(r => r.ReusableEfficiency) >= before.Average(r => r.ReusableEfficiency) - 0.01);
            Assert.True(after.Average(r => r.WarmTurnWaitP95) <= before.Average(r => r.WarmTurnWaitP95) + 3);
            Assert.True(after.Average(r => r.MeanFirstTurnWait) < before.Average(r => r.MeanFirstTurnWait) / 2);
            Assert.True(after.Average(r => r.QuestionWaits.Average()) < before.Average(r => r.QuestionWaits.Average()) / 2);
        }

        /// <summary>The fleet as it was on 31 December 2026: Stewards of whose turns one in ten is followed by a tool call of
        /// minutes, one long background answer after another, a short question and one of Klives's now and then, a provider
        /// that keeps a prefix for half an hour, and 3% of continuations that miss whatever their age.</summary>
        private static SimulationOptions LongToolCalls(int agents) => SimulationOptions.Default with
        {
            Conversations = agents, TurnsPerWake = 24, Hours = 3, BaseService = TimeSpan.FromSeconds(9), PrefillPenalty = TimeSpan.FromSeconds(10), ServiceSpread = 1,
            ProviderCacheLifetime = TimeSpan.FromMinutes(30), RandomMissShare = 0.03, LongToolShare = 0.10, LifetimeByBand = false, WakeBudget = true,
            BackgroundAnswer = TimeSpan.FromSeconds(200), QuestionEvery = TimeSpan.FromMinutes(5), KlivesEvery = TimeSpan.FromMinutes(7),
        };

        /// <summary>What was seen live: a Steward back from a tool call of minutes waited a median of 199 s for its first word,
        /// though the provider still had its prompt, and a new wake waited as long or longer, with two of three slots idle.</summary>
        [Theory]
        [InlineData(9)]
        [InlineData(16)]
        public void ANewWake_AndAConversationBackFromALongTool_DoNotWaitBesideIdleSlots(int agents)
        {
            var (before, after) = BeforeAndAfter(LongToolCalls(agents));
            Assert.True(Mean(after, r => r.FirstTurnWaits) < Mean(before, r => r.FirstTurnWaits) / 2);
            Assert.True(Mean(after, r => r.ReturnWaits) < Mean(before, r => r.ReturnWaits) / 2);
            Assert.True(after.Sum(r => r.CompletedTurns) > before.Sum(r => r.CompletedTurns) * 1.03);
            Assert.True(after.Sum(r => r.IdleSlotSeconds) < before.Sum(r => r.IdleSlotSeconds));
            // At no cost to him, or to the cache.
            Assert.True(Mean(after, r => r.KlivesWaits) < Mean(before, r => r.KlivesWaits) + 2);
            Assert.True(after.Average(r => r.ReusableEfficiency) > 0.95);
            // The slots this fills were the ones that questions and background readings found empty.
            Assert.True(Mean(after, r => r.QuestionWaits) < Mean(before, r => r.QuestionWaits));
            Assert.True(after.SelectMany(r => r.QuestionWaits).Max() < 8 * 60);
            Assert.True(Mean(after, r => r.BackgroundWaits) < Mean(before, r => r.BackgroundWaits) * 1.25);
            Assert.True(after.SelectMany(r => r.BackgroundWaits).Max() < 8 * 60);
            Assert.True(after.SelectMany(r => r.WarmTurnWaits).Max() < 4 * 60);
        }

        /// <summary>The day the provider forgets after a minute, the queue notices and goes by seats again. The agents get as
        /// much done as before, and not many more prompts are read from nothing.</summary>
        [Fact]
        public void WithAProviderThatForgetsAfterAMinute_TheAgentsGetAsMuchDone()
        {
            var (before, after) = BeforeAndAfter(LongToolCalls(9) with { ProviderCacheLifetime = TimeSpan.FromMinutes(1) });
            Assert.True(after.Sum(r => r.CompletedTurns) > before.Sum(r => r.CompletedTurns) * 0.93);
            Assert.True(after.Average(r => r.ReusableEfficiency) > before.Average(r => r.ReusableEfficiency) - 0.05);
            Assert.True(after.Sum(r => r.CompletedTurns - r.ReusableHits) < before.Sum(r => r.CompletedTurns - r.ReusableHits) * 1.15);
            Assert.True(Mean(after, r => r.KlivesWaits) < Mean(before, r => r.KlivesWaits) + 3);
        }

        /// <summary>Eight background conversations with answers of minutes, and always one of them waiting. Counted from when it
        /// was asked for, each is overdue when the one before it ends, and their next turns are held back by no seat: they had
        /// two or three slots for good, and Klives waited minutes for one.</summary>
        [Theory]
        [InlineData(9)]
        [InlineData(16)]
        public void ABacklogOfBackgroundCalls_LeavesTheAgentsTheirSlots_AndKlivesHis(int agents)
        {
            var (before, after) = BeforeAndAfter(LongToolCalls(agents) with { BackgroundCalls = 8 });
            Assert.True(after.Sum(r => r.CompletedTurns) > before.Sum(r => r.CompletedTurns) * 2);
            Assert.True(Mean(after, r => r.KlivesWaits) < 15);
            Assert.True(after.SelectMany(r => r.KlivesWaits).Max() < 60);
        }

        private (List<Result> Before, List<Result> After) BeforeAndAfter(SimulationOptions options)
        {
            var before = Task.Run(() => Runs(options with { NewcomersUseIdleSlots = false }, 3));
            var after = Runs(options, 3);
            return (before.GetAwaiter().GetResult(), after);
        }

        private static double Mean(IEnumerable<Result> runs, Func<Result, List<double>> waits) => runs.SelectMany(waits).DefaultIfEmpty().Average();

        private static string Waits(IEnumerable<double> all)
        {
            double[] sorted = all.Order().ToArray();
            return sorted.Length == 0 ? "none" : $"{sorted.Average():0}/{sorted[(int)(sorted.Length * 0.95)]:0}/{sorted[^1]:0}s of {sorted.Length}";
        }

        /// <summary>The same trace with other random numbers each time: one run alone is luck.</summary>
        private List<Result> Runs(SimulationOptions options, int runs)
        {
            var results = Enumerable.Range(0, runs).AsParallel().AsOrdered()
                .Select(i => Simulation.Run(options with { Seed = options.Seed + i * 101 }, AIRouterSchedulerMode.Enforce)).ToList();
            if (options.LongToolShare > 0)
                output.WriteLine($"{options.Conversations} agents, {(options.NewcomersUseIdleSlots ? "now" : "as it was")}: {results.Sum(r => r.CompletedTurns)} turns; waits mean/p95/max: "
                    + $"later turns {Waits(results.SelectMany(r => r.WarmTurnWaits))}, after a long tool {Waits(results.SelectMany(r => r.ReturnWaits))}, first turns {Waits(results.SelectMany(r => r.FirstTurnWaits))}, "
                    + $"Klives {Waits(results.SelectMany(r => r.KlivesWaits))}, questions {Waits(results.SelectMany(r => r.QuestionWaits))}, background {Waits(results.SelectMany(r => r.BackgroundWaits))}; two slots idle while one waits {results.Average(r => r.IdleSlotSeconds) / 60:0} min; efficiency {results.Average(r => r.ReusableEfficiency):P1}; {results[0].Curve}");
            foreach (Result run in results)
                output.WriteLine($"by band {options.LifetimeByBand}, permits {options.SeparatePermits}: {run}, warm turns p95 {run.WarmTurnWaitP95:0.0}s, " +
                    $"questions {(run.QuestionWaits.Count > 0 ? run.QuestionWaits.Average() : 0):0}s; {run.Curve}");
            return results;
        }

        // ── The model ──────────────────────────────────────────────────────────────────────────

        private readonly record struct SimulationOptions(
            int Conversations,
            int Slots,
            int TurnsPerWake,
            double Hours,
            TimeSpan ThinkTime,
            TimeSpan MinIdleGap,
            TimeSpan MaxIdleGap,
            TimeSpan BaseService,
            TimeSpan PrefillPenalty,
            TimeSpan ProviderCacheLifetime,
            double RandomMissShare = 0d,
            bool LifetimeByBand = true,
            bool SeparatePermits = true,
            int Seed = 20260914,
            int CrowdedAt = 0,                    // with this many wakes under way the provider keeps a prefix a fifth as long
            TimeSpan BackgroundAnswer = default,  // zero: no background readings
            int BackgroundCalls = 1,              // how many of them there are at once
            TimeSpan QuestionEvery = default,     // zero: no short questions
            double LongToolShare = 0d,            // of an agent's turns, how many are followed by a tool call of minutes
            TimeSpan KlivesEvery = default,       // zero: Klives asks nothing
            double ServiceSpread = 0d,            // 1: an answer takes between a fifth of and five times the usual
            bool NewcomersUseIdleSlots = true,    // off: as it was, and then a pause past the measured lifetime makes a new prefix key too
            bool WakeBudget = false)              // a wake starts only while the queue's budget for live conversations has room
        {
            /// <summary>
            /// Shaped after the real thing: streaming Commander/worker turns that hold a slot for their
            /// whole generation, wakes of a dozen turns, and keepalive/heartbeat gaps that already
            /// exceed the client-side brief idle limit so a new wake legitimately starts cold.
            /// </summary>
            internal static SimulationOptions Default => new(
                Conversations: 18,
                Slots: AIRouterFairUseLimiter.PolicyMaxParallelRequests,
                TurnsPerWake: 12,
                Hours: 8,
                ThinkTime: TimeSpan.FromSeconds(3),
                MinIdleGap: TimeSpan.FromMinutes(14),
                MaxIdleGap: TimeSpan.FromMinutes(20),
                BaseService: TimeSpan.FromSeconds(45),
                PrefillPenalty: TimeSpan.FromSeconds(35),
                ProviderCacheLifetime: TimeSpan.FromSeconds(240));
        }

        private sealed class Result
        {
            internal int CompletedTurns;
            internal int ReusableSamples;
            internal int ReusableHits;
            internal int DeadZoneDispatches;
            internal int ParkedDispatches;
            internal int StarvedConversations;
            internal int CohortChanges;
            internal int FinalK;
            internal TimeSpan LongestSilence;
            internal int LeastServedConversation;
            internal double MeanTurnsPerConversation;
            internal string Curve = "";
            internal int FirstTurns;
            internal double FirstTurnWaitSeconds;
            internal TimeSpan FinalLifetime;
            internal readonly List<double> WarmTurnWaits = new();
            internal readonly List<double> QuestionWaits = new();
            internal readonly List<double> BackgroundWaits = new();
            internal readonly List<double> FirstTurnWaits = new();
            internal readonly List<double> ReturnWaits = new();   // the first turn after a long tool call
            internal readonly List<double> KlivesWaits = new();
            internal double IdleSlotSeconds;                      // two or more slots free while an agent waited

            internal double WarmTurnWaitP95 => WarmTurnWaits.Order().ElementAtOrDefault((int)(WarmTurnWaits.Count * 0.95));

            internal double MeanFirstTurnWait => FirstTurns > 0 ? FirstTurnWaitSeconds / FirstTurns : 0d;

            internal double ReusableEfficiency => ReusableSamples > 0 ? (double)ReusableHits / ReusableSamples : 1d;

            public override string ToString()
                => $"{CompletedTurns} turns, efficiency {ReusableEfficiency:P2} " +
                   $"({ReusableHits}/{ReusableSamples}), dead-zone {DeadZoneDispatches}, parked {ParkedDispatches}, " +
                   $"first turns waited {MeanFirstTurnWait:0}s";
        }

        private sealed class Conversation
        {
            internal string Id = "";
            internal AIRouterWorkClass Class = AIRouterWorkClass.Agent;
            internal int Epoch;
            internal DateTime? LastDispatchAt;   // within the current epoch only
            internal DateTime ReadyAt;
            internal DateTime LastCompletedAt;
            internal int TurnsLeft;
            internal bool Queued;
            internal bool InFlight;
            internal bool Returning;
            internal bool Live;                 // its wake has begun and is not over
            internal DateTime? WantedWakeAt;
            internal DateTime LastTurnAt;
            internal int Served;
            internal string Key => $"{Id}#e{Epoch}|qwen";
        }

        private sealed class Pending
        {
            internal Conversation Conversation = null!;
            internal LimiterClock.Waiter Request = null!;
            internal DateTime EnqueuedAt;
            internal bool Reusable;   // fixed at ASSEMBLY time, exactly as the real client fixes it
            internal bool Returning;
        }

        private sealed class Slot
        {
            internal Conversation? Occupant;
            internal AIRouterFairUseLease Lease = null!;
            internal bool Hit;
            internal DateTime FreeAt = DateTime.MinValue;
            internal DateTime? FirstOutputAt; // of a streamed call, until the limiter has been told
        }

        private static class Simulation
        {
            private static readonly DateTime Start = new(2026, 9, 14, 0, 0, 0, DateTimeKind.Utc);
            private const long PromptTokens = 50_000;

            /// <summary>
            /// Plays the trace against a real <see cref="AIRouterFairUseLimiter"/>: the conversations queue in it, and
            /// what it admits, and when, is the only thing that decides the order of dispatch. Nothing here chooses.
            /// </summary>
            internal static Result Run(SimulationOptions options, AIRouterSchedulerMode mode)
            {
                var rng = new Random(options.Seed);
                var misses = new Random(options.Seed);
                var result = new Result();
                var clock = new LimiterClock(Start);
                var meter = new PrefixSurvivalMeter();
                // The limiter schedules on the curve only once it has this many outcomes, so start as a process that
                // has been up for a few minutes does. These are first dispatches with no timing: they open that gate
                // and say nothing about the cache lifetime or the service time.
                for (int i = 0; i < PrefixSurvivalMeter.MinSamplesToSchedule; i++)
                    meter.RecordOutcome($"earlier-{i}", null, PromptTokens, 0, wasResident: false,
                        outsideCohort: false, TimeSpan.Zero, Start);
                var limiter = new AIRouterFairUseLimiter(options.Slots, AIRouterFairUseLimiter.PolicyMaxRequestsPerMinute,
                    AIRouterFairUseLimiter.PolicyMaxTokensPerMinute, clock.Now, clock.DelayAsync, meter);
                limiter.SetMode(mode);
                limiter.SetLifetimeByBand(options.LifetimeByBand);
                limiter.SetSeparatePermits(options.SeparatePermits);
                limiter.SetNewcomersUseIdleSlots(options.NewcomersUseIdleSlots);

                // The provider's radix cache: when each prefix was last written, and therefore whether
                // it is still there. Nothing tells us this in production, which is the whole reason the
                // real meter has to infer it.
                var providerCache = new Dictionary<string, DateTime>(StringComparer.Ordinal);

                var conversations = new List<Conversation>();
                for (int i = 0; i < options.Conversations; i++)
                    conversations.Add(new Conversation
                    {
                        Id = $"demiurge-agent-p1-w{i}",
                        ReadyAt = Start.AddSeconds(i * 7),
                        TurnsLeft = options.TurnsPerWake,
                        LastCompletedAt = Start,
                    });
                for (int more = 2; more <= options.BackgroundCalls; more++)
                    conversations.Add(new Conversation { Id = "omniscience-bg-read" + more, Class = AIRouterWorkClass.Background, ReadyAt = Start.AddSeconds(5 + more), TurnsLeft = 6, LastCompletedAt = Start });
                if (options.BackgroundAnswer > TimeSpan.Zero)
                    conversations.Add(new Conversation { Id = "omniscience-bg-read", Class = AIRouterWorkClass.Background, ReadyAt = Start.AddSeconds(5), TurnsLeft = 6, LastCompletedAt = Start });
                if (options.QuestionEvery > TimeSpan.Zero)
                    conversations.Add(new Conversation { Id = "demiurge-triage", Class = AIRouterWorkClass.OneShot, ReadyAt = Start.AddSeconds(20), TurnsLeft = 1, LastCompletedAt = Start });
                if (options.KlivesEvery > TimeSpan.Zero)
                    conversations.Add(new Conversation { Id = "kliveagent-chat", Class = AIRouterWorkClass.Interactive, ReadyAt = Start.AddSeconds(40), TurnsLeft = 1, LastCompletedAt = Start });

                var slots = new Slot[options.Slots];
                for (int i = 0; i < slots.Length; i++) slots[i] = new Slot();
                var queue = new List<Pending>();

                DateTime end = Start.AddHours(options.Hours);
                int lastK = -1;

                // Each change is followed by letting the queue settle, so the requests see one change at a time and
                // the run does not depend on which thread looked first.
                void Settle()
                {
                    foreach (LimiterClock.Waiter admitted in clock.Settle())
                    {
                        Pending pending = queue.Single(p => ReferenceEquals(p.Request, admitted));
                        queue.Remove(pending);
                        Slot free = Array.Find(slots, s => s.Occupant == null)
                            ?? throw new Xunit.Sdk.XunitException("the limiter admitted more requests than it has slots");
                        int wakes = conversations.Count(c => c.Class == AIRouterWorkClass.Agent && c.TurnsLeft < options.TurnsPerWake);
                        Dispatch(pending, free, providerCache, options, misses, clock.UtcNow, result, wakes);
                    }
                }

                while (clock.UtcNow < end)
                {
                    DateTime now = clock.UtcNow;
                    bool settled = false;

                    // 1. Return finished slots.
                    foreach (Slot slot in slots)
                    {
                        if (slot.Occupant == null || slot.FreeAt > now) continue;
                        Conversation done = slot.Occupant;
                        done.InFlight = false;
                        done.LastCompletedAt = now;
                        done.Served++;
                        done.TurnsLeft--;
                        if (done.Class == AIRouterWorkClass.Agent)
                        {
                            result.CompletedTurns++;
                            bool longTool = options.LongToolShare > 0 && done.TurnsLeft > 0 && rng.NextDouble() < options.LongToolShare;
                            done.ReadyAt = done.TurnsLeft <= 0 ? now + RandomGap(rng, options)
                                : longTool ? now + TimeSpan.FromSeconds(100 * Math.Pow(8, rng.NextDouble())) // 100 s to 13 minutes
                                : now + options.ThinkTime;
                            done.Returning = longTool;
                            done.LastTurnAt = now;
                            if (done.TurnsLeft <= 0) { done.TurnsLeft = options.TurnsPerWake; done.Live = false; }
                        }
                        else if (done.TurnsLeft > 0) done.ReadyAt = now.AddSeconds(5);
                        else
                        {
                            // The next reading, or the next question: another prompt, with nothing to reuse.
                            bool reading = done.Class == AIRouterWorkClass.Background;
                            done.ReadyAt = now + (reading ? TimeSpan.FromMinutes(1)
                                : done.Class == AIRouterWorkClass.Interactive ? options.KlivesEvery : options.QuestionEvery);
                            done.TurnsLeft = reading ? 6 : 1;
                            done.Epoch++;
                            done.LastDispatchAt = null;
                        }

                        slot.Occupant = null;
                        slot.Lease.ReportCacheOutcome(PromptTokens, slot.Hit ? PromptTokens - 1_000 : 0);
                        slot.Lease.Dispose();
                        Settle();
                        settled = true;
                    }

                    foreach (Slot slot in slots)
                    {
                        if (slot.Occupant == null || slot.FirstOutputAt is not { } at || at > now) continue;
                        slot.FirstOutputAt = null;
                        slot.Lease.PrefillIsOver();
                        Settle();
                        settled = true;
                    }

                    // 2. Assemble any turn whose conversation is ready. The rotation decision happens
                    //    HERE, not at dispatch — which is exactly why parking a request cannot undo the
                    //    fact that it was already built as a continuation.
                    foreach (Conversation conversation in conversations)
                    {
                        if (conversation.Queued || conversation.InFlight || conversation.ReadyAt > now) continue;
                        DateTime wantedAt = clock.UtcNow;
                        if (options.WakeBudget && conversation.Class == AIRouterWorkClass.Agent && !conversation.Live)
                        {
                            // Demiurge starts a wake only while the queue's budget for live conversations has room.
                            conversation.WantedWakeAt ??= now;
                            int active = conversations.Count(c => c.Live && (c.Queued || c.InFlight || now - c.LastTurnAt <= TimeSpan.FromMinutes(6)));
                            if (active >= limiter.ConversationBudget()) { conversation.ReadyAt = now.AddSeconds(5); continue; }
                            wantedAt = conversation.WantedWakeAt.Value;
                            conversation.WantedWakeAt = null;
                        }
                        conversation.Live = true;
                        TimeSpan keptOpen = options.LongToolShare == 0 ? Omnipotent.Services.KliveLLM.KliveLLM.BriefSessionIdleLimit
                            : limiter.FillsIdleSlots ? TimeSpan.FromMinutes(14) // only the next wake is a new conversation
                            : Omnipotent.Services.KliveLLM.KliveLLM.EffectiveBriefIdleLimit(meter.EffectiveLifetime());
                        if (conversation.LastDispatchAt is { } last && now - last >= keptOpen)
                        {
                            conversation.Epoch++;              // the client rebuilds the brief
                            conversation.LastDispatchAt = null; // a fresh prefix: nothing to reuse
                        }
                        conversation.Queued = true;
                        var ticket = new AIRouterWorkTicket(conversation.Key, conversation.Class, AIRouterSlotIntent.Turn)
                            { PromptTokens = conversation.Class == AIRouterWorkClass.OneShot ? 350 : null };
                        LimiterClock.Waiter request = clock.Enqueue(limiter, PromptTokens, ticket);
                        queue.Add(new Pending
                        {
                            Conversation = conversation,
                            Request = request,
                            EnqueuedAt = options.WakeBudget && conversation.TurnsLeft == options.TurnsPerWake ? wantedAt : clock.UtcNow,
                            Reusable = conversation.LastDispatchAt.HasValue,
                            Returning = conversation.Returning,
                        });
                        conversation.Returning = false;
                        Settle();
                        settled = true;
                    }

                    // 3. Whatever only the passing of time allows: a reservation or a residency that ran out.
                    if (!settled) Settle();

                    int k = limiter.Describe().WarmCohortSize;
                    if (lastK >= 0 && k != lastK) result.CohortChanges++;
                    lastK = k;

                    DateTime next = NextInstant(clock, end, slots, conversations);
                    if (slots.Count(s => s.Occupant == null) >= 2 && queue.Any(p => p.Conversation.Class == AIRouterWorkClass.Agent))
                        result.IdleSlotSeconds += (next - clock.UtcNow).TotalSeconds;
                    clock.MoveTo(next);
                }

                result.LeastServedConversation = int.MaxValue;
                foreach (Conversation conversation in conversations)
                {
                    TimeSpan silence = end - conversation.LastCompletedAt;
                    if (silence > result.LongestSilence) result.LongestSilence = silence;
                    if (conversation.LastCompletedAt <= Start) result.StarvedConversations++;
                    if (conversation.Served < result.LeastServedConversation)
                        result.LeastServedConversation = conversation.Served;
                }
                result.MeanTurnsPerConversation = (double)result.CompletedTurns / conversations.Count;
                result.FinalK = limiter.Describe().WarmCohortSize;
                var curve = meter.Describe(options.LifetimeByBand);
                result.FinalLifetime = curve.Lifetime;
                result.Curve = $"T_eff={curve.Lifetime.TotalSeconds:0}s ({curve.LifetimeSource}), " +
                    $"S_warm={curve.WarmServiceTime.TotalSeconds:0}s, S_cold={curve.ColdServiceTime.TotalSeconds:0}s, " +
                    $"beta={curve.NonResidentSlotShare:P0}, K={result.FinalK}";
                return result;
            }

            private static void Dispatch(Pending pending, Slot slot, Dictionary<string, DateTime> providerCache,
                SimulationOptions options, Random misses, DateTime now, Result result, int wakesUnderWay)
            {
                Conversation conversation = pending.Conversation;
                string key = conversation.Key;

                bool crowded = options.CrowdedAt > 0 && wakesUnderWay >= options.CrowdedAt;
                bool providerHasIt = providerCache.TryGetValue(key, out DateTime writtenAt)
                    && now - writtenAt <= (crowded ? options.ProviderCacheLifetime / 5 : options.ProviderCacheLifetime);
                bool hit = pending.Reusable && providerHasIt && misses.NextDouble() >= options.RandomMissShare;

                double waited = (now - pending.EnqueuedAt).TotalSeconds;
                if (conversation.Class == AIRouterWorkClass.Background) result.BackgroundWaits.Add(waited);
                if (conversation.Class == AIRouterWorkClass.Interactive) result.KlivesWaits.Add(waited);
                else if (pending.Returning) result.ReturnWaits.Add(waited);
                else if (!pending.Reusable && conversation.Class == AIRouterWorkClass.Agent) result.FirstTurnWaits.Add(waited);

                if (pending.Reusable)
                {
                    if (conversation.Class == AIRouterWorkClass.Agent && !pending.Returning) result.WarmTurnWaits.Add((now - pending.EnqueuedAt).TotalSeconds);
                    result.ReusableSamples++;
                    if (hit) result.ReusableHits++;
                    else if (now - conversation.LastDispatchAt < Omnipotent.Services.KliveLLM.KliveLLM.BriefSessionIdleLimit)
                        result.DeadZoneDispatches++;
                }
                else if (conversation.Class == AIRouterWorkClass.OneShot) result.QuestionWaits.Add((now - pending.EnqueuedAt).TotalSeconds);
                else if (conversation.Class == AIRouterWorkClass.Agent)
                {
                    result.FirstTurns++;
                    result.FirstTurnWaitSeconds += (now - pending.EnqueuedAt).TotalSeconds;
                }
                if (now - pending.EnqueuedAt > TimeSpan.FromSeconds(5)) result.ParkedDispatches++;

                providerCache[key] = now;
                conversation.LastDispatchAt = now;
                conversation.Queued = false;
                conversation.InFlight = true;

                slot.Occupant = conversation;
                slot.Lease = pending.Request.Lease.GetAwaiter().GetResult();
                slot.Hit = hit;
                TimeSpan prefill = hit || conversation.Class == AIRouterWorkClass.OneShot ? TimeSpan.Zero : options.PrefillPenalty;
                slot.FreeAt = now + prefill + conversation.Class switch
                {
                    AIRouterWorkClass.Background => options.BackgroundAnswer,
                    AIRouterWorkClass.OneShot => TimeSpan.FromSeconds(4),
                    _ => options.ServiceSpread == 0 ? options.BaseService
                        : options.BaseService * Math.Pow(5, options.ServiceSpread * (2 * misses.NextDouble() - 1)),
                };
                // Only where other work runs beside the agents: they stream, the rest answers in one piece.
                slot.FirstOutputAt = null;
                if (options.BackgroundAnswer == TimeSpan.Zero) return;
                if (conversation.Class == AIRouterWorkClass.Agent) slot.FirstOutputAt = now + prefill + TimeSpan.FromSeconds(0.5);
                else slot.Lease.AnswerIsBuffered();
            }

            private static DateTime NextInstant(LimiterClock clock, DateTime end, Slot[] slots, List<Conversation> conversations)
            {
                DateTime now = clock.UtcNow;
                DateTime next = end;
                foreach (Slot slot in slots)
                {
                    if (slot.Occupant != null && slot.FreeAt < next) next = slot.FreeAt;
                    if (slot.Occupant != null && slot.FirstOutputAt is { } at && at < next) next = at;
                }
                // The moment a conversation next wants a turn. Without this the clock skips straight
                // over every think-time and idle gap, which silently turns the whole model into noise.
                foreach (Conversation conversation in conversations)
                    if (!conversation.Queued && !conversation.InFlight && conversation.ReadyAt < next) next = conversation.ReadyAt;
                // And the moment the limiter would look at its queue again by itself.
                if (clock.NextLookAt is { } look && look < next) next = look;
                return next > now ? next : now.AddMilliseconds(1);
            }

            private static TimeSpan RandomGap(Random rng, SimulationOptions options)
            {
                double span = (options.MaxIdleGap - options.MinIdleGap).TotalSeconds;
                return options.MinIdleGap + TimeSpan.FromSeconds(rng.NextDouble() * span);
            }
        }
    }
}
