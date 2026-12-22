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
                    SafeModeKinds = safeModeKinds.ToList()
                };
        }

        /// <summary>Put back stored switches and safe mode. Adds to what is set now and never clears anything.</summary>
        public void RestoreState(EmergencyControlsState state)
        {
            foreach (var s in state.Switches) switches.TryAdd(s.Key, s);
            lock (safeModeLock)
            {
                if (state.SafeModeActive && !SafeModeActive)
                {
                    SafeModeActive = true;
                    SafeModeReason = state.SafeModeReason;
                    SafeModeSinceUtc = state.SafeModeSinceUtc ?? DateTime.UtcNow;
                    SafeModeTriggeredBy = state.SafeModeTriggeredBy;
                    SafeModeTrigger = state.SafeModeTrigger;
                    safeModeKinds.UnionWith(state.SafeModeKinds);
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
        /// Trip safe mode. Automated proposals stop firm-wide until it is explicitly cleared.
        ///
        /// Several automatic checks repeat for as long as their condition lasts, some describing the
        /// same condition in different words. While safe mode is on, each kind of check
        /// (<paramref name="trigger"/>, or who called when it names none) is recorded once until safe
        /// mode is cleared, and none of them moves the time it was first tripped. A hold set by hand
        /// keeps its own reason.
        /// </summary>
        public void EnterSafeMode(string reason, string triggeredBy, bool automatic = false, string? trigger = null)
        {
            lock (safeModeLock)
            {
                if (SafeModeActive && SafeModeReason == reason) return;
                string? kind = automatic ? trigger ?? triggeredBy : null;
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
                SafeModeActive = false;
                was = SafeModeReason ?? "";
                SafeModeReason = null;
                SafeModeSinceUtc = null;
                SafeModeTriggeredBy = null;
                SafeModeTrigger = null;
                safeModeKinds.Clear();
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
        /// Whether someone stopped this scope on purpose: a kill switch that covers it, or safe mode set by
        /// hand. Safe mode a check tripped does not count: it comes and goes with its condition, so it
        /// holds back new exposure while it lasts and switches nothing off.
        /// </summary>
        public bool IsStoppedByHand(VenueId venue, string? accountId, string? strategyId, out string? reason)
        {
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

        /// <summary>Evaluate the automatic safe-mode triggers (the scheduled reconciliation pass calls
        /// it); trips once per check while that check stays breached.</summary>
        public void EvaluateAutomaticTriggers(RiskPortfolioState portfolio, RiskOperationalState ops, RiskLimits limits)
        {
            if (portfolio.DailyRealizedPnL <= -Math.Abs(limits.MaxFirmDailyLoss))
                EnterSafeMode($"Daily loss {portfolio.DailyRealizedPnL:F2} breached the {limits.MaxFirmDailyLoss:F2} firm limit",
                    "risk-engine", automatic: true, trigger: "daily_loss");

            else if (portfolio.DrawdownPercent > limits.MaxDrawdownPercent)
                EnterSafeMode($"Drawdown {portfolio.DrawdownPercent:F2}% breached the {limits.MaxDrawdownPercent:F2}% limit",
                    "risk-engine", automatic: true, trigger: "drawdown");

            else if (ops.UnknownOrders > limits.MaxUnresolvedUnknownOrders)
                EnterSafeMode($"{ops.UnknownOrders} order(s) with an unproven outcome", "risk-engine", automatic: true, trigger: "unknown_orders");

            else if (ops.UnreconciledBreaks > limits.MaxUnreconciledBreaks)
                EnterSafeMode($"{ops.UnreconciledBreaks} unresolved reconciliation break(s)", "risk-engine", automatic: true, trigger: "reconciliation_breaks");

            else if (ops.RecentRejections >= limits.RepeatedRejectionThreshold)
                EnterSafeMode($"{ops.RecentRejections} repeated broker rejections", "risk-engine", automatic: true, trigger: "repeated_rejections");
        }
    }
}
