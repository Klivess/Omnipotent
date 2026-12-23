using Omnipotent.Services.OmniTrader.Venues;
using System.Collections.Concurrent;

namespace Omnipotent.Services.OmniTrader.Risk
{
    public enum KillScopeKind { Firm, Venue, Account, Strategy }

    public sealed class KillSwitch
    {
        public required KillScopeKind Kind { get; init; }
        /// <summary>Empty for <see cref="KillScopeKind.Firm"/>; otherwise the venue/account/strategy key.</summary>
        public string Scope { get; init; } = "";
        public required string Reason { get; init; }
        public required string TriggeredBy { get; init; }
        public DateTime TriggeredUtc { get; init; } = DateTime.UtcNow;
        public bool Automatic { get; init; }

        public string Key => $"{Kind}:{Scope}".ToLowerInvariant();
    }

    /// <summary>Everything an operator set here, in a form that can be stored and put back after a restart.</summary>
    public sealed class EmergencyControlsState
    {
        public List<KillSwitch> Switches { get; set; } = new();
        public bool SafeModeActive { get; set; }
        public string? SafeModeReason { get; set; }
        public DateTime? SafeModeSinceUtc { get; set; }
        public string? SafeModeTriggeredBy { get; set; }
        public string? SafeModeTrigger { get; set; }
        /// <summary>Automatic checks already recorded in this safe-mode episode.</summary>
        public List<string> SafeModeKinds { get; set; } = new();
        /// <summary>The automatic checks still breached, and why.</summary>
        public Dictionary<string, string> SafeModeConditions { get; set; } = new();
        /// <summary>Those of them that hold live sessions back too, and why. Null when it was stored before this was kept.</summary>
        public Dictionary<string, string>? SafeModeSessionHolds { get; set; }
    }

    /// <summary>
    /// Firm-wide emergency authority: disable new automated proposals, and trip safe mode when the
    /// platform's own thresholds are breached.
    ///
    /// This class deliberately does **not** close positions. Reducing exposure changes the firm's
    /// economic state and is a separate, strongly-confirmed action that previews what it will do —
    /// killing automation and unwinding a book are different decisions with different blast radii.
    /// </summary>
    public sealed class EmergencyControls
    {
        private readonly ConcurrentDictionary<string, KillSwitch> switches = new(StringComparer.OrdinalIgnoreCase);
        private readonly Action<string, string>? onChange;

        public bool SafeModeActive { get; private set; }
        public string? SafeModeReason { get; private set; }
        public DateTime? SafeModeSinceUtc { get; private set; }
        public string? SafeModeTriggeredBy { get; private set; }
        /// <summary>Which automatic check the reason came from ("daily_loss", "drawdown", …); null when set by hand.</summary>
        public string? SafeModeTrigger { get; private set; }
        private readonly HashSet<string> safeModeKinds = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The checks in <see cref="EvaluateAutomaticTriggers"/>. Whoever finds one of them breached first
        /// passes the same name, so that the check can later say it no longer is.</summary>
        public const string DailyLoss = "daily_loss", Drawdown = "drawdown", UnknownOrders = "unknown_orders",
            ReconciliationBreaks = "reconciliation_breaks", RepeatedRejections = "repeated_rejections";

        /// <param name="SessionReason">Why it holds live sessions back too; null when it does not (see <see cref="IsSessionBlocked"/>).</param>
        private sealed record Condition(string Reason, string By, DateTime SeenUtc, string? SessionReason);
        /// <summary>The automatic checks breached right now. <see cref="SafeModeReason"/> names only one of them.</summary>
        private readonly Dictionary<string, Condition> conditions = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Whether one of them holds live sessions back too; stored when it changes.</summary>
        private bool HoldsSessions => conditions.Values.Any(c => c.SessionReason != null);
        /// <summary>Where live sessions trade. An unknown order or a break anywhere else is no reason to hold them back.</summary>
        public static bool IsSessionVenue(VenueId venue, TradingEnvironment environment) => venue == VenueId.Kraken && environment == TradingEnvironment.Live;
        private static bool IsDrawdown(string? kind) => string.Equals(kind, Drawdown, StringComparison.OrdinalIgnoreCase);
        private readonly object safeModeLock = new();

