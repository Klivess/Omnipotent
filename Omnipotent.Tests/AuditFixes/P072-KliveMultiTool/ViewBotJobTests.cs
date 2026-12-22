using Omnipotent.Services.KliveMultiTool;
using Omnipotent.Services.KliveMultiTool.Tools;
using MultiTool = Omnipotent.Services.KliveMultiTool.KliveMultiTool;

namespace Omnipotent.Tests.AuditFixes.P072KliveMultiTool
{
    public class ViewBotJobTests
    {
        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

        [Fact]
        public async Task CancellingARun_StartsNoFurtherViews()
        {
            var bot = new YoutubeViewBot();
            using var cts = new CancellationTokenSource();
            int launches = 0;

            var run = bot.RunViews(500, 5, async (_, ct) =>
            {
                Interlocked.Increment(ref launches);
                await Task.Delay(Timeout.Infinite, ct);
                return true;
            }, cts.Token);

            Assert.Equal(5, launches);
            Assert.Equal(5, bot.ActiveInstances);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Limit));
            Assert.Equal(5, launches);
            Assert.Equal(0, bot.ActiveInstances);
            Assert.Equal(0, bot.FailedViews);
            Assert.StartsWith("Cancelled", bot.Status);
        }

        [Fact]
        public async Task ARunWatchesEveryViewOnce_WithinItsConcurrency()
        {
            var bot = new YoutubeViewBot();
            var seen = new int[200];
            int active = 0, peak = 0;
            object gate = new();

            var summary = await bot.RunViews(200, 7, async (index, _) =>
            {
                lock (gate) peak = Math.Max(peak, ++active);
                Interlocked.Increment(ref seen[index]);
                await Task.Yield();
                lock (gate) active--;
                return index % 10 != 0;
            }, CancellationToken.None).WaitAsync(Limit);

            Assert.All(seen, times => Assert.Equal(1, times));
            Assert.InRange(peak, 1, 7);
            Assert.Equal("Done — 180 succeeded, 20 failed", summary);
            Assert.Equal(summary, bot.Status);
        }

        [Fact]
        public async Task ASecondRun_LeavesTheFirstOnesCountsAlone()
        {
            var bot = new YoutubeViewBot();
            var release = new TaskCompletionSource<bool>();
            using var cts = new CancellationTokenSource();

            var first = bot.RunViews(3, 1, (index, _) => index == 0 ? Task.FromResult(true) : release.Task, CancellationToken.None);
            var second = bot.RunViews(4, 2, async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return true; }, cts.Token);
            Assert.Equal(3, bot.ActiveInstances);
            Assert.Equal("Running — 1/7 complete", bot.Status);

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Limit));
            Assert.Equal("Running — 1/3 complete", bot.Status);

            release.SetResult(true);
            Assert.Equal("Done — 3 succeeded, 0 failed", await first.WaitAsync(Limit));
            Assert.Equal(0, bot.ActiveInstances);
        }

        [Fact]
        public async Task AnAbsurdViewCount_IsRefused()
        {
            var result = await new YoutubeViewBot().RunViewBot("https://www.youtube.com/watch?v=x", 100_000_000);
            Assert.False(result.Success);
            Assert.Contains(YoutubeViewBot.MaxViewCount.ToString(), result.ErrorMessage);
        }

        [Fact]
        public async Task JobsOfOneTool_EachKeepTheirOwnToken()
        {
            var host = new MultiTool();
            var tool = new TokenTool();
            var descriptor = new KliveToolFunctionDescriptor
            {
                Name = "Wait",
                OwnerTool = tool,
                MethodInfo = typeof(TokenTool).GetMethod(nameof(TokenTool.Wait))!
            };
            KliveToolJob a = new(), b = new();

            var runA = host.RunJobAsync(a, descriptor, new());
            var runB = host.RunJobAsync(b, descriptor, new());
            Assert.False(tool.TokenHere.CanBeCanceled); // nothing leaks to a caller outside the jobs
            tool.Started.SetResult();
            await tool.BothRead.Task.WaitAsync(Limit);

            a.Cancel();
            await runA.WaitAsync(Limit);
            Assert.Equal(KliveToolJobStatus.Cancelled, a.Status);
            Assert.False(runB.IsCompleted);
            Assert.Equal(KliveToolJobStatus.Running, b.Status);

            b.Cancel();
            await runB.WaitAsync(Limit);
            Assert.Equal(KliveToolJobStatus.Cancelled, b.Status);
        }

        public class TokenTool : KliveTool
        {
            public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly TaskCompletionSource BothRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int read;

            public CancellationToken TokenHere => JobCancellationToken;

            // Reads the token only after an await, as the view bot does.
            public async Task<KliveToolResult> Wait()
            {
                await Started.Task;
                var token = JobCancellationToken;
                if (Interlocked.Increment(ref read) == 2) BothRead.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return KliveToolResult.Ok("");
            }
        }
    }
}
