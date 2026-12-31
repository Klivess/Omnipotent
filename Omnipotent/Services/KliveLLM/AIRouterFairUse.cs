namespace Omnipotent.Services.KliveLLM
{
    /// <summary>
    /// Client-side admission control for AIRouter's published fair-use policy:
    /// 3 parallel requests, 240 requests/minute, 10M tokens/minute.
    ///
    /// Reservations are reconciled to provider-reported usage so pessimistic completion estimates
    /// do not strand capacity. Estimates, external clients and provider policy mean this cannot
    /// guarantee absence of 429s, so provider-directed cool-offs are shared by every caller.
    ///
    /// Beyond enforcing the envelope, this decides the ORDER in which waiting requests are admitted,
    /// because with only three slots the order is what determines cost. A plain queue is oblivious to
    /// prompt-prefix cache warmth: as the agent fleet grows, the wait between two consecutive turns of
    /// the same conversation exceeds the provider's cache lifetime, the next turn re-prefills tens of
    /// thousands of tokens, service time rises, the queue lengthens, and more turns miss — a positive
    /// feedback loop that is bistable and does not recover on its own. See
    /// <see cref="AIRouterResidencyScheduler"/> for the policy and <see cref="PrefixSurvivalMeter"/>
    /// for the measurements it runs on.
    /// </summary>
    public sealed class AIRouterFairUseLimiter
    {
        // ── The published policy (see https://airouter.ch fair-use dialog) ──
        public const int PolicyMaxParallelRequests = 3;
        public const int PolicyMaxRequestsPerMinute = 240;
        public const long PolicyMaxTokensPerMinute = 10_000_000;

        /// <summary>The rolling window every per-minute limit is measured over.</summary>
        public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

        // We admit against a slightly tighter envelope than the published one, for two reasons. Our
        // clock, the router's clock and the network are not the same, so a request admitted at
        // exactly 240/min can still land inside the router's previous window. And a few HTTP calls
        // never pass through here at all — the connection warm-up GET most of all — so the slack
        // absorbs them too. This headroom does not account for other processes using the same key.
        private const double RequestHeadroomFraction = 0.95;   // 228 req/min
        private const double TokenHeadroomFraction = 0.95;     // 9.5M tokens/min

        // Longest single wait handed out before re-evaluating. The window drains continuously and a
        // smaller request may become admissible first, so callers re-check instead of sleeping on a
        // stale computation.
        private static readonly TimeSpan MaxSingleWait = TimeSpan.FromSeconds(5);

        /// <summary>How long an admitted request may stay silent and still be read as working: the HTTP
        /// client's own limit on waiting for a first response.</summary>
        internal static readonly TimeSpan InFlightPatience = TimeSpan.FromMinutes(5);

        /// <summary>
        /// How long a freed slot is held for the conversation that just released it.
        ///
        /// An agent in a tool loop issues its next turn moments after the last one returns. Without
        /// this it re-enters the queue behind everything else on every turn, which both lengthens the
        /// queue for everyone and risks its own prefix going cold mid-wake. Idling a slot for a couple
        /// of seconds against a service time measured in minutes is a low single-digit percentage
        /// tax; re-prefilling a 55K-token prompt is not.
        /// </summary>
        private static readonly TimeSpan GraceWindow = TimeSpan.FromSeconds(2.5);
        private const int MaxGraceTurns = 8;
        private static readonly TimeSpan MaxGraceWall = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Deliberately never built. A max_tokens:1 request on a resident's prefix to keep it hot is
        /// cheap when it hits and costs a full re-prefill when it misses — and it would only ever fire
        /// when a miss is suspected. Worse, a ping that misses WRITES the prefix again and evicts
        /// somebody else's under LRU pressure, so the mechanism can deepen the problem in exactly the
        /// regime it exists for. Its premise is also unverified: whether this cache is LRU-on-read or
        /// LRU-on-insert is unknown, and if the latter a ping does nothing at all. Finally, the
        /// scheduler sits below prompt assembly and does not own the prompt bytes; the session mutates
        /// them, so a ping built from a retained reference would send a DIFFERENT prefix and pollute
        /// the cache. Residency already guarantees a real dispatch inside the measured lifetime, which
        /// is the same goal without the downside. Left here so the idea is not re-litigated.
        /// </summary>
        internal const bool RefreshPingsEnabled = false;

        private readonly int maxParallel;
        private readonly int requestCeiling;
        private readonly long tokenCeiling;
        private readonly Func<DateTime> nowUtc;
        private readonly Func<TimeSpan, CancellationToken, Task> delay;

        private readonly object sync = new();
        private readonly LinkedList<WindowEntry> window = new();
        private long windowTokens;
        private DateTime penaltyUntilUtc = DateTime.MinValue;

        private long totalAdmitted;
        private long totalWaitedMs;
        private long totalPenalties;
        private long maxWaitedMs;
        private long parkedAdmissions;
        private long wouldHavePark;
        private int inFlight;
        private readonly HashSet<AIRouterFairUseLease> inFlightLeases = new();

        private readonly List<Waiter> waiters = new();
        private readonly Dictionary<string, GraceState> graces = new(StringComparer.Ordinal);
        private readonly AIRouterResidencyScheduler residency = new();
        private readonly PrefixSurvivalMeter survival;
        private int coldInFlight;
        private int oneShotInFlight;
        private int backgroundInFlight;
        // When the last long call of each kind ended.
        private DateTime oneShotEndedAt, backgroundEndedAt;

        /// <summary>A buffered answer shows nothing until it is whole, so its cold prefill counts as over after this.
        /// Not after the measured cold service time: a few short questions pull that average down to seconds, and
        /// then a second cold prompt would start while a large one is still being read.</summary>
        private static readonly TimeSpan BufferedPrefill = TimeSpan.FromSeconds(60);

        /// <summary>On: one-shots and background work have a permit each, and the cold-prefill permit goes back when the
        /// prefill is over. Off, and while a slot is kept for Klives: they share one, and both are held until the
        /// answer is complete. With two slots left for everyone else, the fuller queue made new conversations wait
        /// longer, not shorter.</summary>
        private bool separatePermits = true;

        /// <summary>On: the queue schedules on the lifetime judged by gap band. Off: on the one that a few misses of
        /// any age pull down for the whole fleet. Off unless it is asked for: it lets more conversations run at once, and
        /// in simulated days with long answers a running conversation, and Klives's own call, then waited up to ten
        /// seconds longer.</summary>
        private bool lifetimeByBand;

        /// <summary>On: a short question that has waited a minute is ranked with the agent turns, oldest first. Not while a
        /// slot is kept for Klives. Off until asked for: background work gets its answers sooner, and the agents get fewer
        /// turns done for it, with or without a provider that long answers hold up.</summary>
        private bool shortQuestionsCatchUp;

        /// <summary>On: a slot held for a returning conversation is offered again when the hold ends. Off: when a waiting
        /// call next looks by itself, up to <see cref="MaxSingleWait"/> later.</summary>
        private bool reofferHeldSlots = true;

        /// <summary>On: a call of a session with an unread message from Klives counts as him waiting. Off: it keeps the
        /// class it was asked with, and only the calls after his message was read go first.</summary>
        private bool raiseForKlives = true;

        /// <summary>
        /// On: a new conversation does not wait for a seat among the warm ones while two slots stand idle, nor longer than
        /// <see cref="LastSlotPatience"/> for the last one, as long as the provider keeps what it is sent
        /// (<see cref="PrefixSurvivalMeter.KeepsPrefixes"/>). The number of seats, and of wakes (<see cref="ConversationBudget"/>),
        /// is reckoned from the agents' own answers and does not fall below the number of slots. The slots this fills are those
        /// that questions and background calls used to find empty, so these stop yielding to the agents once they are overdue.
        /// KliveLLM keeps a conversation under its name and with its history after a pause only while all this holds.
        /// Off: it waits for the seat, however idle the key is.
        ///
        /// On 30 and 31 December 2026 the queue believed in 3 seats, because a few misses of any age had brought the measured
        /// lifetime down to its floor and one long background answer had raised the cost of a turn. Stewards then waited a
        /// median of 199 s and up to 24 minutes for their first word, with two of three slots idle.
        /// </summary>
        private bool newcomersUseIdleSlots = true;

        /// <summary>Whether that is in force now. KliveLLM then keeps a conversation's name and history after a pause.</summary>
        internal bool FillsIdleSlots { get { lock (sync) { return FillsIdleSlotsLocked(); } } }

        private bool FillsIdleSlotsLocked() => newcomersUseIdleSlots && survival.KeepsPrefixes;

        /// <summary>How long a new conversation leaves the last free slot to a warm one.</summary>
        private static readonly TimeSpan LastSlotPatience = TimeSpan.FromSeconds(90);

        /// <summary>The slots the agents take turns on. A background answer holds its own for minutes.</summary>
        private int AgentSlotsLocked(DateTime now) =>
            Math.Max(1, BackgroundParallelLocked(now) - (newcomersUseIdleSlots && backgroundInFlight > 0 ? 1 : 0));

        /// <summary>The sessions with such a message.</summary>
        private readonly HashSet<string> raisedSessions = new(StringComparer.Ordinal);

        /// <summary>When the one timer for that ends. MaxValue while none is running.</summary>
        private DateTime reofferDueUtc = DateTime.MaxValue;

        /// <summary>Live conversations (owner id → expiry) currently holding a slot back from the
        /// fleet. Any number of owners hold the same one slot: it is "keep one free for Klives",
        /// not "one per open tab".</summary>
        private readonly Dictionary<string, DateTime> liveReserves = new(StringComparer.Ordinal);
        /// <summary>Interactive + Audio requests in flight — the work the reserved slot exists for.</summary>
        private int liveInFlight;
        private AIRouterSchedulerMode mode = AIRouterSchedulerMode.Fifo;
        private int lastReportedK = -1;
        private DateTime lastCapacityReportUtc = DateTime.MinValue;

        private static readonly TimeSpan CapacityReportInterval = TimeSpan.FromMinutes(10);

        public AIRouterFairUseLimiter(
            int maxParallelRequests = PolicyMaxParallelRequests,
            int maxRequestsPerMinute = PolicyMaxRequestsPerMinute,
            long maxTokensPerMinute = PolicyMaxTokensPerMinute,
            Func<DateTime>? nowUtc = null,
            Func<TimeSpan, CancellationToken, Task>? delay = null)
            : this(maxParallelRequests, maxRequestsPerMinute, maxTokensPerMinute, nowUtc, delay, null)
        {
        }

        /// <summary>Test seam: a private survival curve, so one test's measurements cannot leak into
        /// another's scheduling decisions through the process-wide meter.</summary>
        internal AIRouterFairUseLimiter(
            int maxParallelRequests,
            int maxRequestsPerMinute,
            long maxTokensPerMinute,
            Func<DateTime>? nowUtc,
            Func<TimeSpan, CancellationToken, Task>? delay,
            PrefixSurvivalMeter? survivalMeter)
        {
            maxParallel = Math.Max(1, maxParallelRequests);
            requestCeiling = Math.Max(1, (int)Math.Floor(Math.Max(1, maxRequestsPerMinute) * RequestHeadroomFraction));
            tokenCeiling = Math.Max(1, (long)Math.Floor(Math.Max(1, maxTokensPerMinute) * TokenHeadroomFraction));
            this.nowUtc = nowUtc ?? (() => DateTime.UtcNow);
            this.delay = delay ?? ((span, ct) => Task.Delay(span, ct));
            survival = survivalMeter ?? PrefixSurvivalMeter.Shared;
        }

        /// <summary>Observable state, for logs and the fair-use diagnostics surface.</summary>
        public readonly record struct Snapshot(
            int InFlight,
            int RequestsInWindow,
            int RequestCeiling,
            long TokensInWindow,
            long TokenCeiling,
            TimeSpan PenaltyRemaining,
            long TotalAdmitted,
            long TotalWaitedMs,
            long TotalPenalties,
            int Waiting = 0,
            int WarmCohortSize = 0,
            int Residents = 0,
            int TrackedConversations = 0,
            long MaxWaitedMs = 0,
            long ForcedAdmissions = 0,
            long ColdAdmissions = 0,
            long ParkedAdmissions = 0,
            long DeadZoneDispatches = 0,
            double ReusablePrefixEfficiency = 1d,
            double EffectiveLifetimeSeconds = 0d,
            double WarmServiceSeconds = 0d,
            string LifetimeSource = "",
            string Mode = "",
            int ReservedSlots = 0);

        public Snapshot Describe()
        {
            DateTime now = nowUtc();
            lock (sync)
            {
                Prune(now);
                var curve = survival.Describe(lifetimeByBand);
                return new Snapshot(
                    InFlight: inFlight,
                    RequestsInWindow: window.Count,
                    RequestCeiling: requestCeiling,
                    TokensInWindow: windowTokens,
                    TokenCeiling: tokenCeiling,
                    PenaltyRemaining: penaltyUntilUtc > now ? penaltyUntilUtc - now : TimeSpan.Zero,
                    TotalAdmitted: totalAdmitted,
                    TotalWaitedMs: totalWaitedMs,
                    TotalPenalties: totalPenalties,
                    Waiting: waiters.Count,
                    WarmCohortSize: residency.K,
                    Residents: residency.ResidentCount,
                    TrackedConversations: residency.TrackedPrefixes,
                    MaxWaitedMs: maxWaitedMs,
                    ForcedAdmissions: residency.ForcedAdmissions,
                    ColdAdmissions: residency.ColdAdmissions,
                    ParkedAdmissions: parkedAdmissions,
                    DeadZoneDispatches: curve.DeadZoneDispatches,
                    ReusablePrefixEfficiency: curve.ReusableEfficiency,
                    EffectiveLifetimeSeconds: curve.Lifetime.TotalSeconds,
                    WarmServiceSeconds: curve.WarmServiceTime.TotalSeconds,
                    LifetimeSource: curve.LifetimeSource,
                    Mode: mode.ToString(),
                    ReservedSlots: ReservedSlotsLocked(now));
            }
        }

        /// <summary>
        /// Keep one slot free for a live spoken conversation until <paramref name="ttl"/> passes without a
        /// renewal. Calling again with the same owner renews it.
        ///
        /// While held, background work (Agent, Burst, OneShot) may occupy at most
        /// <c>maxParallel − 1</c> slots; Interactive and Audio requests may use all of them. Nothing in
        /// flight is ever pre-empted: if the fleet already holds every slot when the reserve is taken,
        /// the reserve becomes real the moment one of them finishes. The warm-cohort size and the fleet's
        /// conversation budget are computed against the reduced slot count for as long as it is held, so
        /// the scheduler keeps fewer conversations warm rather than parking them until their caches die.
        /// </summary>
        public void EngageInteractiveReserve(string ownerId, TimeSpan ttl)
        {
            if (string.IsNullOrWhiteSpace(ownerId) || ttl <= TimeSpan.Zero) return;
            lock (sync)
            {
                liveReserves[ownerId] = nowUtc() + ttl;
                DispatchLocked();
            }
        }

        /// <summary>Give back a reserve taken by <see cref="EngageInteractiveReserve"/>.</summary>
        public void ReleaseInteractiveReserve(string ownerId)
        {
            if (string.IsNullOrWhiteSpace(ownerId)) return;
            lock (sync)
            {
                if (liveReserves.Remove(ownerId)) DispatchLocked();
            }
        }

        /// <summary>Slots currently held back for live conversations (0 or 1). Never all of them.</summary>
        private int ReservedSlotsLocked(DateTime now)
        {
            if (liveReserves.Count == 0) return 0;
            List<string>? expired = null;
            foreach (var kv in liveReserves)
                if (kv.Value <= now) (expired ??= new List<string>()).Add(kv.Key);
            if (expired != null) foreach (string key in expired) liveReserves.Remove(key);
            return liveReserves.Count > 0 && maxParallel > 1 ? 1 : 0;
        }

        private bool SeparatePermitsLocked(DateTime now) => separatePermits && ReservedSlotsLocked(now) == 0;

        /// <summary>The slots background work may use right now.</summary>
        private int BackgroundParallelLocked(DateTime now) => maxParallel - ReservedSlotsLocked(now);

        /// <summary>The cache lifetime every scheduling decision is made with.</summary>
        private TimeSpan SchedulingLifetimeLocked() => lifetimeByBand ? survival.BandLifetime() : survival.EffectiveLifetime();

        /// <summary>
        /// Is there work for this conversation family currently queued, or admitted within the last
        /// <see cref="InFlightPatience"/>?
        ///
        /// Exists so a stall detector can tell "waiting for one of three slots" apart from "wedged".
        /// The park ceiling deliberately exceeds KliveLLM.BriefSessionIdleLimit — dispatching onto an
        /// evicted prefix is the one thing the efficiency target forbids — so a parked request can
        /// outlast a watchdog's patience while being exactly as healthy as intended. Without this
        /// signal the scheduler would manufacture false stalls out of its own correct behaviour.
        ///
        /// An admitted request counts too, because a cold prefill is silent, but only for as long as the
        /// HTTP client waits for a first response: past that a silent request IS the wedge being looked for.
        /// </summary>
        internal bool HasQueuedWork(string sessionIdPrefix)
        {
            if (string.IsNullOrEmpty(sessionIdPrefix)) return false;
            lock (sync)
            {
                foreach (Waiter waiter in waiters)
                    if (waiter.Info.PrefixKey.StartsWith(sessionIdPrefix, StringComparison.Ordinal))
                        return true;
                DateTime oldest = nowUtc() - InFlightPatience;
                foreach (AIRouterFairUseLease lease in inFlightLeases)
                    if (lease.GrantedAtUtc > oldest
                        && lease.Info.PrefixKey.StartsWith(sessionIdPrefix, StringComparison.Ordinal))
                        return true;
                return false;
            }
        }

        /// <summary>
        /// Klives wrote to this session while it works. The call it is waiting for now was asked before that, as
        /// ordinary work, and he waits for it too: it moves to the front, and so does any retry of it, until
        /// <see cref="LowerSession"/>. Only the order changes; a call that is already being answered keeps the
        /// class it was admitted with.
        /// </summary>
        internal void RaiseSession(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return;
            lock (sync)
            {
                if (!raiseForKlives) return;
                raisedSessions.Add(sessionId);
                bool any = false;
                foreach (Waiter waiter in waiters) any |= RaiseIfAskedLocked(waiter); // everything in here has no slot yet
                if (any) DispatchLocked();
            }
        }

        /// <summary>The session has read the message, or its wake is over: its next calls say themselves what they are.</summary>
        internal void LowerSession(string sessionId) { lock (sync) { raisedSessions.Remove(sessionId); } }

        private bool RaiseIfAskedLocked(Waiter waiter)
        {
            if (raisedSessions.Count == 0 || AIRouterResidencyScheduler.IsLive(waiter.Info.Class)) return false;
            // The key is "session#epoch|model". One session's id can begin with another's, so the whole of it counts.
            string key = waiter.Info.PrefixKey;
            int end = key.AsSpan().IndexOfAny('#', '|');
            if (!raisedSessions.Contains(end < 0 ? key : key[..end])) return false;
            waiter.Raise();
            return true;
        }

        /// <summary>
        /// How many conversations may be LIVE at once if consecutive turns are to keep landing inside
        /// the provider's cache lifetime — the same K arithmetic the cohort is sized with, but costed
        /// at the service time the fleet is actually paying (<see cref="PrefixSurvivalMeter.ExpectedServiceTime"/>).
        ///
        /// This is the number the scheduler itself cannot act on. By the time a request reaches this
        /// queue its prompt has already been assembled as a continuation, so refusing it only makes it
        /// miss later; the class comment on <see cref="AIRouterResidencyScheduler.HardParkCeiling"/>
        /// spells that out. The only admission point that costs nothing is the WAKE BOUNDARY, which
        /// lives above this layer — so this publishes the budget and Projects enforces it.
        ///
        /// Never fewer than the slots: with room for one wake, a slot stands idle through every tool call of it. The lifetime
        /// is the one judged by gap band, if longer: here it only says how many wakes may be under way, and the fleet-wide
        /// one stays at its floor for as long as a few prefixes in a hundred are missed at any age.
        ///
        /// Returns 0 while the survival curve is still guessing: a caller must fall back to its own
        /// configured default rather than act on a number this class does not yet stand behind.
        /// </summary>
        internal int ConversationBudget()
        {
            lock (sync)
            {
                if (!survival.HasEnoughEvidence) return 0;
                var curve = survival.Describe(lifetimeByBand);
                double service = Math.Max(1d, survival.ExpectedServiceTime().TotalSeconds);
                double usable = Math.Clamp(1d - curve.NonResidentSlotShare, 0.1d, 1d);
                // Background work can only use the unreserved slots, so the fleet budget is costed on those.
                DateTime now = nowUtc();
                double lifetime = curve.Lifetime.TotalSeconds;
                bool fillsIdleSlots = FillsIdleSlotsLocked();
                if (fillsIdleSlots) lifetime = Math.Max(lifetime, survival.BandLifetime().TotalSeconds);
                double derived = residency.Alpha * usable * AgentSlotsLocked(now) * lifetime / service;
                return Math.Clamp((int)Math.Floor(derived), fillsIdleSlots ? BackgroundParallelLocked(now) : 1, 64);
            }
        }

        internal void SetMode(AIRouterSchedulerMode value) { lock (sync) { mode = value; } }

        internal void SetAlpha(double value) { lock (sync) { residency.SetAlpha(value); } }

        internal void SetSeparatePermits(bool on) { lock (sync) { separatePermits = on; DispatchLocked(); } }

        internal void SetLifetimeByBand(bool on) { lock (sync) { lifetimeByBand = on; DispatchLocked(); } }

        internal void SetShortQuestionsCatchUp(bool on) { lock (sync) { shortQuestionsCatchUp = on; DispatchLocked(); } }

        internal void SetRaiseForKlives(bool on) { lock (sync) { raiseForKlives = on; if (!on) raisedSessions.Clear(); } }

        internal void SetNewcomersUseIdleSlots(bool on) { lock (sync) { newcomersUseIdleSlots = on; DispatchLocked(); } }

        internal void SetReofferHeldSlots(bool on) { lock (sync) { reofferHeldSlots = on; DispatchLocked(); } }

        /// <summary>
        /// The one line that tells Klives the truth about capacity: how many conversations can be kept
        /// warm, how many there actually are, and therefore how oversubscribed the key is. Returned at
        /// most once per interval, or whenever the cohort size changes. Null when there is nothing new
        /// to say. The scheduler reports this rather than acting on it — it cannot create slot-seconds,
        /// only spend them well.
        /// </summary>
        internal string? ConsumeCapacityReport()
        {
            lock (sync)
            {
                DateTime now = nowUtc();
                var curve = survival.Describe(lifetimeByBand);
                int k = residency.K;
                bool changed = k != lastReportedK;
                if (!changed && now - lastCapacityReportUtc < CapacityReportInterval) return null;
                if (curve.Samples < PrefixSurvivalMeter.MinSamplesToSchedule) return null;

                lastReportedK = k;
                lastCapacityReportUtc = now;

                int live = residency.TrackedPrefixes;
                double over = k > 0 ? (double)live / k : 0d;
                string oversubscribed = live > k ? $" ({over:0.0}x oversubscribed)" : "";
                long avgWait = totalAdmitted > 0 ? totalWaitedMs / totalAdmitted : 0;

                return $"AIRouter capacity [{mode}]: {maxParallel} slots x {curve.Lifetime.TotalSeconds:0}s measured cache " +
                       $"lifetime ({curve.LifetimeSource}) / {curve.WarmServiceTime.TotalSeconds:0}s warm service time " +
                       $"= {k} conversations can stay warm. {live} seen recently{oversubscribed}; {waiters.Count} waiting. " +
                       (mode == AIRouterSchedulerMode.Observe ? $"Would have parked {wouldHavePark:N0} so far. " : "") +
                       $"Reusable-prefix efficiency {curve.ReusableEfficiency:P1} over {curve.ReusableSamples:N0} continuations; " +
                       $"{curve.DeadZoneDispatches:N0} dead-zone dispatches. Mean wait {avgWait:N0}ms, max {maxWaitedMs:N0}ms. " +
                       "This ceiling is arithmetic: warming more conversations needs more slots, a longer-lived cache or " +
                       "shorter turns. The scheduler cannot create capacity, only spend it well.";
            }
        }

        /// <summary>Queue for permission to send one AIRouter request. Returns only when all published limits have
        /// room; the returned lease holds the parallel slot until it is disposed, which the caller
        /// must do as soon as the HTTP exchange completes (not when it finishes processing the body).</summary>
        /// <param name="estimatedTokens">
        /// Pessimistic size of the request: prompt estimate plus the full completion reserve. Reconciled
        /// to the provider-reported figure via <see cref="AIRouterFairUseLease.ReportActualTokens"/>.
        /// </param>
        public Task<AIRouterFairUseLease> AcquireAsync(long estimatedTokens,
            CancellationToken cancellationToken = default)
            => AcquireAsync(estimatedTokens, AIRouterWorkTicket.Anonymous("unclassified"), cancellationToken);

        /// <summary>
        /// Admission for a request whose conversation the caller can identify. The ticket is what lets
        /// this keep consecutive turns of one conversation inside the measured cache lifetime instead
        /// of interleaving every conversation until they all go cold.
        /// </summary>
        /// <param name="onRaised">Called, under the queue's lock, when the request becomes an Interactive one after all.</param>
        internal async Task<AIRouterFairUseLease> AcquireAsync(long estimatedTokens,
            AIRouterWorkTicket info, CancellationToken cancellationToken = default, Action? onRaised = null)
        {
            // A request bigger than the entire per-minute token ceiling could never be admitted; clamp
            // it so an oversized estimate waits for an empty window rather than deadlocking forever.
            long reserved = Math.Clamp(estimatedTokens, 1, tokenCeiling);
            cancellationToken.ThrowIfCancellationRequested();
            var waiter = new Waiter(info, reserved, nowUtc(), onRaised);

            lock (sync)
            {
                RaiseIfAskedLocked(waiter);
                waiters.Add(waiter);
                // A newly arrived request may outrank everyone already waiting.
                DispatchLocked();
            }

            bool taken = false;
            try
            {
                while (true)
                {
                    TimeSpan wait;
                    lock (sync)
                    {
                        if (waiter.Lease is { } lease)
                        {
                            taken = true;
                            return lease;
                        }
                        wait = TimeUntilAdmissible(nowUtc(), reserved);
                    }

                    // A zero wait means the windows allow it but a slot or the cohort does not; the
                    // release that changes that grants the lease, and the timer is only the backstop for
                    // what time alone changes (a window rolling over, a residency or grace lapsing).
                    if (wait <= TimeSpan.Zero || wait > MaxSingleWait) wait = MaxSingleWait;
                    await await Task.WhenAny(delay(wait, cancellationToken), waiter.Granted.WaitAsync(cancellationToken));
                    cancellationToken.ThrowIfCancellationRequested();

                    lock (sync)
                    {
                        if (waiter.Lease == null) DispatchLocked();
                    }
                }
            }
            finally
            {
                if (!taken)
                {
                    // A cancelled or faulted caller must never leave its claim behind, nor a slot that was
                    // granted in the moment it gave up.
                    lock (sync)
                    {
                        waiters.Remove(waiter);
                        if (waiter.Lease is { } unused)
                        {
                            unused.ReportActualTokens(0);
                            unused.Dispose();
                        }
                        else DispatchLocked();
                    }
                }
            }
        }

        private IEnumerable<string> WaitingPrefixKeys()
        {
            foreach (Waiter waiter in waiters) yield return waiter.Info.PrefixKey;
        }

        /// <summary>
        /// Admit, best first, every waiter that can go right now. Run once per state change (arrival,
        /// release, reconciliation, a waiter's timer), so a long queue costs one pass over it and wakes
        /// only the callers that were actually admitted.
        /// </summary>
        private void DispatchLocked()
        {
            if (waiters.Count == 0) return;

            DateTime now = nowUtc();
            Prune(now);
            ExpireGraces(now);
            TimeSpan lifetime = SchedulingLifetimeLocked();
            TimeSpan warmService = survival.WarmServiceTime();
            // The waiting set is what tells residency which conversations are mid-wake, so it never
            // expires or evicts one whose next turn is already queued. The cohort is sized on the slots
            // background work can actually use.
            residency.Maintain(now, lifetime, warmService, survival.NonResidentSlotShare(),
                AgentSlotsLocked(now), WaitingPrefixKeys());

            // Never schedule on a guess. Until the survival curve rests on real evidence the ordering
            // degrades to arrival order, which is what the gate did before any of this existed.
            bool informed = survival.HasEnoughEvidence;
            bool enforcing = mode == AIRouterSchedulerMode.Enforce && informed;
            bool observing = mode == AIRouterSchedulerMode.Observe && informed;

            // Each pass books what keeps a waiter back, for the trace of its call.
            while (inFlight < maxParallel)
            {
                Waiter? best = null;
                bool bestPastDeadline = false, bestWouldPark = false;
                foreach (Waiter waiter in waiters)
                {
                    if (best != null && Compare(waiter, best, now, lifetime, enforcing) >= 0) continue;
                    if (TimeUntilAdmissible(now, waiter.Reserved) > TimeSpan.Zero)
                    {
                        waiter.HeldBackBy(penaltyUntilUtc > now ? "cool-off" : "rate-window", now);
                        continue;
                    }
                    bool pastDeadline = now >= residency.Deadline(waiter.Info, waiter.EnqueuedAt, lifetime)
                        && !(newcomersUseIdleSlots && AIRouterResidencyScheduler.IsSlackOnly(waiter.Info.Class) && !waiter.Info.IsPrefixless
                            && SlackInFlightLocked(waiter.Info.Class, now) > 0);
                    if (!HasCapacityForLocked(waiter, now, pastDeadline, out string reason) || enforcing && WouldCrowdKlivesOutLocked(waiter, now, out reason))
                    {
                        waiter.HeldBackBy(reason, now);
                        continue;
                    }
                    bool wouldPark = (enforcing || observing) && !residency.MayDispatch(waiter.Info, now,
                        pastDeadline, coldInFlight, SlackInFlightLocked(waiter.Info.Class, now), warmService, out reason,
                        takesLastSlot: TakesTheLastSlotLocked(waiter, now),
                        overdueShortQuestion: IsOverdueShortQuestion(waiter, now),
                        overdueSlack: IsOverdueSlack(waiter, now));
                    if (wouldPark && MayTakeAnIdleSlotLocked(waiter, reason, now)) wouldPark = false;
                    if (wouldPark && enforcing)
                    {
                        residency.NotePark(reason);
                        waiter.HeldBackBy(reason, now);
                        continue;
                    }
                    best = waiter;
                    bestPastDeadline = pastDeadline;
                    bestWouldPark = wouldPark;
                }
                if (best == null) break;

                // Observe: record the decision that WOULD have been taken, then dispatch anyway.
                if (bestWouldPark) wouldHavePark++;
                waiters.Remove(best);
                best.Grant(AdmitLocked(best, now, bestPastDeadline));
            }

            if (inFlight >= maxParallel)
            {
                foreach (Waiter waiter in waiters) waiter.HeldBackBy("slots-full", now);
                return;
            }

            // Last, because a test's clock may run the timer to its end before this returns.
            if (waiters.Count > 0) ReofferWhenAHoldEndsLocked(now);
        }

        /// <summary>
        /// A free slot is left and somebody waits: look again the moment the first hold on a slot ends. A hold can begin
        /// after a waiter fell asleep, so its own timer may end seconds after the slot is free for it. One timer
        /// serves the whole queue, and the pass it runs starts the next if another hold is still running.
        /// </summary>
        private void ReofferWhenAHoldEndsLocked(DateTime now)
        {
            if (!reofferHeldSlots) return;
            DateTime due = DateTime.MaxValue;
            foreach (GraceState grace in graces.Values)
                if (grace.UntilUtc > now && grace.UntilUtc < due) due = grace.UntilUtc; // a consumed one has none
            if (due >= reofferDueUtc) return;
            reofferDueUtc = due;
            _ = ReofferAsync(due, due - now + TimeSpan.FromMilliseconds(1));
        }

        private async Task ReofferAsync(DateTime due, TimeSpan wait)
        {
            await delay(wait, CancellationToken.None).ConfigureAwait(false);
            lock (sync)
            {
                if (reofferDueUtc != due) return; // an earlier hold took over, and its pass started the next timer
                reofferDueUtc = DateTime.MaxValue;
                if (reofferHeldSlots) DispatchLocked();
            }
        }

        /// <summary>Calls in flight on the slack permit a request of this class needs.</summary>
        private int SlackInFlightLocked(AIRouterWorkClass cls, DateTime now)
            => !SeparatePermitsLocked(now) ? oneShotInFlight + backgroundInFlight
                : cls == AIRouterWorkClass.Background ? backgroundInFlight : oneShotInFlight;

        /// <summary>The next turn of a background conversation is held back by no other rule, and an answer takes minutes: with
        /// one in every slot Klives waited for all of that. Beside another of its kind it leaves a slot free.</summary>
        private bool WouldCrowdKlivesOutLocked(Waiter waiter, DateTime now, out string reason)
        {
            reason = "leaves-a-slot";
            return newcomersUseIdleSlots && AIRouterResidencyScheduler.IsSlackOnly(waiter.Info.Class) && !waiter.Info.IsPrefixless
                && maxParallel - inFlight < 2 && SlackInFlightLocked(waiter.Info.Class, now) > 0;
        }

        /// <summary>
        /// What the separate permits let in on top of the old rules must leave one slot free, not counting the slots kept
        /// for Klives or for returning conversations, so that a warm turn does not wait for it. That is a one-shot
        /// beside a background call or the reverse, and any cold prompt beside a call that gave the cold permit back
        /// before its answer was complete. An overdue short question does not wait for cold prompts, so only the
        /// first of the two holds for it.
        /// </summary>
        private bool TakesTheLastSlotLocked(Waiter waiter, DateTime now)
        {
            if (!SeparatePermitsLocked(now)) return false;
            AIRouterWorkTicket info = waiter.Info;
            bool besideTheOther = AIRouterResidencyScheduler.IsSlackOnly(info.Class)
                && (info.Class == AIRouterWorkClass.Background ? oneShotInFlight : backgroundInFlight) > 0;
            // Beside one of the other kind it does leave a slot: with both kinds waiting in numbers the agents had one of three.
            if (!besideTheOther && IsOverdueSlack(waiter, now)) return false;
            if (!besideTheOther && (IsOverdueShortQuestion(waiter, now)
                || !inFlightLeases.Any(l => !l.WasResident && !l.HoldsColdPermit && !l.Info.IsPrefixless))) return false;
            int free = Math.Min(maxParallel - inFlight, BackgroundParallelLocked(now) - (inFlight - liveInFlight));
            return free - HeldForOthersLocked(info.PrefixKey, now) < 2;
        }

        /// <summary>
        /// Seats among the warm conversations are reckoned from a measured lifetime; slots are counted. A new conversation
        /// that finds two of them idle takes nothing from anybody, since one is left for the next warm turn.
        /// The one cold prefill at a time (<c>cold-permit</c>) still holds.
        /// </summary>
        private bool MayTakeAnIdleSlotLocked(Waiter waiter, string reason, DateTime now)
        {
            if (waiter.Info.Class is not (AIRouterWorkClass.Agent or AIRouterWorkClass.Burst) || reason is not ("cohort-full" or "burst-cap" or "leaves-a-slot")
                || !FillsIdleSlotsLocked()) return false;
            int free = Math.Min(maxParallel - inFlight, BackgroundParallelLocked(now) - (inFlight - liveInFlight))
                - HeldForOthersLocked(waiter.Info.PrefixKey, now);
            return free >= 2 || free == 1 && now - waiter.EnqueuedAt >= LastSlotPatience;
        }

        private AIRouterFairUseLease AdmitLocked(Waiter self, DateTime now, bool pastDeadline)
        {
            var node = window.AddLast(new WindowEntry(now, self.Reserved));
            windowTokens += self.Reserved;
            inFlight++;
            totalAdmitted++;

            bool wasResident = residency.IsResident(self.Info.PrefixKey);
            TimeSpan? gap = residency.GapSinceLastDispatch(self.Info.PrefixKey, now);
            residency.OnDispatch(self.Info, now, pastDeadline);
            // A speech call has no prefill, so it must not hold the one cold-prefill permit. Nor does a
            // continuation whose prefix the provider still has, though it lost its seat in the cohort. A retry of
            // a prompt that was never answered is as cold as the first try.
            TimeSpan stillCached = lifetimeByBand ? survival.VerifiedLifetime() : survival.EffectiveLifetime();
            bool cold = !wasResident && !self.Info.IsPrefixless
                && !(SeparatePermitsLocked(now) && gap is { } idle && idle <= stillCached
                    && survival.AnsweredSince(self.Info.PrefixKey, now - idle));
            if (cold) coldInFlight++;
            CountSlackLocked(self.Info, +1);
            if (AIRouterResidencyScheduler.IsLive(self.Info.Class)) liveInFlight++;

            ConsumeGraceLocked(self.Info.PrefixKey);

            long queueDurationMs = (long)Math.Max(0, (now - self.EnqueuedAt).TotalMilliseconds);
            totalWaitedMs += queueDurationMs;
            if (queueDurationMs > maxWaitedMs) maxWaitedMs = queueDurationMs;
            if (queueDurationMs > 5_000) parkedAdmissions++;

            var lease = new AIRouterFairUseLease(this, node, queueDurationMs, self.Info, gap, wasResident, now)
            {
                HoldsColdPermit = cold,
                ParkedMs = self.StopWaiting(now),
            };
            inFlightLeases.Add(lease);
            return lease;
        }

        private void CountSlackLocked(in AIRouterWorkTicket info, int change)
        {
            if (info.IsPrefixless) return;
            if (info.Class == AIRouterWorkClass.OneShot) oneShotInFlight = Math.Max(0, oneShotInFlight + change);
            else if (info.Class == AIRouterWorkClass.Background) backgroundInFlight = Math.Max(0, backgroundInFlight + change);
        }

        /// <summary>
        /// Ordering. Interactive first because a human is blocked on it; then by cache deadline, so the
        /// request whose prefix is closest to being lost goes first. The inversion that falls out of
        /// this is deliberate: an already-cold request has nothing left to preserve, so it ranks behind
        /// warm ones — and as it waits its own park deadline approaches, which eventually promotes it.
        /// Ageing and de-prioritisation are the same mechanism, which is why there is no separate
        /// anti-starvation rule to keep in sync.
        /// </summary>
        private int Compare(Waiter a, Waiter b, DateTime now, TimeSpan lifetime, bool enforcing)
        {
            // A human waiting goes first in EVERY mode. Fifo and Observe switch off the cache-aware
            // machinery, not this rule, which has nothing to do with caching: with arrival order alone,
            // Klives' reply queued behind every background turn the fleet had already submitted.
            bool aLive = AIRouterResidencyScheduler.IsLive(a.Info.Class);
            bool bLive = AIRouterResidencyScheduler.IsLive(b.Info.Class);
            if (aLive != bLive) return aLive ? -1 : 1;

            if (!enforcing) return a.EnqueuedAt.CompareTo(b.EnqueuedAt);

            int band = Band(a, now).CompareTo(Band(b, now));
            if (band != 0) return band;

            int deadline = OrderingDeadline(a, now, lifetime).CompareTo(OrderingDeadline(b, now, lifetime));
            if (deadline != 0) return deadline;

            return a.EnqueuedAt.CompareTo(b.EnqueuedAt);
        }

        /// <summary>Not <see cref="AIRouterWorkTicket.ParkCeiling"/>: past that one a request ignores every rule and may
        /// take the slot kept for Klives. An overdue short question only moves up in the order and past two of them.</summary>
        private bool IsOverdueShortQuestion(Waiter waiter, DateTime now) => waiter.Info.IsShortQuestion
            && now >= waiter.EnqueuedAt + AIRouterResidencyScheduler.ShortQuestionPatience
            && (newcomersUseIdleSlots || shortQuestionsCatchUp && ReservedSlotsLocked(now) == 0);

        /// <summary>A long question or a background call that the agents have kept out for minutes. The minutes are counted
        /// from the end of the last of its kind: with fifty waiting, each would otherwise be overdue when the one before it
        /// ended, and the agents would have two slots for as long as that goes on.</summary>
        private bool IsOverdueSlack(Waiter waiter, DateTime now) => newcomersUseIdleSlots
            && AIRouterResidencyScheduler.IsSlackOnly(waiter.Info.Class) && !waiter.Info.IsPrefixless && SlackInFlightLocked(waiter.Info.Class, now) == 0
            && now >= waiter.EnqueuedAt + AIRouterResidencyScheduler.SlackPatience
            && now >= (waiter.Info.Class == AIRouterWorkClass.Background ? backgroundEndedAt : oneShotEndedAt) + AIRouterResidencyScheduler.SlackPatience;

        /// <summary>Within a band the earliest deadline goes first. An overdue short question goes ahead of everything but
        /// the turns whose prefix would be lost if they waited for one more call: that costs far more than its wait.
        /// Never more than half the lifetime is protected, or slow calls would put every warm turn ahead of it.
        /// A conversation that lost its seat while its tool ran goes by the age of its prefix like one that has it, at once
        /// while that may be saved, or else after a minute: ranked with the new ones, some waited eight minutes in the middle
        /// of their work. A council seat is asked for in the middle of a turn, so it counts from when it was asked for.</summary>
        private DateTime OrderingDeadline(Waiter waiter, DateTime now, TimeSpan lifetime)
        {
            if (!IsOverdueShortQuestion(waiter, now) && !IsOverdueSlack(waiter, now))
            {
                if (newcomersUseIdleSlots)
                {
                    if (residency.GapSinceLastDispatch(waiter.Info.PrefixKey, now) is { } gap
                        && (gap <= lifetime || now - waiter.EnqueuedAt >= AIRouterResidencyScheduler.ShortQuestionPatience)) return now - gap + lifetime;
                    if (waiter.Info.Class == AIRouterWorkClass.Burst) return waiter.EnqueuedAt + lifetime;
                }
                return residency.Deadline(waiter.Info, waiter.EnqueuedAt, lifetime);
            }
            TimeSpan oneMoreCall = survival.WarmServiceTime();
            return now + (oneMoreCall < lifetime / 2 ? oneMoreCall : lifetime / 2);
        }

        /// <summary>The waiter's priority band. Work that carries its own wait limit joins the agent turns
        /// once it is overdue, so a saturated fleet can slow it down but never starve it.</summary>
        private int Band(Waiter waiter, DateTime now)
        {
            int band = AIRouterResidencyScheduler.Band(waiter.Info.Class);
            return IsOverdueShortQuestion(waiter, now) || IsOverdueSlack(waiter, now) || waiter.Info.ParkCeiling is { } ceiling && now >= waiter.EnqueuedAt + ceiling
                ? Math.Min(band, AIRouterResidencyScheduler.Band(AIRouterWorkClass.Agent)) : band;
        }

        private bool HasCapacityForLocked(Waiter self, DateTime now, bool pastDeadline, out string reason)
        {
            reason = "";
            bool live = AIRouterResidencyScheduler.IsLive(self.Info.Class);
            // A human waiting, or a request that has already waited out its park ceiling, takes a
            // reserved slot rather than idling behind it.
            bool preempts = live || pastDeadline;
            int heldForOthers = preempts ? 0 : HeldForOthersLocked(self.Info.PrefixKey, now);
            if (inFlight + heldForOthers >= maxParallel) { reason = "held-for-returning"; return false; }
            if (live) return true;

            // A live conversation holds one slot back: background work counts only against the rest,
            // so it can fill them alongside a live request but never take the last free one.
            int reserved = ReservedSlotsLocked(now);
            if (reserved == 0 || inFlight - liveInFlight + heldForOthers < maxParallel - reserved) return true;
            reason = "kept-for-klives";
            return false;
        }

        /// <summary>Free slots being held for conversations other than this one.</summary>
        private int HeldForOthersLocked(string prefixKey, DateTime now)
        {
            // Checked here as well as at the point a grace is granted, so that switching the mode
            // under load takes effect on the very next decision instead of after the outstanding
            // reservations time out. Leaving them in the dictionary is deliberate: flipping back to
            // Enforce within the window then resumes with the state it had.
            if (mode != AIRouterSchedulerMode.Enforce) return 0;
            int held = 0;
            foreach (var kv in graces)
                if (kv.Value.UntilUtc > now && !string.Equals(kv.Key, prefixKey, StringComparison.Ordinal)) held++;
            return held;
        }

        private void ExpireGraces(DateTime now)
        {
            if (graces.Count == 0) return;
            List<string>? drop = null;
            foreach (var kv in graces)
                // A consumed entry belongs to a turn in flight and carries the chain's count and start;
                // dropping it here would restart both caps on every turn.
                if (kv.Value.UntilUtc <= now && !kv.Value.Consumed) (drop ??= new List<string>()).Add(kv.Key);
            if (drop != null) foreach (string key in drop) graces.Remove(key);
        }

        private void ConsumeGraceLocked(string prefixKey)
        {
            if (graces.TryGetValue(prefixKey, out GraceState state))
                graces[prefixKey] = state with { UntilUtc = DateTime.MinValue, Consumed = true };
        }

        private void OfferGraceLocked(AIRouterFairUseLease lease, DateTime now)
        {
            // The turn that consumed this chain's last grace is over: either it is granted another below,
            // or the chain ends here.
            graces.Remove(lease.Info.PrefixKey, out GraceState existing);

            // A reservation is part of the cache-aware policy, not the rate limiter: it idles a free
            // slot that the longest-waiting caller could have taken. So it belongs to Enforce only.
            // Observe must not grant one either — its whole contract is that it computes the policy's
            // decisions without any of them reaching dispatch.
            if (mode != AIRouterSchedulerMode.Enforce) return;

            // Only a conversation that can actually reuse a prefix is worth idling a slot for, and only
            // while it is still in the warm cohort.
            if (lease.Info.Class is not (AIRouterWorkClass.Interactive or AIRouterWorkClass.Agent)) return;
            if (!residency.IsResident(lease.Info.PrefixKey)) return;

            // Never let reservations own every slot. A grace window is a bet that one conversation
            // comes straight back; with three slots and more conversations than that, taking the bet
            // on all of them at once stalls everybody else for the full window on every release — a
            // queue that idles its own capacity waiting for callers who are not coming.
            int active = 0;
            foreach (var kv in graces)
                if (kv.Value.UntilUtc > now && !string.Equals(kv.Key, lease.Info.PrefixKey, StringComparison.Ordinal))
                    active++;
            if (active >= BackgroundParallelLocked(now) - 1) return;

            DateTime startedAt = existing.StartedAt == default ? now : existing.StartedAt;
            // A retry is not progress: it must not spend the allowance that keeps a genuine tool loop
            // holding its slot, or a flapping provider would quietly exhaust it.
            int turns = lease.Info.Intent == AIRouterSlotIntent.Turn ? existing.Turns + 1 : existing.Turns;

            if (turns > MaxGraceTurns || now - startedAt > MaxGraceWall) return;
            graces[lease.Info.PrefixKey] = new GraceState(now + GraceWindow, startedAt, turns, Consumed: false);
        }

        /// <summary>
        /// Record that the router rate-limited us anyway (someone else is spending the same key, or a
        /// window boundary landed badly) and hold EVERY queued caller off until the cool-off expires.
        /// The provider may impose a longer restriction than its public per-minute windows.
        /// </summary>
        public void Penalize(TimeSpan coolOff)
        {
            if (coolOff <= TimeSpan.Zero) return;
            DateTime until = nowUtc() + coolOff;
            lock (sync)
            {
                if (until > penaltyUntilUtc) penaltyUntilUtc = until;
                totalPenalties++;
            }
        }

        /// <summary>How long the caller must wait before this request fits inside all three limits.</summary>
        private TimeSpan TimeUntilAdmissible(DateTime now, long reserved)
        {
            if (penaltyUntilUtc > now) return penaltyUntilUtc - now;

            TimeSpan wait = TimeSpan.Zero;
            if (window.Count + 1 > requestCeiling && window.First != null)
                wait = Expiry(window.First.Value, now);

            if (windowTokens + reserved > tokenCeiling)
            {
                // Walk the window oldest-first until enough reserved tokens have aged out.
                long mustFree = windowTokens + reserved - tokenCeiling;
                long freed = 0;
                for (var entry = window.First; entry != null; entry = entry.Next)
                {
                    freed += entry.Value.Tokens;
                    if (freed < mustFree) continue;
                    var tokenWait = Expiry(entry.Value, now);
                    if (tokenWait > wait) wait = tokenWait;
                    break;
                }
            }

            return wait;
        }

        private static TimeSpan Expiry(WindowEntry entry, DateTime now)
        {
            var remaining = entry.At + Window - now;
            // Never return zero for an entry we are waiting on: the caller would spin. One tick of
            // slack guarantees the entry is genuinely outside the window when it re-checks.
            return remaining > TimeSpan.Zero ? remaining + TimeSpan.FromMilliseconds(1) : TimeSpan.FromMilliseconds(1);
        }

        private void Prune(DateTime now)
        {
            DateTime cutoff = now - Window;
            while (window.First is { } first && first.Value.At <= cutoff)
            {
                windowTokens -= first.Value.Tokens;
                window.RemoveFirst();
            }
            if (window.Count == 0) windowTokens = 0; // defensive: reconciliation can never strand a residue
        }

        internal void ReleaseSlot(AIRouterFairUseLease lease)
        {
            lock (sync)
            {
                DateTime now = nowUtc();
                inFlight--;
                if (inFlight < 0) inFlight = 0;
                inFlightLeases.Remove(lease);
                GiveBackColdPermitLocked(lease);
                CountSlackLocked(lease.Info, -1);
                if (lease.Info.IsPrefixless) { } // speech takes seconds and has a limit of its own
                else if (lease.Info.Class == AIRouterWorkClass.Background) backgroundEndedAt = now;
                else if (lease.Info.Class == AIRouterWorkClass.OneShot && !lease.Info.IsShortQuestion) oneShotEndedAt = now;
                if (AIRouterResidencyScheduler.IsLive(lease.Info.Class) && liveInFlight > 0) liveInFlight--;
                residency.OnRelease(lease.Info.PrefixKey, now);
                OfferGraceLocked(lease, now);
                DispatchLocked();
            }
        }

        /// <summary>Returns the permit the first time only: the flag on the lease is what the release of the slot looks
        /// at later, so an early return can never be counted twice.</summary>
        private bool GiveBackColdPermitLocked(AIRouterFairUseLease lease)
        {
            if (!lease.HoldsColdPermit) return false;
            lease.HoldsColdPermit = false;
            if (coldInFlight > 0) coldInFlight--;
            return true;
        }

        /// <summary>The prefill is over: let the next cold prompt in, while this call keeps its slot.</summary>
        internal void ReleaseColdPermit(AIRouterFairUseLease lease)
        {
            lock (sync)
            {
                if (SeparatePermitsLocked(nowUtc()) && GiveBackColdPermitLocked(lease)) DispatchLocked();
            }
        }

        internal async Task ReleaseColdPermitAfterPrefillAsync(AIRouterFairUseLease lease)
        {
            await delay(BufferedPrefill, CancellationToken.None).ConfigureAwait(false);
            ReleaseColdPermit(lease);
        }

        /// <summary>
        /// Replace a request's pessimistic reservation with what the provider actually billed, freeing
        /// the difference for the callers queued behind it. Ignored once the entry has aged out.
        /// </summary>
        internal void Reconcile(LinkedListNode<WindowEntry> node, long actualTokens)
        {
            if (actualTokens < 0) return;
            lock (sync)
            {
                if (node.List != window) return; // already pruned out of the window
                long delta = actualTokens - node.Value.Tokens;
                node.Value = node.Value with { Tokens = actualTokens };
                windowTokens += delta;
                if (windowTokens < 0) windowTokens = 0;
                if (delta < 0) DispatchLocked();
            }
        }

        /// <summary>Feed one completed request's cache outcome back into the survival curve. This is
        /// the loop that lets the scheduler learn a lifetime nobody can configure.</summary>
        internal void RecordCacheOutcome(AIRouterFairUseLease lease, long promptTokens, long cachedTokens,
            TimeSpan occupancy)
            => survival.RecordOutcome(lease.Info.PrefixKey, lease.GapSinceLastDispatch, promptTokens,
                cachedTokens, lease.WasResident, lease.Info.Class == AIRouterWorkClass.OneShot,
                // The time of a turn is what seats are reckoned from, and a background answer takes minutes.
                newcomersUseIdleSlots && lease.Info.Class == AIRouterWorkClass.Background ? TimeSpan.Zero : occupancy, nowUtc());

        internal DateTime UtcNow() => nowUtc();

        internal readonly record struct WindowEntry(DateTime At, long Tokens);

        private readonly record struct GraceState(DateTime UntilUtc, DateTime StartedAt, int Turns, bool Consumed);

        private sealed class Waiter
        {
            private readonly Action? onRaised;

            internal Waiter(AIRouterWorkTicket info, long reserved, DateTime enqueuedAt, Action? onRaised)
            {
                this.onRaised = onRaised;
                Info = info;
                Reserved = reserved;
                EnqueuedAt = enqueuedAt;
            }

            /// <summary>Changes only while the request waits: everything counted at admission is counted from this.</summary>
            internal AIRouterWorkTicket Info { get; private set; }
            internal long Reserved { get; }
            internal DateTime EnqueuedAt { get; }

            internal void Raise()
            {
                Info = Info with { Class = AIRouterWorkClass.Interactive };
                onRaised?.Invoke();
            }

            private string? heldBackBy;
            private DateTime heldBackSince;
            private Dictionary<string, long>? parkedMs;

            /// <summary>What keeps this request in the queue from now on. The time until now is booked on what did before.</summary>
            internal void HeldBackBy(string? reason, DateTime now)
            {
                if (reason == heldBackBy) return;
                long ms = (long)(now - heldBackSince).TotalMilliseconds;
                if (heldBackBy != null && ms > 0)
                {
                    parkedMs ??= new Dictionary<string, long>();
                    parkedMs[heldBackBy] = parkedMs.GetValueOrDefault(heldBackBy) + ms;
                }
                heldBackBy = reason;
                heldBackSince = now;
            }

            /// <summary>The wait is over: how long each reason kept this request, or null when none did.</summary>
            internal Dictionary<string, long>? StopWaiting(DateTime now)
            {
                HeldBackBy(null, now);
                return parkedMs;
            }

            private readonly TaskCompletionSource granted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            /// <summary>Set, under the limiter's lock, by whichever pass admitted this request.</summary>
            internal AIRouterFairUseLease? Lease { get; private set; }
            internal Task Granted => granted.Task;

            internal void Grant(AIRouterFairUseLease lease)
            {
                Lease = lease;
                granted.TrySetResult();
            }
        }
    }

    /// <summary>
    /// One admitted AIRouter request. Disposing releases the parallel slot; the window entry lives on
    /// for the rest of the minute so the per-minute limits keep counting it.
    /// </summary>
    public sealed class AIRouterFairUseLease : IDisposable
    {
        private readonly AIRouterFairUseLimiter limiter;
        private readonly LinkedListNode<AIRouterFairUseLimiter.WindowEntry> node;
        private readonly DateTime grantedAtUtc;
        private TimeSpan occupancy;
        private int released;

        internal AIRouterFairUseLease(AIRouterFairUseLimiter limiter,
            LinkedListNode<AIRouterFairUseLimiter.WindowEntry> node, long queueDurationMs,
            AIRouterWorkTicket info, TimeSpan? gapSinceLastDispatch, bool wasResident, DateTime grantedAtUtc)
        {
            this.limiter = limiter;
            this.node = node;
            this.grantedAtUtc = grantedAtUtc;
            QueueDurationMs = queueDurationMs;
            Info = info;
            GapSinceLastDispatch = gapSinceLastDispatch;
            WasResident = wasResident;
        }

        /// <summary>Time spent waiting locally before this request was allowed to reach AIRouter.</summary>
        public long QueueDurationMs { get; }

        /// <summary>That wait by what kept the request in the queue (one of the scheduler's park reasons, or slots-full,
        /// held-for-returning, kept-for-klives, rate-window, cool-off). Null when it did not wait.</summary>
        internal Dictionary<string, long>? ParkedMs { get; init; }

        internal AIRouterWorkTicket Info { get; }

        /// <summary>How long since this exact prefix was last sent, or null if it has never been sent.
        /// Null means a genuine cold start with no reusable prefix — which must NOT count against
        /// prefix efficiency, because nothing was wasted.</summary>
        internal TimeSpan? GapSinceLastDispatch { get; }

        internal bool WasResident { get; }

        /// <summary>This call holds the fleet's one cold-prefill permit. Written under the limiter's lock.</summary>
        internal bool HoldsColdPermit { get => holdsColdPermit; set => holdsColdPermit = value; }
        private volatile bool holdsColdPermit;

        /// <summary>The first output arrived, so the prompt has been read. Does nothing after the first time.</summary>
        internal void PrefillIsOver() { if (HoldsColdPermit) limiter.ReleaseColdPermit(this); }

        /// <summary>The answer comes back in one piece, so nothing will say when the prefill ends: a timer does.</summary>
        internal void AnswerIsBuffered() { if (HoldsColdPermit) _ = limiter.ReleaseColdPermitAfterPrefillAsync(this); }

        internal DateTime GrantedAtUtc => grantedAtUtc;

        /// <summary>Book the provider's own token count against the window in place of our estimate.</summary>
        public void ReportActualTokens(long totalTokens) => limiter.Reconcile(node, totalTokens);

        /// <summary>
        /// Report what the provider actually served from cache. Called from the usage-reporting path,
        /// which on the buffered route runs AFTER disposal and on the streaming route runs before it —
        /// so the occupancy is taken from the recorded value when it exists and measured live otherwise.
        /// </summary>
        internal void ReportCacheOutcome(long promptTokens, long cachedTokens)
        {
            TimeSpan spent = occupancy > TimeSpan.Zero ? occupancy : limiter.UtcNow() - grantedAtUtc;
            limiter.RecordCacheOutcome(this, promptTokens, cachedTokens, spent);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            occupancy = limiter.UtcNow() - grantedAtUtc;
            limiter.ReleaseSlot(this);
        }
    }
}