        /// <summary>
        /// Where switch and safe-mode changes are stored. Without it they live only in memory and a
        /// restart silently clears what the operator set; the owner restores them with
        /// <see cref="RestoreState"/> before anything trades.
        /// </summary>
        public Func<EmergencyControlsState, Task>? Persist { get; set; }
        private readonly SemaphoreSlim persistGate = new(1, 1);

        public EmergencyControls(Action<string, string>? onChange = null) => this.onChange = onChange;

        public EmergencyControlsState ExportState()
        {
            lock (safeModeLock)
                return new()
                {
                    Switches = switches.Values.ToList(),
                    SafeModeActive = SafeModeActive,
                    SafeModeReason = SafeModeReason,
                    SafeModeSinceUtc = SafeModeSinceUtc,
                    SafeModeTriggeredBy = SafeModeTriggeredBy,
                    SafeModeTrigger = SafeModeTrigger,
                    SafeModeKinds = safeModeKinds.ToList(),
                    SafeModeConditions = conditions.ToDictionary(c => c.Key, c => c.Value.Reason),
                    SafeModeSessionHolds = conditions.Where(c => c.Value.SessionReason != null).ToDictionary(c => c.Key, c => c.Value.SessionReason!)
                };
        }

        /// <summary>Put back stored switches and safe mode. Adds to what is set now and never clears anything.</summary>
        public void RestoreState(EmergencyControlsState state)
        {
            foreach (var s in state.Switches) switches.TryAdd(s.Key, s);
            lock (safeModeLock)
            {
                // A stored hold set by hand takes the place of an automatic one, which would clear itself.
                if (state.SafeModeActive && (!SafeModeActive || state.SafeModeTrigger == null && SafeModeTrigger != null))
                {
                    SafeModeActive = true;
                    SafeModeReason = state.SafeModeReason;
                    SafeModeSinceUtc = state.SafeModeSinceUtc ?? DateTime.UtcNow;
                    SafeModeTriggeredBy = state.SafeModeTriggeredBy;
                    SafeModeTrigger = state.SafeModeTrigger;
                    safeModeKinds.UnionWith(state.SafeModeKinds);
                    var stored = new Dictionary<string, string>(state.SafeModeConditions);
                    if (state.SafeModeTrigger != null) stored.TryAdd(state.SafeModeTrigger, state.SafeModeReason ?? ""); // stored before the conditions were
                    foreach (var (kind, reason) in stored)
                    {
                        string? holds = state.SafeModeSessionHolds is { } known ? known.GetValueOrDefault(kind) : IsDrawdown(kind) ? null : reason;
                        conditions.TryAdd(kind, new Condition(reason, state.SafeModeTriggeredBy ?? "", DateTime.MinValue, holds));
                    }
                }
            }
            if (state.Switches.Count > 0 || state.SafeModeActive)
                onChange?.Invoke("emergency_state_restored",
                    $"{state.Switches.Count} kill switch(es){(state.SafeModeActive ? $", safe mode: {state.SafeModeReason}" : "")}");
        }

        /// <summary>Writes the current state; writes run one at a time and each takes the state as it is
        /// when it runs, so the last write always holds the latest change.</summary>
        private void QueuePersist()
        {
            var persist = Persist;
            if (persist == null) return;
            _ = Task.Run(async () =>
            {
                await persistGate.WaitAsync();
                try { await persist(ExportState()); }
                catch (Exception ex) { onChange?.Invoke("emergency_state_persist_failed", ex.Message); }
                finally { persistGate.Release(); }
            });
        }

        public IReadOnlyList<KillSwitch> Active => switches.Values.OrderByDescending(s => s.TriggeredUtc).ToList();

