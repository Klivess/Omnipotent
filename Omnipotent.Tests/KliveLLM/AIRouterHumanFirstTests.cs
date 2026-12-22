using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>
    /// A request Klives is waiting on goes ahead of the fleet's background turns in every scheduler mode.
    /// Fifo switches off the cache-aware machinery; it must not also turn a reply to him into the back of
    /// a queue that dozens of agent turns joined first.
    /// </summary>
    public class AIRouterHumanFirstTests
    {
        [Fact]
        public async Task InFifoMode_AnInteractiveRequestTakesTheNextFreeSlotAheadOfEarlierAgentTurns()
        {
            var clock = new LimiterClock();
            var limiter = new AIRouterFairUseLimiter(maxParallelRequests: 3, nowUtc: clock.Now, delay: clock.DelayAsync);
            Assert.Equal("Fifo", limiter.Describe().Mode);
            var held = new List<AIRouterFairUseLease>();
            for (int i = 0; i < 3; i++)
                held.Add(await limiter.AcquireAsync(10, Ticket($"demiurge-agent-{i}", AIRouterWorkClass.Agent)));

            var earlierAgent = clock.Enqueue(limiter, 10, Ticket("demiurge-agent-x", AIRouterWorkClass.Agent));
            var klives = clock.Enqueue(limiter, 10, Ticket("demiurge-commander-p#1", AIRouterWorkClass.Interactive));
            Assert.Empty(clock.Settle());

            held[0].Dispose();
            Assert.Same(klives, Assert.Single(clock.Settle())); // arrival order did not win over a waiting human

            (await klives.Lease).Dispose();
            Assert.Same(earlierAgent, Assert.Single(clock.Settle()));
            (await earlierAgent.Lease).Dispose();
            held[1].Dispose();
            held[2].Dispose();
        }

        [Fact]
        public async Task InFifoMode_BackgroundWorkKeepsArrivalOrderAmongItself()
        {
            var clock = new LimiterClock();
            var limiter = new AIRouterFairUseLimiter(maxParallelRequests: 1, nowUtc: clock.Now, delay: clock.DelayAsync);
            var holder = await limiter.AcquireAsync(10, Ticket("demiurge-agent-0", AIRouterWorkClass.Agent));
            var first = clock.Enqueue(limiter, 10, Ticket("demiurge-agent-1", AIRouterWorkClass.Agent));
            var second = clock.Enqueue(limiter, 10, Ticket("demiurge-agent-2", AIRouterWorkClass.OneShot));
            Assert.Empty(clock.Settle());

            holder.Dispose();
            Assert.Same(first, Assert.Single(clock.Settle()));
            (await first.Lease).Dispose();
            Assert.Same(second, Assert.Single(clock.Settle()));
            (await second.Lease).Dispose();
        }

        private static AIRouterWorkTicket Ticket(string key, AIRouterWorkClass cls) => new(key, cls, AIRouterSlotIntent.Turn);
    }
}
