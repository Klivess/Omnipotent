using Omnipotent.Data_Handling;

namespace Omnipotent.Tests.DataHandling
{
    /// <summary>
    /// The shared memo behind /klivellm/overview (and usable by the other page memos): Klives' review of
    /// PR #19 and PR #20 found that a semaphore sized to the processor count let eight simultaneous first
    /// requests run the build eight times. These tests pin the three properties the review asked for:
    /// ONE build per key however many callers ask at once, a value served from memory that reports when
    /// it was built (not the current clock), and a failure that is not remembered.
    /// </summary>
    public sealed class SingleFlightMemoTests
    {
        private sealed record Page(string Text);

        private static (SingleFlightMemo<Page> memo, Func<DateTime> clock, Action<TimeSpan> advance) WithClock(int maxEntries = 64)
        {
            var now = new DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);
            DateTime Clock() => now;
            return (new SingleFlightMemo<Page>(TimeSpan.FromSeconds(30), maxEntries, Clock), Clock, by => now += by);
        }

        [Fact]
        public async Task EightSimultaneousFirstRequests_RunOneBuild()
        {
            var (memo, _, _) = WithClock();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int built = 0;
            const int callers = 8;

            var asks = Enumerable.Range(0, callers).Select(_ => Task.Run(async () =>
                await memo.GetOrBuildAsync("page", async () =>
                {
                    Interlocked.Increment(ref built);
                    await gate.Task;
                    return new Page("one");
                }))).ToList();

            // Every caller is inside GetOrBuildAsync before the build is allowed to finish.
            for (int i = 0; i < 500 && memo.Count == 0; i++) await Task.Delay(10);
            await Task.Delay(100);
            gate.SetResult();
            var answers = await Task.WhenAll(asks);

            Assert.Equal(1, built);
            Assert.Equal(1, memo.Builds);
            Assert.All(answers, a => Assert.Equal("one", a.Value.Text));
            Assert.All(answers, a => Assert.Equal(answers[0].BuiltUtc, a.BuiltUtc));
        }

        [Fact]
        public async Task ADifferentKey_BuildsWhileTheFirstIsStillRunning()
        {
            var (memo, _, _) = WithClock();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var slow = memo.GetOrBuildAsync("slow", async () => { await gate.Task; return new Page("slow"); });
            for (int i = 0; i < 500 && memo.Count == 0; i++) await Task.Delay(10);

            var other = await memo.GetOrBuildAsync("other", () => Task.FromResult(new Page("other"))).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("other", other.Value.Text);

            gate.SetResult();
            Assert.Equal("slow", (await slow).Value.Text);
            Assert.Equal(2, memo.Builds);
        }

        [Fact]
        public async Task ARepeatInsideTheLife_IsAnsweredFromMemory_WithTheTimeItWasBuilt()
        {
            var (memo, clock, advance) = WithClock();
            var first = await memo.GetOrBuildAsync("page", () => Task.FromResult(new Page("one")));
            Assert.Equal(clock(), first.BuiltUtc);

            advance(TimeSpan.FromSeconds(10));
            var second = await memo.GetOrBuildAsync("page", () => Task.FromResult(new Page("two")));

            Assert.Equal(1, memo.Builds);
            Assert.Equal("one", second.Value.Text);
            // The time beside the value is when it was built, not when it was served.
            Assert.Equal(first.BuiltUtc, second.BuiltUtc);
            Assert.NotEqual(clock(), second.BuiltUtc);
        }

        [Fact]
        public async Task AfterTheLife_TheValueIsBuiltAgain_AndTheNewBuildTimeIsReported()
        {
            var (memo, clock, advance) = WithClock();
            var first = await memo.GetOrBuildAsync("page", () => Task.FromResult(new Page("one")));

            advance(TimeSpan.FromSeconds(30));
            clock(); // the clock reads the advanced time
            var second = await memo.GetOrBuildAsync("page", () => Task.FromResult(new Page("two")));

            Assert.Equal(2, memo.Builds);
            Assert.Equal("two", second.Value.Text);
            Assert.True(second.BuiltUtc > first.BuiltUtc);
        }

        [Fact]
        public async Task AFailedBuild_IsNotRemembered_AndTheNextCallerStartsAFreshOne()
        {
            var (memo, _, _) = WithClock();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                memo.GetOrBuildAsync("page", () => Task.FromException<Page>(new InvalidOperationException("nope"))));

            var answer = await memo.GetOrBuildAsync("page", () => Task.FromResult(new Page("fine")));
            Assert.Equal("fine", answer.Value.Text);
            Assert.Equal(2, memo.Builds);
            Assert.Equal(1, memo.Count);
        }

        [Fact]
        public async Task PastTheLimit_TheOldestBuiltKeysAreDropped()
        {
            var (memo, _, advance) = WithClock(maxEntries: 2);
            await memo.GetOrBuildAsync("a", () => Task.FromResult(new Page("a")));
            advance(TimeSpan.FromSeconds(1));
            await memo.GetOrBuildAsync("b", () => Task.FromResult(new Page("b")));
            advance(TimeSpan.FromSeconds(1));
            await memo.GetOrBuildAsync("c", () => Task.FromResult(new Page("c")));

            Assert.Equal(2, memo.Count);
            // "a" was the oldest and is gone: asking again builds it anew.
            int before = memo.Builds;
            await memo.GetOrBuildAsync("a", () => Task.FromResult(new Page("a2")));
            Assert.Equal(before + 1, memo.Builds);
        }

        [Fact]
        public async Task ValuesBuiltAtTheSameTimeForDifferentKeys_AreKeptApart()
        {
            var (memo, _, _) = WithClock();
            var a = await memo.GetOrBuildAsync("a", () => Task.FromResult(new Page("a")));
            var b = await memo.GetOrBuildAsync("b", () => Task.FromResult(new Page("b")));
            Assert.Equal("a", a.Value.Text);
            Assert.Equal("b", b.Value.Text);
            Assert.Equal(2, memo.Builds);
        }
    }
}
