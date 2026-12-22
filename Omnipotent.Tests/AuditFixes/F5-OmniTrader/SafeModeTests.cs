using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;
using Omnipotent.Tests.AuditFixes.P004OmniTrader;

namespace Omnipotent.Tests.AuditFixes.F5_OmniTrader
{
    /// <summary>auto-safe-mode-stops-live-bots-until-klives and trimmed-close-not-reduce-only.</summary>
    public class SafeModeTests
    {
        private static readonly RiskPortfolioState Healthy = new() { Equity = 100m, PeakEquity = 100m };
        private static readonly RiskPortfolioState Down16 = new() { Equity = 84m, PeakEquity = 100m };
        private static readonly RiskOperationalState Quiet = new();
        private readonly RiskLimits limits = new();
        private readonly List<string> changes = new();
        private readonly EmergencyControls controls;
        private readonly FakeVenue venue = new();
        private readonly FirmGatedOrderRouter router;
        private decimal held;

        public SafeModeTests()
        {
            controls = new EmergencyControls((action, _) => { lock (changes) changes.Add(action); });
            router = new FirmGatedOrderRouter(venue, () => controls, _ => _ => held);
        }

        private Task<OrderIntent> SendAsync(OrderSide side = OrderSide.Buy, decimal quantity = 1m, decimal leverage = 1m) => router.PlaceOrderAsync("dep", new OrderRequest
        {
            IntentId = Guid.NewGuid().ToString("N"), Side = side, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = quantity, Leverage = leverage
        });

        private async Task<bool> EntersAsync() => (await SendAsync()).Status == OrderStatus.Open;

        /// <summary>The scheduled loop is the only thing that ends an automatic safe mode, and a broker call that
        /// timed out ends in a TaskCanceledException.</summary>
        [Fact]
        public async Task ATimedOutBrokerCall_DoesNotEndTheLoopThatClearsSafeMode()
        {
            controls.EvaluateAutomaticTriggers(Healthy, new RiskOperationalState { RecentRejections = 5 }, limits);
            Assert.False(await EntersAsync());

            using var cts = new CancellationTokenSource();
            int passes = 0;
            var failures = new List<Exception>();
            await Omnipotent.Services.OmniTrader.FirmContext.RepeatAsync(TimeSpan.FromMinutes(5), () =>
            {
                if (++passes == 1) throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.");
                controls.EvaluateAutomaticTriggers(Healthy, Quiet, limits);
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            }, ex => { failures.Add(ex); return Task.CompletedTask; }, (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }, cts.Token);

            Assert.Equal(2, passes); // and its own cancellation ends it, unreported
            Assert.IsType<TaskCanceledException>(Assert.Single(failures));
            Assert.False(controls.SafeModeActive);
            Assert.True(await EntersAsync());
        }

        [Fact]
        public async Task EntriesResume_WhenTheRejectionsHaveAgedOut()
        {
            controls.EvaluateAutomaticTriggers(Healthy, new RiskOperationalState { RecentRejections = 5 }, limits);
            Assert.False(await EntersAsync());
            controls.EvaluateAutomaticTriggers(Healthy, new RiskOperationalState { RecentRejections = 4 }, limits);
            Assert.False(controls.SafeModeActive);
            Assert.True(await EntersAsync());
            Assert.Equal(new[] { "safe_mode_entered", "safe_mode_cleared" }, changes);
        }

        [Fact]
        public async Task EntriesResume_OnTheDayAfterADailyLoss()
        {
            controls.EvaluateAutomaticTriggers(new RiskPortfolioState { DailyRealizedPnL = -300m }, Quiet, limits);
            Assert.False(await EntersAsync());
            controls.EvaluateAutomaticTriggers(Healthy, Quiet, limits);
            Assert.True(await EntersAsync());
        }

        [Fact]
        public void WhatIsSetByHandStays()
        {
            controls.Engage(new KillSwitch { Kind = KillScopeKind.Venue, Scope = "Kraken", Reason = "stop", TriggeredBy = "klives" });
            controls.EnterSafeMode("away", "klives");
            controls.EvaluateAutomaticTriggers(Healthy, new RiskOperationalState { UnknownOrders = 1 }, limits);
            controls.EvaluateAutomaticTriggers(Healthy, Quiet, limits);
            controls.ConditionCleared(EmergencyControls.UnknownOrders, "reconciliation");
            Assert.True(controls.SafeModeActive);
            Assert.Equal("away", controls.SafeModeReason);
            Assert.Single(controls.Active);
        }

        [Fact]
        public void TheSameWordsSetByHand_TurnAnAutomaticHoldIntoOneThatStays()
        {
            controls.EnterSafeMode("breach", "risk-engine", automatic: true, trigger: EmergencyControls.DailyLoss);
            controls.EnterSafeMode("breach", "klives");
            controls.EvaluateAutomaticTriggers(Healthy, Quiet, limits);
            Assert.True(controls.SafeModeActive);
            Assert.True(controls.IsStoppedByHand(VenueId.Kraken, null, null, out _));
        }

