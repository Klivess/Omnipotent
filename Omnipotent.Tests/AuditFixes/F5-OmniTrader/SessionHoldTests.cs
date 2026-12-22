using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.Ops;
using Omnipotent.Services.OmniTrader.OrderFlow;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;
using Omnipotent.Tests.AuditFixes.P004OmniTrader;
using Omnipotent.Tests.AuditFixes.P010_OmniTrader;
using Omnipotent.Tests.AuditFixes.P020OmniTrader;

namespace Omnipotent.Tests.AuditFixes.F5_OmniTrader
{
    /// <summary>auto-safe-mode-stops-live-bots-until-klives: which unknown orders and breaks hold a live session.</summary>
    public class SessionHoldTests : TempDbTests
    {
        private readonly VenueRegistry venues = new();
        private readonly EmergencyControls controls = new();
        private readonly RiskLimits limits = new();
        private readonly FirmOrderRepository orders;
        private readonly FirmLedger ledger;
        private readonly AlertRepository alerts;
        private readonly OrderService service;
        private readonly ReconciliationService reconciliation;
        private readonly FirmGatedOrderRouter router;

        public SessionHoldTests()
        {
            var instruments = new InstrumentMaster(new InstrumentRepository(Db), venues);
            var breaks = new ReconciliationRepository(Db);
            orders = new FirmOrderRepository(Db);
            ledger = new FirmLedger(new LedgerRepository(Db), breaks, instruments);
            alerts = new AlertRepository(Db);
            var alerting = new AlertService(alerts);
            service = new OrderService(venues, instruments, new RiskEngine(() => limits), controls, orders, new RiskDecisionRepository(Db),
                ledger, alerting, new AuditRepository(Db), () => Task.FromResult(new RiskPortfolioState())) { AbsentAfter = TimeSpan.Zero };
            reconciliation = new ReconciliationService(venues, instruments, ledger, orders, breaks, new AccountRepository(Db), service, alerting, controls);
            router = new FirmGatedOrderRouter(new FakeVenue(), () => controls, _ => _ => 0m);
        }

        private ScriptedVenue At(VenueId id, TradingEnvironment environment)
        {
            var venue = new ScriptedVenue { Venue = id, Environment = environment };
            venues.Register(venue);
            return venue;
        }

        private static FirmOrder Order(VenueId venue, TradingEnvironment environment, string reference = "OT0123456789ABCDEF",
            FirmOrderState state = FirmOrderState.Submitting) => new()
        {
            Id = Guid.NewGuid().ToString("N"), ClientReference = reference, ProposalId = "p", RiskDecisionId = "d", Venue = venue, Environment = environment,
            AccountId = FirmLedger.AccountFor(venue, environment), InstrumentId = "crypto:BTC/USD", VenueSymbol = "XBTUSD",
            Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 1m, DecisionPrice = 100m, State = state
        };

        /// <summary>What the scheduled pass does, without the valuation.</summary>
        private async Task PassAsync()
        {
            await service.ReconcileOutstandingAsync();
            await reconciliation.ReconcileAllAsync("scheduled");
            await EvaluateAsync();
        }

        private async Task EvaluateAsync()
        {
            var from = DateTime.UtcNow;
            controls.EvaluateAutomaticTriggers(new RiskPortfolioState { Equity = 100m, PeakEquity = 100m }, await service.BuildOperationalStateAsync(null), limits, from);
        }

        private async Task<bool> EntersAsync() => (await router.PlaceOrderAsync("dep", new OrderRequest
        {
            IntentId = Guid.NewGuid().ToString("N"), Side = OrderSide.Buy, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 1m
        })).Status == OrderStatus.Open;

        private async Task AssertOnlyFirmOrdersAreBlockedAsync()
        {
            Assert.True(controls.SafeModeActive);
            Assert.True(controls.IsBlocked(VenueId.Kraken, null, null, out _));
            Assert.True(await EntersAsync());

            // Also after a restart.
            var after = new EmergencyControls();
            after.RestoreState(Newtonsoft.Json.JsonConvert.DeserializeObject<EmergencyControlsState>(Newtonsoft.Json.JsonConvert.SerializeObject(controls.ExportState()))!);
            Assert.True(after.IsBlocked(VenueId.Kraken, null, null, out _));
            Assert.False(after.IsSessionBlocked(VenueId.Kraken, null, null, out _));

            // What Klives sets himself stops the sessions all the same.
            controls.Engage(new KillSwitch { Kind = KillScopeKind.Firm, Reason = "stop", TriggeredBy = "klives" });
            Assert.False(await EntersAsync());
            controls.Release(KillScopeKind.Firm, "", "klives");
            controls.EnterSafeMode("away", "klives");
            await EvaluateAsync();
            Assert.False(await EntersAsync());
        }

