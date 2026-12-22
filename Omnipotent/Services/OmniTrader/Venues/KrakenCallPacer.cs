using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.OmniTrader.Venues
{
    /// <summary>
    /// Spaces out the firm's private reads at Kraken. Every read adds one to a counter kept per key, which holds
    /// 15 to 20 and drains at 0.33 to 1 a second depending on the account's tier; above that Kraken refuses the
    /// call, and the live sessions trading on the same key are refused with it. So a burst is let through that
    /// leaves them room, then a read a second, and a read every three seconds for a minute after a refusal.
    /// Orders and cancels do not add to the counter and never wait for a turn.
    /// </summary>
    internal sealed class KrakenCallPacer
    {
        private const double Burst = 10, PerSecond = 1, PerSecondOnceRefused = 1 / 3.0;
        private const int Retries = 2;
        private static readonly TimeSpan SlowFor = TimeSpan.FromMinutes(1), OrderRetryWait = TimeSpan.FromSeconds(3);
        // However many are queued, a read goes after this long.
        private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(20);

        private readonly Func<DateTime> clock;
        private readonly Func<TimeSpan, CancellationToken, Task> delay;
        private readonly object sync = new();
        private double left = Burst;
        private DateTime countedUtc = DateTime.MinValue, slowUntilUtc = DateTime.MinValue;

        /// <param name="clock">Replaced, with <paramref name="delay"/>, only by tests.</param>
        public KrakenCallPacer(Func<DateTime>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
        {
            this.clock = clock ?? (() => DateTime.UtcNow);
            this.delay = delay ?? Task.Delay;
        }

        /// <summary>A read, in its turn. One refused for the call rate is asked again; the last answer is returned as it is.</summary>
        public async Task<JObject> ReadAsync(Func<Task<JObject>> read, CancellationToken ct)
        {
            for (int attempt = 0; ; attempt++)
            {
                var wait = Take();
                if (wait > TimeSpan.Zero) await delay(wait, ct);
                var answer = await read();
                if (!IsRateLimit(answer)) return answer;
                NoteRefused();
                if (attempt == Retries) return answer;
            }
        }

        /// <summary>An order or cancel, at once. One refused for the call rate did nothing and is sent again.</summary>
        public async Task<T> OrderAsync<T>(Func<Task<T>> send, Func<T, bool> refusedForRate)
        {
            for (int attempt = 0; ; attempt++)
            {
                var answer = await send();
                if (!refusedForRate(answer)) return answer;
                NoteRefused();
                if (attempt == Retries) return answer;
                // Not cancelled by the caller: the refusal is a definite answer and must not turn into an unknown one.
                await delay(OrderRetryWait, CancellationToken.None);
            }
        }

        public static bool IsRateLimit(string? error) => error?.Contains("Rate limit exceeded", StringComparison.OrdinalIgnoreCase) == true;

        public static bool IsRateLimit(JObject? answer) => answer?["error"] is JArray errors && errors.Any(e => IsRateLimit((string?)e));

        /// <summary>Takes a turn and returns how long until it comes.</summary>
        private TimeSpan Take()
        {
            lock (sync)
            {
                double rate = Refill();
                left = Math.Max(left - 1, -LongestWait.TotalSeconds * rate);
                return left >= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(-left / rate);
            }
        }

        private void NoteRefused()
        {
            lock (sync)
            {
                Refill();
                left = Math.Min(left, 0);
                slowUntilUtc = clock() + SlowFor;
            }
        }

        // Call under the lock.
        private double Refill()
        {
            var now = clock();
            double rate = now < slowUntilUtc ? PerSecondOnceRefused : PerSecond;
            if (now > countedUtc) left = Math.Min(Burst, left + (now - countedUtc).TotalSeconds * rate);
            countedUtc = now;
            return rate;
        }
    }
}