        /// <summary>
        /// Trip safe mode. Automated proposals stop firm-wide until it is cleared: by hand when it was set by
        /// hand, otherwise as soon as no automatic check is breached any more.
        ///
        /// Several automatic checks repeat for as long as their condition lasts, some describing the
        /// same condition in different words. While safe mode is on, each kind of check
        /// (<paramref name="trigger"/>, or who called when it names none) is recorded once until safe
        /// mode is cleared, and none of them moves the time it was first tripped. A hold set by hand
        /// keeps its own reason.
        /// </summary>
        /// <param name="holdsSessions">Whether what an automatic check found is a reason to hold live sessions back
        /// too: not when it is at a venue they do not trade (<see cref="IsSessionVenue"/>).</param>
        public void EnterSafeMode(string reason, string triggeredBy, bool automatic = false, string? trigger = null, bool holdsSessions = true)
            => EnterSafeMode(reason, triggeredBy, automatic, trigger, holdsSessions && !IsDrawdown(trigger) ? reason : null, DateTime.MinValue);

        /// <param name="sessionReason">Why it holds live sessions back too, or null.</param>
        /// <param name="measuredFromUtc">For a check that measured everything, when that began. Whoever reports one
        /// thing it found knows nothing of the rest and gives <see cref="DateTime.MinValue"/>.</param>
        private void EnterSafeMode(string reason, string triggeredBy, bool automatic, string? trigger, string? sessionReason, DateTime measuredFromUtc)
        {
            lock (safeModeLock)
            {
                string? kind = automatic ? trigger ?? triggeredBy : null;
                if (kind != null)
                {
                    bool held = HoldsSessions;
                    if (conditions.TryGetValue(kind, out var known) && known.SeenUtc >= measuredFromUtc) sessionReason ??= known.SessionReason;
                    conditions[kind] = new Condition(reason, triggeredBy, DateTime.UtcNow, sessionReason);
                    if (SafeModeActive && held != HoldsSessions) QueuePersist();
                }
                // Set by hand over an automatic hold, the same words still make it a hold that stays.
                if (SafeModeActive && SafeModeReason == reason && (kind != null || SafeModeTrigger == null)) return;
                if (SafeModeActive && kind != null)
                {
                    bool firstOfKind = safeModeKinds.Add(kind);
                    if (SafeModeTrigger != null && (firstOfKind || SafeModeTrigger == kind))
                    {
                        SafeModeReason = reason;
                        SafeModeTriggeredBy = triggeredBy;
                        SafeModeTrigger = kind;
                    }
                    if (!firstOfKind) return;
                }
                else
                {
                    SafeModeActive = true;
                    SafeModeReason = reason;
                    SafeModeSinceUtc = DateTime.UtcNow;
                    SafeModeTriggeredBy = triggeredBy;
                    SafeModeTrigger = kind;
                    if (kind != null) safeModeKinds.Add(kind);
                }
            }
            onChange?.Invoke("safe_mode_entered", $"{reason} (by {triggeredBy}{(automatic ? ", automatic" : "")})");
            QueuePersist();
        }

        public void ExitSafeMode(string clearedBy)
        {
            string was;
            lock (safeModeLock)
            {
                if (!SafeModeActive) return;
                was = Clear();
            }
            onChange?.Invoke("safe_mode_cleared", $"cleared by {clearedBy} (was: {was})");
            QueuePersist();
        }

        // Call under the lock. Returns the reason it had.
        private string Clear()
        {
            string was = SafeModeReason ?? "";
            SafeModeActive = false;
            SafeModeReason = null;
            SafeModeSinceUtc = null;
            SafeModeTriggeredBy = null;
            SafeModeTrigger = null;
            safeModeKinds.Clear();
            conditions.Clear();
            return was;
        }

        /// <summary>One automatic check is known not to be breached any more. Safe mode ends with the last of
        /// them; one set by hand stays.</summary>
        public void ConditionCleared(string trigger, string clearedBy)
            => DropConditions((kind, _) => string.Equals(kind, trigger, StringComparison.OrdinalIgnoreCase), clearedBy);