        [Theory]
        [InlineData(VenueId.Kraken, TradingEnvironment.Live)]
        [InlineData(VenueId.Trading212, TradingEnvironment.Live)]
        public async Task AnOrderKlivesPlacedHimself_DoesNotHoldASession(VenueId id, TradingEnvironment environment)
        {
            At(id, environment).Working = () => new[]
            {
                new VenueOrderSnapshot { Venue = id, VenueOrderId = "HIS", VenueSymbol = "XBTUSD", Side = OrderSide.Buy, Quantity = 1m, Status = OrderStatus.Open }
            };
            await reconciliation.ReconcileAllAsync("scheduled");
            Assert.True(controls.SafeModeActive);
            Assert.True(await EntersAsync());
            await PassAsync();
            await AssertOnlyFirmOrdersAreBlockedAsync();
        }

        [Theory]
        [InlineData(VenueId.IG, TradingEnvironment.Demo)]
        [InlineData(VenueId.Trading212, TradingEnvironment.Demo)]
        [InlineData(VenueId.Trading212, TradingEnvironment.Live)]
        public async Task AnUnknownOrderThatIsNotTheSessions_DoesNotHoldThem(VenueId id, TradingEnvironment environment)
        {
            At(id, environment);
            var order = Order(id, environment);
            await orders.UpsertAsync(order);
            await service.ReconcileOutstandingAsync();
            Assert.True(controls.SafeModeActive);
            Assert.True(await EntersAsync());
            for (int i = 0; i < 5; i++) await PassAsync();
            Assert.Equal(FirmOrderState.Unknown, (await orders.GetAsync(order.Id))!.State);
            await AssertOnlyFirmOrdersAreBlockedAsync();
        }

        /// <summary>Earlier versions sent Kraken 24 characters, which it takes no order with. Left unknown, such an
        /// order kept its coin from being aligned, and that break held every session.</summary>
        [Fact]
        public async Task AKrakenOrderWithAReferenceKrakenRefuses_IsClosed_AndItsCoinIsAligned()
        {
            var kraken = At(VenueId.Kraken, TradingEnvironment.Live);
            void Hold(decimal quantity) => kraken.Holdings = () => new[]
                { new VenuePositionSnapshot { Venue = VenueId.Kraken, VenueSymbol = "crypto:BTC/USD", Quantity = quantity, Exposure = ExposureKind.Inventory } };
            decimal Held() => Assert.Single(ledger.Positions, p => p.InstrumentId == "crypto:BTC/USD").Quantity;
            Hold(2m);
            await PassAsync();
            Assert.Equal(2m, Held());
            var order = Order(VenueId.Kraken, TradingEnvironment.Live, "OT0123456789ABCDEF012345");
            await orders.UpsertAsync(order);
            kraken.Snapshot = _ => throw new HttpRequestException("no answer is needed");

            // Not at once: only when it is old enough.
            service.AbsentAfter = TimeSpan.FromMinutes(5);
            await PassAsync();
            Assert.Equal(FirmOrderState.Unknown, (await orders.GetAsync(order.Id))!.State);
            Assert.True(await EntersAsync()); // it holds no session itself
            Hold(1.5m);
            await PassAsync();
            Assert.False(await EntersAsync()); // the break it causes does

            service.AbsentAfter = TimeSpan.Zero;
            await PassAsync();
            Assert.Equal(FirmOrderState.Rejected, (await orders.GetAsync(order.Id))!.State);
            Assert.Contains(await alerts.ListAsync(), a => a.Title == "Order never reached Kraken");
            Assert.Equal(1.5m, Held());
            Assert.Empty(await ledger.ListMaterialBreaksAsync());
            Assert.False(controls.SafeModeActive);
            Assert.True(await EntersAsync());

            Hold(1.2m);
            await PassAsync();
            Assert.Equal(1.2m, Held());
            Assert.True(await EntersAsync());
        }

        /// <summary>One left over from before the last restart is closed by the first pass, so nothing trips.</summary>
        [Fact]
        public async Task AnOldInterruptedOrderWithARefusedReference_TripsNothing()
        {
            At(VenueId.Kraken, TradingEnvironment.Live);
            var order = Order(VenueId.Kraken, TradingEnvironment.Live, "OT0123456789ABCDEF012345");
            await orders.UpsertAsync(order);
            await PassAsync();
            Assert.Equal(FirmOrderState.Rejected, (await orders.GetAsync(order.Id))!.State);
            Assert.False(controls.SafeModeActive);
            Assert.DoesNotContain(await alerts.ListAsync(), a => a.Title == "Unknown live order outcome");
        }