        [Fact]
        public void EndsOnlyWithTheLastCause_AndNamesOneThatHolds()
        {
            controls.EvaluateAutomaticTriggers(Healthy, new RiskOperationalState { UnknownOrders = 1, UnreconciledBreaks = 1 }, limits);
            controls.ConditionCleared(EmergencyControls.ReconciliationBreaks, "klives");
            Assert.True(controls.SafeModeActive);
            Assert.Contains("unproven outcome", controls.SafeModeReason);
            controls.ConditionCleared(EmergencyControls.UnknownOrders, "reconciliation");
            Assert.False(controls.SafeModeActive);
        }

        [Fact]
        public void WhatWasReportedAfterTheMeasuringBegan_IsNotCleared()
        {
            var began = DateTime.UtcNow.AddSeconds(-1);
            controls.EnterSafeMode("1 order(s) with an unproven outcome", "order-service", automatic: true, trigger: EmergencyControls.UnknownOrders);
            controls.EvaluateAutomaticTriggers(Healthy, Quiet, limits, began);
            Assert.True(controls.SafeModeActive);
            controls.EvaluateAutomaticTriggers(Healthy, Quiet, limits, DateTime.UtcNow.AddSeconds(1));
            Assert.False(controls.SafeModeActive);
        }

        [Fact]
        public void ADrawdownThatCannotBeMeasured_IsNotOver()
        {
            controls.EvaluateAutomaticTriggers(Down16, Quiet, limits);
            controls.EvaluateAutomaticTriggers(new RiskPortfolioState { Equity = 84m, PeakEquity = 84m, DrawdownMeasured = false }, Quiet, limits);
            Assert.True(controls.SafeModeActive);
            controls.EvaluateAutomaticTriggers(Healthy, Quiet, limits);
            Assert.False(controls.SafeModeActive);
        }

        [Fact]
        public async Task ADrawdownAloneStopsTheFirm_NotASession()
        {
            controls.EvaluateAutomaticTriggers(Down16, Quiet, limits);
            Assert.True(controls.IsBlocked(VenueId.Kraken, null, null, out _));
            Assert.True(await EntersAsync());

            controls.EvaluateAutomaticTriggers(Down16, new RiskOperationalState { UnknownOrders = 1, UnknownOrdersHoldingSessions = 1 }, limits);
            var refused = await SendAsync();
            Assert.Equal(OrderStatus.Rejected, refused.Status);
            Assert.Contains("unproven outcome", refused.Error);

            controls.EvaluateAutomaticTriggers(Down16, Quiet, limits);
            Assert.True(controls.SafeModeActive);
            Assert.Contains("Drawdown", controls.SafeModeReason);
            Assert.True(await EntersAsync());

            controls.Engage(new KillSwitch { Kind = KillScopeKind.Firm, Scope = "", Reason = "stop", TriggeredBy = "klives" });
            Assert.False(await EntersAsync());
        }

        [Fact]
        public void ARestartKeepsWhatHolds()
        {
            controls.EvaluateAutomaticTriggers(Down16, new RiskOperationalState { UnknownOrders = 1, UnknownOrdersHoldingSessions = 1 }, limits);
            var after = new EmergencyControls();
            after.RestoreState(controls.ExportState());
            Assert.True(after.IsSessionBlocked(VenueId.Kraken, null, null, out _));
            after.EvaluateAutomaticTriggers(Down16, Quiet, limits, DateTime.UtcNow);
            Assert.False(after.IsSessionBlocked(VenueId.Kraken, null, null, out _));
            Assert.True(after.SafeModeActive);

            // Stored before the causes were: the one it names holds.
            var old = new EmergencyControls();
            old.RestoreState(new EmergencyControlsState { SafeModeActive = true, SafeModeReason = "Drawdown", SafeModeTrigger = EmergencyControls.Drawdown });
            old.EvaluateAutomaticTriggers(new RiskPortfolioState { DrawdownMeasured = false }, Quiet, limits);
            Assert.True(old.SafeModeActive);

            // Set by hand and stored, it takes the place of what a check tripped since the start.
            var hand = new EmergencyControls();
            hand.EnterSafeMode("breach", "risk-engine", automatic: true, trigger: EmergencyControls.DailyLoss);
            hand.RestoreState(new EmergencyControlsState { SafeModeActive = true, SafeModeReason = "away", SafeModeTriggeredBy = "klives" });
            hand.EvaluateAutomaticTriggers(Healthy, Quiet, limits);
            Assert.Equal("away", hand.SafeModeReason);
        }

        [Theory]
        [InlineData(2)] // turns the position over: cut to its close
        [InlineData(1)] // only the close
        public async Task ACloseThatGoesOutUnderSafeMode_IsReduceOnly(int quantity)
        {
            held = 1m;
            controls.EnterSafeMode("breach", "risk-engine", automatic: true);
            Assert.Equal(OrderStatus.Open, (await SendAsync(OrderSide.Sell, quantity, leverage: 3m)).Status);
            var sent = Assert.Single(venue.Placed);
            Assert.Equal((1m, 3m, true), (sent.Qty, sent.Leverage, sent.ReduceOnly));
        }
    }
}
