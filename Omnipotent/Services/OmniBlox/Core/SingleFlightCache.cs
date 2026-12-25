using System.Collections.Concurrent;

namespace Omnipotent.Services.OmniBlox.Core
{
    /// <summary>Too many computations are waiting already, or this one waited too long for its turn; ask again later.</summary>
    public sealed class SingleFlightBusyException : Exception
    {
        public SingleFlightBusyException(string message) : base(message) { }
    }

    /// <summary>
    /// A short-lived cache of expensive results (a compiled world's map report, a render) in which concurrent requests
    /// for one key share a single computation, and only a few computations run at once. The game page asks for the map
    /// report again after every build, and a builder rebuilds every minute or two: each request used to compute its own
    /// copy, so on Oct 24 2026 six to ten identical map reports ran side by side on the 4-core server during a build
    /// cycle and each took three to five minutes. Waiting has a limit too: a caller that hung up cannot be told from one
    /// still waiting, so past <c>maxQueued</c> waiting computations, or after <c>queueFor</c> without a turn, a request is
    /// refused with <see cref="SingleFlightBusyException"/> instead of adding work nobody may be there to see.
    /// </summary>
    public sealed class SingleFlightCache
    {
        private sealed class Entry
        {
            public required DateTime CreatedUtc { get; init; }
            public Lazy<Task<object>> Value { get; set; } = null!; // set before the entry is shared
            /// <summary>When the computation finished (ticks); 0 until then.</summary>
            public long CompletedTicks;
        }

        private readonly TimeSpan keepFor;
        private readonly int maxEntries;
        private readonly SemaphoreSlim work;
        private readonly Func<DateTime> clock;
        private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);
        private readonly int maxQueued;
        private readonly TimeSpan queueFor;
        private readonly bool ageFromCompletion;
        private int computing;
        private int queued;

        /// <param name="ageFromCompletion">
        /// Count <paramref name="keepFor"/> from when a result was ready, not from when it was asked for: with a short life,
        /// a computation that took longer than that would be out of date the moment it finished.
        /// </param>
        public SingleFlightCache(TimeSpan keepFor, int maxEntries, int maxConcurrent, Func<DateTime>? clock = null, int maxQueued = 16, TimeSpan? queueFor = null, bool ageFromCompletion = false)
        {
            this.ageFromCompletion = ageFromCompletion;
            this.maxQueued = maxQueued;
            this.queueFor = queueFor ?? TimeSpan.FromMinutes(2);
            this.keepFor = keepFor;
            this.maxEntries = maxEntries;
            work = new SemaphoreSlim(maxConcurrent, maxConcurrent);
            this.clock = clock ?? (() => DateTime.UtcNow);
        }

        /// <summary>Computations running now (at most the concurrency given).</summary>
        public int Computing => Volatile.Read(ref computing);

        /// <summary>
        /// The cached value for the key, computing it once however many callers ask at the same time. A computation that
        /// throws is not kept: its callers get the exception and the next caller tries again.
        /// </summary>
        /// <param name="keep">Says whether a finished result may be given to later callers too; those already waiting get it either way.</param>
        public Task<T> GetAsync<T>(string key, Func<T> build, Func<T, bool>? keep = null) where T : class =>
            GetCoreAsync(key, () => Task.Run(build), keep);

        /// <summary>
        /// <see cref="GetAsync{T}"/> for a computation that awaits something itself (another cache, say). It holds its place
        /// among the computations while it waits, so what it waits for must never wait for this cache.
        /// </summary>
        public Task<T> GetAwaitedAsync<T>(string key, Func<Task<T>> build, Func<T, bool>? keep = null) where T : class =>
            GetCoreAsync(key, () => Task.Run(build), keep);

        private async Task<T> GetCoreAsync<T>(string key, Func<Task<T>> build, Func<T, bool>? keep) where T : class
        {
            while (true)
            {
                var now = clock();
                var entry = entries.GetOrAdd(key, _ =>
                {
                    var made = new Entry { CreatedUtc = now };
                    made.Value = new Lazy<Task<object>>(() => FillAsync(key, made, build, keep));
                    return made;
                });
                if (entry.Value.IsValueCreated && entry.Value.Value.IsCompleted && now - AgeFrom(entry) >= keepFor)
                {
                    entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
                    continue;
                }
                Trim();
                try
                {
                    return (T)await entry.Value.Value;
                }
                catch
                {
                    entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
                    throw;
                }
            }
        }

        private DateTime AgeFrom(Entry entry) =>
            ageFromCompletion && Interlocked.Read(ref entry.CompletedTicks) is > 0 and var ticks ? new DateTime(ticks, DateTimeKind.Utc) : entry.CreatedUtc;

        private async Task<object> FillAsync<T>(string key, Entry entry, Func<Task<T>> build, Func<T, bool>? keep) where T : class
        {
            var value = await ComputeAsync(build);
            Interlocked.Exchange(ref entry.CompletedTicks, clock().Ticks);
            // Taken out before anyone is answered, so that only those already waiting share it.
            if (keep != null && !keep(value)) entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
            // Large results must not stay in memory just because nobody asks again.
            else if (ageFromCompletion) _ = Task.Delay(keepFor).ContinueWith(_ => entries.TryRemove(new KeyValuePair<string, Entry>(key, entry)), TaskScheduler.Default);
            return value;
        }

        private async Task<T> ComputeAsync<T>(Func<Task<T>> build) where T : class
        {
            if (!work.Wait(0))
            {
                try
                {
                    if (Interlocked.Increment(ref queued) > maxQueued) throw new SingleFlightBusyException("The server is busy with other maps and pictures; try again in a moment.");
                    if (!await work.WaitAsync(queueFor)) throw new SingleFlightBusyException("The server was busy with other maps and pictures for too long; try again in a moment.");
                }
                finally { Interlocked.Decrement(ref queued); }
            }
            Interlocked.Increment(ref computing);
            try
            {
                // Off the caller's thread (see GetAsync): the first caller would otherwise compute inside Lazy's lock.
                return await build();
            }
            finally
            {
                Interlocked.Decrement(ref computing);
                work.Release();
            }
        }

        /// <summary>Drops the oldest finished entries past the limit (running ones stay: someone is waiting on them).</summary>
        private void Trim()
        {
            int over = entries.Count - maxEntries;
            if (over <= 0) return;
            foreach (var stale in entries.Where(kv => kv.Value.Value.IsValueCreated && kv.Value.Value.Value.IsCompleted)
                         .OrderBy(kv => kv.Value.CreatedUtc).Take(over).ToList())
                entries.TryRemove(stale);
        }
    }
}
