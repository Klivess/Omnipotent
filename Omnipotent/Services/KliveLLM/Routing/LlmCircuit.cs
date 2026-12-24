using System.Collections.Concurrent;

namespace Omnipotent.Services.KliveLLM
{
    /// <summary>
    /// Remembers that a router just failed a lane, so the lane's next calls go straight to its fallback
    /// instead of paying the failed router's whole retry chain first, and so a long conversation stays on
    /// one router (and keeps its prompt cache warm) until the failed one is tried again.
    ///
    /// Open for 2 minutes after a failure, doubling with each consecutive one up to 15. When the time is
    /// up one call tries the primary again (half-open); its success closes the circuit. Only consulted for
    /// lanes that have a fallback: a lane with nowhere else to go always tries its router.
    /// </summary>
    public sealed class LlmCircuitBreaker
    {
        public static readonly TimeSpan FirstOpen = TimeSpan.FromMinutes(2);
        public static readonly TimeSpan MaxOpen = TimeSpan.FromMinutes(15);

        public sealed record State(string Lane, string Router, int Failures, DateTime OpenUntilUtc, DateTime LastFailureUtc, string LastError, DateTime? ProbeStartedUtc);

        /// <summary>A test call that never reports back (cancelled, lost) stops holding the circuit after this.</summary>
        private static readonly TimeSpan ProbeTimeout = TimeSpan.FromMinutes(3);

        private readonly ConcurrentDictionary<string, State> states = new(StringComparer.OrdinalIgnoreCase);
        private readonly Func<DateTime> now;

        public LlmCircuitBreaker(Func<DateTime>? now = null) => this.now = now ?? (() => DateTime.UtcNow);

        private static string Key(string lane, string router) => lane + "|" + router;

        /// <summary>True when calls should skip this router for now. Once the open time is over, exactly one
        /// call is let through to test it; until that call reports back, the others keep skipping.</summary>
        public bool IsOpen(string lane, string router)
        {
            string key = Key(lane, router);
            while (states.TryGetValue(key, out var s))
            {
                DateTime at = now();
                if (s.OpenUntilUtc > at) return true;
                if (s.ProbeStartedUtc is { } started && at - started < ProbeTimeout) return true;
                if (states.TryUpdate(key, s with { ProbeStartedUtc = at }, s)) return false;
            }
            return false;
        }

        public void RecordFailure(string lane, string router, string error)
        {
            DateTime at = now();
            states.AddOrUpdate(Key(lane, router),
                _ => new State(lane, router, 1, at + FirstOpen, at, Clip(error), null),
                (_, s) =>
                {
                    int failures = s.Failures + 1;
                    double minutes = Math.Min(MaxOpen.TotalMinutes, FirstOpen.TotalMinutes * Math.Pow(2, failures - 1));
                    return new State(lane, router, failures, at + TimeSpan.FromMinutes(minutes), at, Clip(error), null);
                });
        }

        public void RecordSuccess(string lane, string router) => states.TryRemove(Key(lane, router), out _);

        public IReadOnlyList<State> Describe()
        {
            DateTime at = now();
            foreach (var (key, s) in states)
                if (s.OpenUntilUtc < at - TimeSpan.FromHours(6)) states.TryRemove(key, out _);
            return states.Values.OrderByDescending(s => s.LastFailureUtc).ToList();
        }

        public void Reset(string? lane = null, string? router = null)
        {
            foreach (var (key, s) in states)
                if ((lane == null || string.Equals(s.Lane, lane, StringComparison.OrdinalIgnoreCase))
                    && (router == null || string.Equals(s.Router, router, StringComparison.OrdinalIgnoreCase)))
                    states.TryRemove(key, out _);
        }

        private static string Clip(string? text)
        {
            string value = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            return value.Length <= 300 ? value : value[..300];
        }
    }

    /// <summary>
    /// Client-side concurrency and rate limits: per lane (the routing policy's max parallel) and per added
    /// router (its own max parallel and requests a minute). AIRouter is never gated here; its shared
    /// fair-use limiter already is the envelope.
    /// </summary>
    public sealed class LlmGates
    {
        private sealed class Gate
        {
            public Gate(int limit) { Limit = limit; Semaphore = new SemaphoreSlim(limit, limit); }
            public int Limit { get; }
            public SemaphoreSlim Semaphore { get; }
        }

        private readonly Func<DateTime> now;

        /// <param name="now">Test seam: the clock the provider holds run on.</param>
        public LlmGates(Func<DateTime>? now = null) => this.now = now ?? (() => DateTime.UtcNow);

        private readonly ConcurrentDictionary<string, Gate> parallel = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, Queue<DateTime>> rate = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Waits for a slot under <paramref name="limit"/> concurrent holders of <paramref name="key"/>.
        /// Null (and no wait) when there is no limit.</summary>
        public async Task<IDisposable?> EnterAsync(string key, int? limit, CancellationToken ct)
        {
            if (limit is not > 0) return null;
            var gate = parallel.AddOrUpdate(key, _ => new Gate(limit.Value), (_, g) => g.Limit == limit.Value ? g : new Gate(limit.Value));
            await gate.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            return new Releaser(gate.Semaphore);
        }

