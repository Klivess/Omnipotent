using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>Klives writes to a Commander whose model call already waits as ordinary work: that call goes first.
    /// Never more than three calls run, and nobody else's place changes.</summary>
    public class AIRouterRaiseSessionTests
    {
        private const string Session = "demiurge-commander-s1";
        private readonly LimiterClock clock = new();

        private static AIRouterWorkTicket Ticket(string key, AIRouterWorkClass cls = AIRouterWorkClass.Agent,
            AIRouterSlotIntent intent = AIRouterSlotIntent.Turn) => new(key, cls, intent);

        private AIRouterFairUseLimiter Limiter(AIRouterSchedulerMode mode = AIRouterSchedulerMode.Fifo)
        {
            var meter = new PrefixSurvivalMeter();
            for (int i = 0; i < PrefixSurvivalMeter.MinSamplesToSchedule; i++)
                meter.RecordOutcome($"earlier-{i}", null, 50_000, 0, wasResident: false, outsideCohort: false, TimeSpan.Zero, clock.UtcNow);
            var limiter = new AIRouterFairUseLimiter(3, 240, 10_000_000, clock.Now, clock.DelayAsync, meter);
            limiter.SetMode(mode);
            return limiter;
        }

        private static async Task<List<AIRouterFairUseLease>> FillAsync(AIRouterFairUseLimiter limiter)
        {
            var busy = new List<AIRouterFairUseLease>();
            for (int i = 0; i < 3; i++)
                busy.Add(await limiter.AcquireAsync(1_000, Ticket($"busy-{i}", AIRouterWorkClass.Interactive)).WaitAsync(TimeSpan.FromSeconds(10)));
            return busy;
        }

        [Theory]
        [InlineData(AIRouterSchedulerMode.Fifo)]
        [InlineData(AIRouterSchedulerMode.Enforce)]
        public async Task ACallThatAlreadyWaits_GoesFirst(AIRouterSchedulerMode mode)
        {
            var limiter = Limiter(mode);
            var busy = await FillAsync(limiter);
            var others = Enumerable.Range(0, 4).Select(i => clock.Enqueue(limiter, 1_000, Ticket($"demiurge-commander-s1{i}#e|m"))).ToList();
            var commander = clock.Enqueue(limiter, 1_000, Ticket(Session + "#e|m"));
            Assert.Empty(clock.Settle());

            limiter.RaiseSession(Session);
            Assert.Empty(clock.Settle()); // no fourth call
            Assert.Equal(3, limiter.Describe().InFlight);

            busy[0].Dispose();
            Assert.Same(commander, Assert.Single(clock.Settle()));
            var lease = await commander.Lease;
            Assert.Equal(AIRouterWorkClass.Interactive, lease.Info.Class);
            Assert.All(others, o => Assert.False(o.Lease.IsCompleted)); // the session is compared whole
            lease.Dispose();
            foreach (var one in busy.Skip(1)) one.Dispose();
            await DrainAsync(others);
            Assert.Equal(0, limiter.Describe().InFlight);
        }

        private async Task DrainAsync(List<LimiterClock.Waiter> waiting)
        {
            for (int i = 0; i < 100 && waiting.Count > 0; i++)
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                foreach (var one in clock.Settle()) { (await one.Lease).Dispose(); waiting.Remove(one); }
            }
            Assert.Empty(waiting);
        }

        [Fact]
        public async Task WithTheSwitchOff_ItKeepsItsTurn()
        {
            var limiter = Limiter();
            limiter.SetRaiseForKlives(false);
            var busy = await FillAsync(limiter);
            var other = clock.Enqueue(limiter, 1_000, Ticket("other#e|m"));
            var commander = clock.Enqueue(limiter, 1_000, Ticket(Session + "#e|m"));
            limiter.RaiseSession(Session);
            busy[0].Dispose();
            Assert.Same(other, Assert.Single(clock.Settle()));
            busy[1].Dispose();
            Assert.Same(commander, Assert.Single(clock.Settle()));
            Assert.Equal(AIRouterWorkClass.Agent, (await commander.Lease).Info.Class);
        }

        [Fact]
        public async Task ItTakesTheSlotKeptForHim()
        {
            var limiter = Limiter();
            limiter.EngageInteractiveReserve("chat", TimeSpan.FromMinutes(3));
            for (int i = 0; i < 2; i++) await limiter.AcquireAsync(1_000, Ticket($"worker-{i}")).WaitAsync(TimeSpan.FromSeconds(10));
            var commander = clock.Enqueue(limiter, 1_000, Ticket(Session + "#e|m"));
            Assert.Empty(clock.Settle());

            limiter.RaiseSession(Session);

            Assert.Same(commander, Assert.Single(clock.Settle()));
            Assert.Equal(3, limiter.Describe().InFlight);
        }

        [Fact]
        public async Task ACallAskedAfterwards_AndItsRetry_AreRaisedUntilTheMessageWasRead()
        {
            var limiter = Limiter();
            limiter.RaiseSession(Session); // its prompt is still being built
            foreach (var intent in new[] { AIRouterSlotIntent.Turn, AIRouterSlotIntent.Retry })
            {
                int raised = 0;
                using var lease = await limiter.AcquireAsync(1_000, Ticket(Session + "#e|m", intent: intent), default, () => raised++);
                Assert.Equal((AIRouterWorkClass.Interactive, 1), (lease.Info.Class, raised));
            }
            limiter.LowerSession(Session);
            using var next = await limiter.AcquireAsync(1_000, Ticket(Session + "#e|m"), default, () => throw new InvalidOperationException("raised"));
            Assert.Equal(AIRouterWorkClass.Agent, next.Info.Class);
        }
    }
}
