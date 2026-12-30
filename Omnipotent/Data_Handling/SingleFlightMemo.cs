using System.Collections.Concurrent;

namespace Omnipotent.Data_Handling
{
    /// <summary>
    /// A short-lived memo of a rendered answer in which every caller asking for the same key at the same
    /// time shares ONE build.
    ///
    /// Klives' review of PR #19 and PR #20 (2026-12-25) found that both memos gated the build behind a
    /// semaphore sized to the processor count and re-checked the cache inside it, so eight simultaneous
    /// first requests for one key ran the build eight times on a 24-processor machine. Here the build
    /// lives in one <see cref="Lazy{T}"/> per key: the second caller awaits the first caller's build
    /// instead of starting its own. The gate is per key, not global -- two different keys build side by
    /// side.
    ///
    /// The answer carries the time the value was built (<see cref="Memoised.BuiltUtc"/>) because a
    /// payload served from memory must report that time beside its data, not the current clock, or it
    /// claims to be fresher than it is (same review, point 2).
    ///
    /// A build that throws is not remembered: its callers get the exception and the next caller starts
    /// a fresh build. The memo is memory-only and bounded by <c>maxEntries</c>.
    /// </summary>
    public sealed class SingleFlightMemo<T> where T : class
    {
        /// <summary>A value from the memo and the time (UTC) its build finished.</summary>
        public readonly record struct Memoised(T Value, DateTime BuiltUtc);

        private sealed class Entry
        {
            public DateTime CreatedUtc { get; init; }
            public Lazy<Task<T>> Build { get; set; } = null!;
            /// <summary>When the build finished (UTC ticks); 0 while it is still running or after it failed.</summary>
            public long BuiltTicks;
        }

        private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);
        private readonly TimeSpan keepFor;
        private readonly int maxEntries;
        private readonly Func<DateTime> clock;
        private int builds;

        /// <param name="keepFor">How long a finished value may be given to later callers, counted from when it was ready.</param>
        /// <param name="maxEntries">The most keys kept; the oldest built are dropped past it.</param>
        /// <param name="clock">The clock, for tests.</param>
        public SingleFlightMemo(TimeSpan keepFor, int maxEntries = 64, Func<DateTime>? clock = null)
        {
            this.keepFor = keepFor;
            this.maxEntries = Math.Max(1, maxEntries);
            this.clock = clock ?? (() => DateTime.UtcNow);
        }

        /// <summary>Builds that actually ran (one per key per expiry), for tests and the health line.</summary>
        public int Builds => Volatile.Read(ref builds);

        /// <summary>Keys currently held (running or finished and unexpired), for tests.</summary>
        public int Count => entries.Count;

        /// <summary>
        /// The value for the key: the one already built if it is younger than <c>keepFor</c>, otherwise
        /// ONE build shared by every caller who asks for that key while it runs.
        /// </summary>
        public async Task<Memoised> GetOrBuildAsync(string key, Func<Task<T>> build)
        {
            while (true)
            {
                var entry = entries.GetOrAdd(key, _ => MakeEntry(key, build));

                // Finished and past its life: drop it and look again, so one caller rebuilds and the
                // rest share that build.
                long builtTicks = Volatile.Read(ref entry.BuiltTicks);
                if (builtTicks != 0 && (clock() - new DateTime(builtTicks, DateTimeKind.Utc)) >= keepFor)
                {
                    entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
                    continue;
                }

                Trim();
                var value = await entry.Build.Value.ConfigureAwait(false);
                return new Memoised(value, new DateTime(Volatile.Read(ref entry.BuiltTicks), DateTimeKind.Utc));
            }
        }

        private Entry MakeEntry(string key, Func<Task<T>> build)
        {
            var entry = new Entry { CreatedUtc = clock() };
            entry.Build = new Lazy<Task<T>>(() => RunAsync(key, entry, build), LazyThreadSafetyMode.ExecutionAndPublication);
            return entry;
        }

        private async Task<T> RunAsync(string key, Entry entry, Func<Task<T>> build)
        {
            Interlocked.Increment(ref builds);
            try
            {
                // Off the caller's thread: the first caller would otherwise build inside Lazy's lock.
                var value = await Task.Run(build).ConfigureAwait(false);
                Volatile.Write(ref entry.BuiltTicks, clock().Ticks);
                return value;
            }
            catch
            {
                // Not remembered: waiting callers get the exception, the next caller tries again.
                entries.TryRemove(new KeyValuePair<string, Entry>(key, entry));
                throw;
            }
        }

        /// <summary>Drops expired entries and then the oldest built ones past the limit (running ones stay).</summary>
        private void Trim()
        {
            int over = entries.Count - maxEntries;
            if (over <= 0) return;
            var now = clock();
            var finished = entries.Where(kv => kv.Value.Build.IsValueCreated && kv.Value.Build.Value.IsCompleted).ToList();
            foreach (var gone in finished.Where(kv =>
                     {
                         long b = Volatile.Read(ref kv.Value.BuiltTicks);
                         return b != 0 && now - new DateTime(b, DateTimeKind.Utc) >= keepFor;
                     }).Take(over).ToList())
                entries.TryRemove(gone);
            over = entries.Count - maxEntries;
            if (over <= 0) return;
            foreach (var gone in finished.OrderBy(kv => kv.Value.CreatedUtc).Take(over).ToList())
                entries.TryRemove(gone);
        }
    }
}