        private void DropConditions(Func<string, Condition, bool> gone, string clearedBy)
        {
            string was;
            lock (safeModeLock)
            {
                bool held = HoldsSessions;
                foreach (var kind in conditions.Where(c => gone(c.Key, c.Value)).Select(c => c.Key).ToList()) conditions.Remove(kind);
                if (!SafeModeActive) return;
                if (SafeModeTrigger == null || conditions.Count > 0)
                {
                    // The reason shown is one that still holds.
                    if (SafeModeTrigger != null && !conditions.ContainsKey(SafeModeTrigger))
                    {
                        var (kind, left) = conditions.First();
                        SafeModeTrigger = kind;
                        SafeModeReason = left.Reason;
                        SafeModeTriggeredBy = left.By;
                    }
                    if (held != HoldsSessions) QueuePersist();
                    return;
                }
                was = Clear();
            }
            onChange?.Invoke("safe_mode_cleared", $"cleared by {clearedBy} (was: {was})");
            QueuePersist();
        }

        public void Engage(KillSwitch killSwitch)
        {
            switches[killSwitch.Key] = killSwitch;
            onChange?.Invoke("killswitch_engaged", $"{killSwitch.Key}: {killSwitch.Reason} (by {killSwitch.TriggeredBy})");
            QueuePersist();
        }

        public bool Release(KillScopeKind kind, string scope, string releasedBy)
        {
            string key = $"{kind}:{scope}".ToLowerInvariant();
            if (!switches.TryRemove(key, out _)) return false;
            onChange?.Invoke("killswitch_released", $"{key} released by {releasedBy}");
            QueuePersist();
            return true;
        }

        /// <summary>Whether automated exposure is currently permitted for a given scope. Returns the
        /// blocking reason so the UI and the risk decision can both explain the block.</summary>
        public bool IsBlocked(VenueId venue, string? accountId, string? strategyId, out string? reason)
            => IsBlocked(venue, accountId, strategyId, reducesExposure: false, out reason);

        /// <summary>
        /// As above, for an order the risk engine found only reduces a held position
        /// (<see cref="RiskDecision.ReducesExposure"/>). Switches and safe mode stop new exposure; they
        /// must not stop the book being cut, which is what an operator reaches for when they are on.
        /// </summary>
        public bool IsBlocked(VenueId venue, string? accountId, string? strategyId, bool reducesExposure, out string? reason)
        {
            reason = null;
            if (reducesExposure) return false;
            if (SafeModeActive) { reason = SafeModeReason ?? "safe mode active"; return true; }
            return IsSwitchedOff(venue, accountId, strategyId, out reason);
        }

        /// <summary>
        /// Whether a live engine session may not open or add exposure. As <see cref="IsBlocked(VenueId, string?, string?, out string?)"/>,
        /// except that some automatic checks do not stop one. Drawdown is measured on everything Klives owns, his own
        /// coins and shares included, and can last for months, while a session has its own loss and size caps. An
        /// unknown order or a break counts only at Kraken Live (see <see cref="IsSessionVenue"/>), and an order Klives
        /// placed there himself not at all: it can rest as long.
        /// </summary>
        public bool IsSessionBlocked(VenueId venue, string? accountId, string? strategyId, out string? reason)
        {
            lock (safeModeLock)
                if (SafeModeActive)
                {
                    if (SafeModeTrigger == null || conditions.Count == 0) { reason = SafeModeReason ?? "safe mode active"; return true; }
                    foreach (var condition in conditions.Values)
                        if (condition.SessionReason != null) { reason = condition.SessionReason; return true; }
                }
            return IsSwitchedOff(venue, accountId, strategyId, out reason);
        }

        /// <summary>
        /// Whether someone stopped this scope on purpose: a kill switch that covers it, or safe mode set by
        /// hand. Safe mode a check tripped does not count: it comes and goes with its condition, so it
        /// holds back new exposure while it lasts and switches nothing off.
        /// </summary>
        public bool IsStoppedByHand(VenueId venue, string? accountId, string? strategyId, out string? reason)
        {
            // Read together: a hold that is just starting or ending would otherwise look like one without a trigger.
            lock (safeModeLock)
                if (SafeModeActive && SafeModeTrigger == null) { reason = SafeModeReason ?? "safe mode active"; return true; }
            return IsSwitchedOff(venue, accountId, strategyId, out reason);
        }

