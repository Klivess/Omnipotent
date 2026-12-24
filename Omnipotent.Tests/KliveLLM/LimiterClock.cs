using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>
    /// Time for an <see cref="AIRouterFairUseLimiter"/> that only the test moves. A queued request asks the limiter's
    /// delay for its next look at the queue, and here that delay ends only when the test ends it. So the test can make
    /// every queued request look again and know when it has, instead of sleeping and hoping it did.
    /// </summary>
    internal sealed class LimiterClock
    {
        /// <summary>Only decides how long a request that stopped looking takes to fail the test.</summary>
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

        private readonly object sync = new();
        private readonly List<Waiter> waiters = new();
        private readonly List<(DateTime Due, TaskCompletionSource Done)> timers = new();
        private DateTime now;
        private TaskCompletionSource tick = NewTick();

        internal LimiterClock(DateTime? start = null) => now = start ?? new DateTime(2026, 9, 14, 0, 0, 0, DateTimeKind.Utc);

        internal DateTime UtcNow { get { lock (sync) return now; } }

        internal Func<DateTime> Now => () => UtcNow;

        internal void Advance(TimeSpan by) { lock (sync) now += by; EndTimers(); }

        internal void MoveTo(DateTime to) { lock (sync) now = to; EndTimers(); }

        /// <summary>Ends every delay that belongs to no request in this queue (the limiter's own timers) and is over by
        /// now. What each one does is done when this returns: nothing is left to another thread.</summary>
        private void EndTimers()
        {
            while (true)
            {
                TaskCompletionSource done;
                lock (sync)
                {
                    int i = timers.FindIndex(t => t.Due <= now);
                    if (i < 0) return;
                    done = timers[i].Done;
                    timers.RemoveAt(i);
                }
                // xunit's context would send the continuation to another thread.
                var context = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(null);
                try { done.TrySetResult(); }
                finally { SynchronizationContext.SetSynchronizationContext(context); }
            }
        }

        /// <summary>One request in the limiter's queue. Its token is how a call to the delay says whose it is.</summary>
        internal sealed class Waiter
        {
            private readonly CancellationTokenSource source = new();
            internal Task<AIRouterFairUseLease> Lease = null!;
            internal int Looks;
            /// <summary>When the limiter would look at this request again if nothing happened before.</summary>
            internal DateTime NextLookAt;
            internal CancellationToken Token => source.Token;
        }

        /// <summary>The limiter's <c>delay</c>.</summary>
        internal Task DelayAsync(TimeSpan span, CancellationToken cancellationToken)
        {
            lock (sync)
            {
                Waiter? waiter = waiters.Find(w => w.Token == cancellationToken);
                if (waiter == null)
                {
                    var done = new TaskCompletionSource();
                    timers.Add((now + span, done));
                    return done.Task.WaitAsync(cancellationToken);
                }
                waiter.Looks++;
                waiter.NextLookAt = now + span;
                Monitor.PulseAll(sync);
                return tick.Task.WaitAsync(cancellationToken);
            }
        }

        internal Waiter Enqueue(AIRouterFairUseLimiter limiter, long estimatedTokens, AIRouterWorkTicket ticket)
        {
            var waiter = new Waiter();
            lock (sync)
            {
                // No two requests join the queue at the same instant, so which came first is never a tie.
                now += TimeSpan.FromMilliseconds(1);
                waiter.NextLookAt = now;
                waiters.Add(waiter);
            }
            waiter.Lease = limiter.AcquireAsync(estimatedTokens, ticket, waiter.Token);
            waiter.Lease.ContinueWith(_ => { lock (sync) Monitor.PulseAll(sync); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return waiter;
        }

        /// <summary>
        /// Lets every queued request look at the queue until looking again changes nothing, and returns the ones
        /// admitted meanwhile. The first look after the last admission can have begun before it, so quiet means three
        /// rounds in a row (three is also how many looks the warm cohort needs before it grows).
        /// </summary>
        internal IReadOnlyList<Waiter> Settle()
        {
            var admitted = new List<Waiter>();
            for (int quiet = 0; quiet < 3;)
            {
                lock (sync)
                {
                    var done = waiters.Where(w => w.Lease.IsCompleted).ToList();
                    if (done.Count > 0)
                    {
                        quiet = 0;
                        waiters.RemoveAll(done.Contains);
                        admitted.AddRange(done);
                    }
                    if (waiters.Count == 0) break;

                    var looksBefore = waiters.Select(w => w.Looks).ToArray();
                    TaskCompletionSource ended = tick;
                    tick = NewTick();
                    ended.TrySetResult();
                    var giveUp = DateTime.UtcNow + Patience;
                    while (waiters.Where((w, i) => !w.Lease.IsCompleted && w.Looks == looksBefore[i]).Any())
                        if (!Monitor.Wait(sync, Patience) || DateTime.UtcNow > giveUp)
                            throw new Xunit.Sdk.XunitException("A queued request never looked at the queue again.");
                    if (!waiters.Any(w => w.Lease.IsCompleted)) quiet++;
                }
            }
            return admitted;
        }

        /// <summary>The next moment the limiter would look at any queued request by itself.</summary>
        internal DateTime? NextLookAt
        {
            get
            {
                lock (sync)
                    return waiters.Count == 0 ? null : waiters.Select(w => w.NextLookAt).Concat(timers.Select(t => t.Due)).Min();
            }
        }

        private static TaskCompletionSource NewTick() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
