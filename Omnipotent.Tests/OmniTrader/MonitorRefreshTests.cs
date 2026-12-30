using Omnipotent.Services.OmniTrader.Data;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// /terminal/monitor serves the last good copy and refreshes in the background (PR #13) inside a
    /// bounded build (45 s aggregate deadline, PR #15). These pin the parts of that behaviour that are
    /// decided inside the cache rather than by the network.
    /// </summary>
    public class MonitorRefreshTests
    {
        private sealed class Answer
        {
            public required string Text { get; init; }
        }

        [Fact]
        public async Task ACacheAnswerIsSharedByConcurrentCallersAndCarriesItsAge()
        {
            var cache = new TtlCache();
            int builds = 0;
            var gate = new TaskCompletionSource();
            async Task<Answer?> Build()
            {
                Interlocked.Increment(ref builds);
                await gate.Task;
                return new Answer { Text = "ok" };
            }
            var calls = Enumerable.Range(0, 8)
                .Select(_ => cache.GetOrAddAsync<Answer>("k", TimeSpan.FromSeconds(20), Build))
                .ToArray();
            gate.SetResult();
            var answers = await Task.WhenAll(calls);
            Assert.Equal(1, builds);
            Assert.All(answers, a => Assert.Same(answers[0], a));
            Assert.True(cache.TryGetStale<Answer>("k", out var stale, out var age));
            Assert.Same(answers[0], stale);
            Assert.True(age < TimeSpan.FromSeconds(5), $"age {age}");
        }

        [Fact]
        public async Task ABuildThatSaysNoIsAnsweredButNotStored()
        {
            var cache = new TtlCache();
            var complete = new Answer { Text = "complete" };
            var first = await cache.GetOrAddAsync<Answer>("k", TimeSpan.FromSeconds(1), () =>
                Task.FromResult<(Answer?, bool)>((complete, true)));
            Assert.Same(complete, first);

            await Task.Delay(TimeSpan.FromMilliseconds(1100)); // past the TTL

            // A build cut short answers this caller and leaves the complete copy in place.
            var partial = new Answer { Text = "partial" };
            var cut = await cache.GetOrAddAsync<Answer>("k", TimeSpan.FromSeconds(20), () =>
                Task.FromResult<(Answer?, bool)>((partial, false)));
            Assert.Same(partial, cut);
            Assert.True(cache.TryGetStale<Answer>("k", out var stored, out _));
            Assert.Same(complete, stored);
        }

        [Fact]
        public async Task EveryCallerOfACutShortBuildSeesTheSameDecision()
        {
            var cache = new TtlCache();
            var partial = new Answer { Text = "partial" };
            var gate = new TaskCompletionSource();
            int builds = 0;
            async Task<(Answer? Value, bool Store)> Build()
            {
                Interlocked.Increment(ref builds);
                await gate.Task;
                return (partial, false);
            }
            var first = cache.GetOrAddAsync<Answer>("k", TimeSpan.FromSeconds(20), Build);
            var second = cache.GetOrAddAsync<Answer>("k", TimeSpan.FromSeconds(20), Build);
            gate.SetResult();
            Assert.Same(partial, await first);
            Assert.Same(partial, await second);
            Assert.Equal(1, builds);
            Assert.False(cache.TryGetStale<Answer>("k", out _));
        }

        [Fact]
        public async Task AFailedBuildKeepsServingTheLastGoodAnswer()
        {
            var cache = new TtlCache();
            var good = new Answer { Text = "good" };
            Assert.Same(good, await cache.GetOrAddAsync<Answer>("k", TimeSpan.FromSeconds(1), () => Task.FromResult<Answer?>(good)));
            await Task.Delay(TimeSpan.FromMilliseconds(1100));
            var answer = await cache.GetOrAddAsync<Answer>("k", TimeSpan.FromSeconds(20), () => Task.FromResult<Answer?>(null));
            Assert.Same(good, answer);
        }

        [Fact]
        public void ACachedMonitorIsServedInsideTheCapAndRefreshedOnlyPastTheWindow()
        {
            Assert.Equal((false, false), DataHub.ServeMonitorFromCache(DataHub.MonitorStaleCap + TimeSpan.FromSeconds(1)));
            Assert.Equal((false, false), DataHub.ServeMonitorFromCache(DataHub.MonitorStaleCap));
            Assert.Equal((true, false), DataHub.ServeMonitorFromCache(TimeSpan.FromSeconds(5)));
            Assert.Equal((true, true), DataHub.ServeMonitorFromCache(TimeSpan.FromSeconds(60)));
            Assert.Equal((true, true), DataHub.ServeMonitorFromCache(DataHub.MonitorStaleCap - TimeSpan.FromSeconds(1)));
        }

        [Fact]
        public void TheMonitorBuildIsBoundedAtFortyFiveSecondsAndTheStaleCapIsMinutesNotHours()
        {
            Assert.Equal(TimeSpan.FromSeconds(45), DataHub.MonitorDeadline);
            Assert.InRange(DataHub.MonitorStaleCap, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(30));
        }
    }
}