        private bool IsSwitchedOff(VenueId venue, string? accountId, string? strategyId, out string? reason)
        {
            reason = null;
            if (switches.TryGetValue($"{KillScopeKind.Firm}:".ToLowerInvariant(), out var firm))
            { reason = firm.Reason; return true; }

            if (switches.TryGetValue($"{KillScopeKind.Venue}:{venue}".ToLowerInvariant(), out var v))
            { reason = v.Reason; return true; }

            if (!string.IsNullOrWhiteSpace(accountId)
                && switches.TryGetValue($"{KillScopeKind.Account}:{accountId}".ToLowerInvariant(), out var a))
            { reason = a.Reason; return true; }

            if (!string.IsNullOrWhiteSpace(strategyId)
                && switches.TryGetValue($"{KillScopeKind.Strategy}:{strategyId}".ToLowerInvariant(), out var s))
            { reason = s.Reason; return true; }

            return false;
        }

        /// <summary>
        /// Evaluate the automatic safe-mode triggers (the scheduled reconciliation pass calls it). Trips once per
        /// check while that check stays breached, and ends an automatic safe mode when none is breached any more.
        /// </summary>
        /// <param name="measuredFromUtc">When reading these figures began. What was reported breached after that
        /// is not in them, so it stays.</param>
        public void EvaluateAutomaticTriggers(RiskPortfolioState portfolio, RiskOperationalState ops, RiskLimits limits, DateTime? measuredFromUtc = null)
        {
            var breached = new Dictionary<string, (string Reason, string? ForSessions)>(StringComparer.OrdinalIgnoreCase);
            static string Unproven(int orders) => $"{orders} order(s) with an unproven outcome";
            static string Unresolved(int breaks) => $"{breaks} unresolved reconciliation break(s)";
            if (portfolio.DailyRealizedPnL <= -Math.Abs(limits.MaxFirmDailyLoss))
                Both(DailyLoss, $"Daily loss {portfolio.DailyRealizedPnL:F2} breached the {limits.MaxFirmDailyLoss:F2} firm limit");
            if (portfolio.DrawdownPercent > limits.MaxDrawdownPercent)
                breached[Drawdown] = ($"Drawdown {portfolio.DrawdownPercent:F2}% breached the {limits.MaxDrawdownPercent:F2}% limit", null);
            if (ops.UnknownOrders > limits.MaxUnresolvedUnknownOrders)
                breached[UnknownOrders] = (Unproven(ops.UnknownOrders),
                    ops.UnknownOrdersHoldingSessions > limits.MaxUnresolvedUnknownOrders ? Unproven(ops.UnknownOrdersHoldingSessions) + " at Kraken" : null);
            if (ops.UnreconciledBreaks > limits.MaxUnreconciledBreaks)
                breached[ReconciliationBreaks] = (Unresolved(ops.UnreconciledBreaks),
                    ops.BreaksHoldingSessions > limits.MaxUnreconciledBreaks ? Unresolved(ops.BreaksHoldingSessions) + " at Kraken" : null);
            if (ops.RecentRejections >= limits.RepeatedRejectionThreshold)
                Both(RepeatedRejections, $"{ops.RecentRejections} repeated broker rejections");

            foreach (var (trigger, (reason, forSessions)) in breached)
                EnterSafeMode(reason, "risk-engine", automatic: true, trigger, forSessions, measuredFromUtc ?? DateTime.MaxValue);

            DropConditions((kind, condition) => !breached.ContainsKey(kind)
                && (measuredFromUtc == null || condition.SeenUtc < measuredFromUtc)
                // A drawdown that cannot be measured reads as none.
                && (portfolio.DrawdownMeasured || !IsDrawdown(kind)), "risk-engine");

            void Both(string trigger, string reason) => breached[trigger] = (reason, reason);
        }
    }
}