        /// <summary>Waits until one more request fits in the rolling minute.</summary>
        public async Task WaitForRateAsync(string key, int? perMinute, CancellationToken ct)
        {
            if (perMinute is not > 0) return;
            var window = rate.GetOrAdd(key, _ => new Queue<DateTime>());
            while (true)
            {
                TimeSpan wait;
                lock (window)
                {
                    DateTime now = DateTime.UtcNow;
                    while (window.Count > 0 && now - window.Peek() >= TimeSpan.FromMinutes(1)) window.Dequeue();
                    if (window.Count < perMinute.Value) { window.Enqueue(now); return; }
                    wait = TimeSpan.FromMinutes(1) - (now - window.Peek()) + TimeSpan.FromMilliseconds(20);
                }
                await Task.Delay(wait < TimeSpan.FromSeconds(5) ? wait : TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
        }

        public int InUse(string key) => parallel.TryGetValue(key, out var g) ? g.Limit - g.Semaphore.CurrentCount : 0;

        // ── a provider that refuses everything ──

        /// <summary>
        /// Background calls to one model on one router wait: a whole call to it was refused (rate limited to the end of its
        /// attempts, no credit left, or a model it does not serve), and the next would be refused the same way. When the
        /// time is up one call tries it; until that call reports back the others go on waiting.
        /// </summary>
        /// <param name="Step">How many probes in a row were refused, which decides how long the next wait is.</param>
        /// <param name="Revision">The routing revision it was opened under. Any change to the routing ends it.</param>
        /// <param name="Probe">The number of the probe that is out, or 0. A probe whose hold has ended meanwhile (someone waiting
        /// was answered) can report back to a later one, and must not end the turn of the probe out then.</param>
        public sealed record ProviderHold(string Reason, int Step, DateTime UntilUtc, long Revision, long Probe);

        private long lastProbe;

        /// <summary>How long to hold when the provider does not say, after the first refusal and each one that follows.</summary>
        internal static readonly TimeSpan[] HoldSteps = { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15) };

        private readonly Dictionary<string, ProviderHold> holds = new(StringComparer.OrdinalIgnoreCase);

        private static string HoldKey(string router, string model) => router + "|" + model;

        private ProviderHold? CurrentHold(string key, long revision)
        {
            if (!holds.TryGetValue(key, out var hold)) return null;
            if (hold.Revision == revision) return hold;
            if (hold.Revision < revision) holds.Remove(key);
            return null;
        }

        private bool Closed(ProviderHold hold) => hold.Probe != 0 || now() < hold.UntilUtc;

        /// <summary>The hold a background call would meet now, or null.</summary>
        public ProviderHold? ProviderHeld(string router, string model, long revision)
        {
            lock (holds) return CurrentHold(HoldKey(router, model), revision) is { } hold && Closed(hold) ? hold : null;
        }

        /// <summary>As <see cref="ProviderHeld"/>, for a call about to be sent. With <paramref name="probe"/> not 0 the caller
        /// is the one call that tries a held provider again, and must end with <see cref="ClearProvider"/>,
        /// <see cref="HoldProvider"/> or <see cref="EndProbe"/>.</summary>
        public ProviderHold? EnterProvider(string router, string model, long revision, out long probe)
        {
            probe = 0;
            lock (holds)
            {
                string key = HoldKey(router, model);
                if (CurrentHold(key, revision) is not { } hold) return null;
                if (Closed(hold)) return hold;
                probe = ++lastProbe;
                holds[key] = hold with { Probe = probe };
                return null;
            }
        }

        /// <summary>Opens a hold, or lengthens it when the probe was refused too.</summary>
        /// <param name="wait">What the provider asked for; null: the next of <see cref="HoldSteps"/>.</param>
        public ProviderHold HoldProvider(string router, string model, string reason, TimeSpan? wait, long revision, long probe)
        {
            lock (holds)
            {
                string key = HoldKey(router, model);
                // The routing changed while this call ran, and the provider has been tried under the new one since.
                if (holds.TryGetValue(key, out var newer) && newer.Revision > revision) return newer;
                var earlier = CurrentHold(key, revision);
                ProviderHold hold;
                if (earlier != null && (probe == 0 || earlier.Probe != probe) && Closed(earlier))
                {
                    // Sent before the hold was opened: it says nothing new, unless the provider asked it for longer.
                    DateTime until = now() + (wait ?? TimeSpan.Zero);
                    hold = until > earlier.UntilUtc ? earlier with { UntilUtc = until } : earlier;
                }
                else
                {
                    int step = earlier == null ? 0 : Math.Min(earlier.Step + 1, HoldSteps.Length - 1);
                    hold = new ProviderHold(reason, step, now() + (wait ?? HoldSteps[step]), revision, Probe: 0);
                }
                holds[key] = hold;
                return hold;
            }
        }

        /// <summary>The provider served a call: nothing waits for it any more.</summary>
        public void ClearProvider(string router, string model)
        {
            lock (holds) holds.Remove(HoldKey(router, model));
        }

        /// <summary>The probe ended without an answer to the question (a dropped connection, a cancelled job): the next call asks it.</summary>
        public void EndProbe(string router, string model, long probe)
        {
            lock (holds)
                if (holds.TryGetValue(HoldKey(router, model), out var hold) && hold.Probe == probe) holds[HoldKey(router, model)] = hold with { Probe = 0 };
        }

        /// <summary>Ends every hold, or those of one router.</summary>
        public void ClearProviders(string? router = null)
        {
            lock (holds)
                foreach (string key in holds.Keys.Where(k => router == null || k.StartsWith(router + "|", StringComparison.OrdinalIgnoreCase)).ToList())
                    holds.Remove(key);
        }

        /// <summary>How long is left of a hold. A probe under way has no end that is known: a first step is assumed.</summary>
        public TimeSpan Left(ProviderHold hold)
        {
            var left = hold.UntilUtc - now();
            return left > TimeSpan.Zero ? left : HoldSteps[0];
        }

        private sealed class Releaser : IDisposable
        {
            private SemaphoreSlim? semaphore;
            public Releaser(SemaphoreSlim semaphore) => this.semaphore = semaphore;
            public void Dispose() => Interlocked.Exchange(ref semaphore, null)?.Release();
        }
    }
}
