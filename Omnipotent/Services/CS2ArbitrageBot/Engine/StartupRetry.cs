namespace Omnipotent.Services.CS2ArbitrageBot.Engine
{
    /// <summary>
    /// Starts the bot, and tries again when that fails. A failed start used to leave it idle until the next restart of the
    /// whole server (alert "failed to start", 2026-12-27 15:33): no trades followed, nothing sold, nothing bought.
    /// </summary>
    public static class StartupRetry
    {
        /// <summary>Klives hears about it from this many failures in a row (about eight minutes); earlier ones are only logged.</summary>
        public const int AlertFromFailures = 4;
        private static readonly int[] Minutes = { 1, 2, 5, 10 };

        public static TimeSpan DelayAfter(int failures) =>
            TimeSpan.FromMinutes(failures <= Minutes.Length ? Minutes[Math.Max(1, failures) - 1] : 15);

        /// <summary>Runs <paramref name="start"/> until it succeeds; returns how often it failed. Only cancellation stops it.</summary>
        public static async Task<int> RunAsync(Func<Task> start, Func<int, Exception, TimeSpan, Task> failed, Func<TimeSpan, CancellationToken, Task> wait, CancellationToken ct)
        {
            for (int failures = 0; ; )
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await start();
                    return failures;
                }
                catch (Exception ex)
                {
                    ct.ThrowIfCancellationRequested();
                    failures++;
                    var delay = DelayAfter(failures);
                    await failed(failures, ex, delay);
                    await wait(delay, ct);
                }
            }
        }
    }
}