        [Fact]
        public async Task AnUnknownKrakenOrderHoldsSessions_UntilKrakenHasShownThatItNeverGotIt()
        {
            var kraken = At(VenueId.Kraken, TradingEnvironment.Live);
            At(VenueId.IG, TradingEnvironment.Demo);
            var order = Order(VenueId.Kraken, TradingEnvironment.Live);
            await orders.UpsertAsync(order);
            service.AbsentAfter = TimeSpan.FromMinutes(5);
            await orders.UpsertAsync(Order(VenueId.IG, TradingEnvironment.Demo, "OTDEMO", FirmOrderState.Unknown));
            await service.ReconcileOutstandingAsync();
            Assert.False(await EntersAsync());
            // Trouble elsewhere does not lift it.
            controls.EnterSafeMode("Order OTDEMO", "order-service", automatic: true, trigger: EmergencyControls.UnknownOrders, holdsSessions: false);
            Assert.False(await EntersAsync());

            // Too soon after the submission, or not answered: neither proves anything.
            for (int i = 0; i < 4; i++) await PassAsync();
            service.AbsentAfter = TimeSpan.Zero;
            kraken.Snapshot = _ => throw new HttpRequestException("down");
            for (int i = 0; i < 4; i++) await PassAsync();
            Assert.Equal(FirmOrderState.Unknown, (await orders.GetAsync(order.Id))!.State);
            Assert.False(await EntersAsync());

            kraken.Snapshot = _ => null;
            for (int i = 0; i < 2; i++) await service.ReconcileOrderAsync(order, kraken);
            Assert.Equal(FirmOrderState.Unknown, order.State);
            await PassAsync();
            Assert.Equal(FirmOrderState.Rejected, (await orders.GetAsync(order.Id))!.State);
            Assert.Contains(await alerts.ListAsync(), a => a.Title == "Order never reached Kraken");
            await AssertOnlyFirmOrdersAreBlockedAsync(); // the one at the demo is still unknown
        }

        [Fact]
        public async Task APositionBreakAtKrakenHoldsSessions_AndEndsWithTheDifference()
        {
            var kraken = At(VenueId.Kraken, TradingEnvironment.Live);
            await ledger.BookFillAsync(Order(VenueId.Kraken, TradingEnvironment.Live, state: FirmOrderState.Filled), 1m, 100m, 0m);
            await PassAsync();
            Assert.False(await EntersAsync());
            kraken.Holdings = () => new[] { new VenuePositionSnapshot { Venue = VenueId.Kraken, VenueSymbol = "crypto:BTC/USD", Quantity = 1m, Exposure = ExposureKind.Inventory } };
            await PassAsync();
            Assert.False(controls.SafeModeActive);
            Assert.True(await EntersAsync());
        }

        [Fact]
        public async Task AKrakenLookupThatFailed_IsNotAnEmptyAnswer()
        {
            string answer = """{"error":["EGeneral:Temporary lockout"]}""";
            var http = new StubHandler((_, _) => StubHandler.Json(answer));
            var adapter = new KrakenVenueAdapter(new KrakenOrderRouter("k", Convert.ToBase64String(new byte[64]), new KrakenNonceStore(Db), http), null!);
            Task<IReadOnlyList<VenueOrderSnapshot>> Ask(string id) => adapter.QueryOrdersAsync(new[] { id });
            const string reference = "OT0123456789ABCDEF";
            await Assert.ThrowsAsync<InvalidOperationException>(() => Ask(reference));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Ask("OQCLML-BW3P3-BUCMWZ"));
            answer = "{}";
            await Assert.ThrowsAsync<InvalidOperationException>(() => Ask(reference));

            answer = """{"error":[],"result":{"open":{},"closed":{},"count":0}}""";
            http.Calls.Clear();
            Assert.Empty(await Ask(reference));
            Assert.Equal(new[] { "/0/private/OpenOrders", "/0/private/ClosedOrders" }, http.Calls);

            answer = """{"error":[],"result":{"open":{"O1":{"status":"open","vol":"1","vol_exec":"0","cl_ord_id":"6d1b345e-2821-40e2-ad83-4ecb18a06876"}}}}""";
            Assert.Equal("O1", Assert.Single(await Ask("6d1b345e282140e2ad834ecb18a06876")).VenueOrderId);
        }
    }
}
