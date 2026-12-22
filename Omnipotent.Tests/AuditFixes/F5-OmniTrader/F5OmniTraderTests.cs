using System.Net;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.OrderFlow;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Portfolio;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Scripting;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Services.OmniTrader.Strategy;
using Omnipotent.Services.OmniTrader.Strategy.Params;
using Omnipotent.Services.OmniTrader.Venues;
using Omnipotent.Tests.AuditFixes.P004OmniTrader;
using Omnipotent.Tests.AuditFixes.P020OmniTrader;
using Omnipotent.Tests.AuditFixes.R04_FirmCore;
using Trader = Omnipotent.Services.OmniTrader.OmniTrader;

namespace Omnipotent.Tests.AuditFixes.F5_OmniTrader
{
    /// <summary>firm-exposure-limits-count-klives-own-holdings.</summary>
    public class PlatformExposureTests : TempDbTests
    {
        private readonly InstrumentMaster instruments;
        private readonly FirmLedger ledger;
        private readonly RiskLimits limits = new() { MaxGrossExposure = 5_000m, MaxVenueExposure = 4_000m };
        private readonly SessionExposureGuard guard;
        private readonly LiveBook book = new();
        private readonly string btc = Instrument.MakeId(AssetClass.Crypto, "BTC", "USD");

        public PlatformExposureTests()
        {
            instruments = new InstrumentMaster(new InstrumentRepository(Db), new VenueRegistry());
            instruments.LoadAsync().GetAwaiter().GetResult();
            ledger = new FirmLedger(new LedgerRepository(Db), new ReconciliationRepository(Db), instruments);
            guard = new SessionExposureGuard(() => limits, instruments, (_, _) => Task.FromResult(100m), _ => Task.CompletedTask);
        }

        /// <summary>BTC at Kraken, 100 dollars each, as reconciliation adopted it.</summary>
        private bool Read(decimal btcAtKraken, ReconciliationRun? run = null)
        {
            var view = new FirmPortfolioView { ReportingCurrency = "USD", AsOfUtc = DateTime.UtcNow };
            if (btcAtKraken > 0m)
                view.Lines.Add(new PortfolioLine
                {
                    InstrumentId = btc, DisplayName = "BTC", Venue = VenueId.Kraken, Environment = TradingEnvironment.Live, Exposure = ExposureKind.Inventory,
                    Quantity = btcAtKraken, VenueQuantity = btcAtKraken, Notional = btcAtKraken * 100m
                });
            var state = new RiskPortfolioState
            {
                GrossExposure = btcAtKraken * 100m, ExposureByVenue = new() { [VenueId.Kraken] = btcAtKraken * 100m }, RatesToReporting = new() { ["USD"] = 1m }
            };
            return guard.Observe(state, run ?? SessionLimitsTests.KrakenRead(DateTime.UtcNow.AddSeconds(1)), Array.Empty<VenueMarginPosition>(),
                PlatformExposure.From(view, ledger, instruments, new[] { book }));
        }

        private static OrderRequest Buy(decimal quantity) => new()
        {
            IntentId = Guid.NewGuid().ToString("N"), Side = OrderSide.Buy, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = quantity
        };

        private async Task<string?> RefusalAsync(decimal quantity) => (await guard.AdmitAsync(Buy(quantity), 0m)).Refusal;

        private void Holds(decimal quantity) => book.Positions["BTCUSDT"] = new PaperBookPosition { Symbol = "BTCUSDT", Qty = quantity, AveragePrice = 100m };

        [Fact]
        public async Task KlivesOwnCoinsDoNotUseUpTheLimits()
        {
            Assert.True(Read(100m)); // 10,000 of his own
            Assert.Null(await RefusalAsync(0.5m));
            Assert.Contains("firm limit", await RefusalAsync(40m));
        }

        [Fact]
        public async Task WhatSessionsBoughtCounts_AfterReconciliationAdoptedIt()
        {
            Holds(39.9m);
            Read(139.9m);
            Assert.Contains("4040.00", await RefusalAsync(0.5m));
            Assert.Null(await RefusalAsync(0.1m));
        }

        [Fact]
        public async Task AFillNoSessionHasBookedYetCounts()
        {
            Read(100m);
            var (sent, _) = await guard.AdmitAsync(Buy(39.9m), 0m);
            guard.Answered(sent!, new OrderIntent
            {
                Id = "i", IntentId = "i", DeploymentId = "d", Request = Buy(39.9m), Status = OrderStatus.Open, PlacedUtc = DateTime.UtcNow, ExchangeOrderId = "O1"
            });
            book.Desk.Orders.Add(new LiveOrderState { Id = "i", ExchangeOrderId = "O1", Request = Buy(39.9m) });
            Read(139.9m);
            Assert.NotNull(await RefusalAsync(0.5m));

            // Half booked: neither lost nor counted twice.
            Holds(20m);
            book.Desk.Orders[0].BookedQty = 20m;
            Read(139.9m);
            Assert.NotNull(await RefusalAsync(0.5m));
            Assert.Null(await RefusalAsync(0.1m));
        }

        [Fact]
        public async Task ACoinTheValuationDoesNotShow_IsPricedAndCounted()
        {
            Holds(39.9m);
            Read(0m);
            Assert.NotNull(await RefusalAsync(0.5m));
            Assert.Null(await RefusalAsync(0.1m));
        }

        [Fact]
        public async Task APositionTheFirmTradedCounts_OnceWithWhatSessionsHoldOfIt()
        {
            await ledger.BookFillAsync(new FirmOrder
            {
                Id = "o1", ClientReference = "c1", ProposalId = "p1", RiskDecisionId = "d1", InstrumentId = btc, Venue = VenueId.Kraken, Environment = TradingEnvironment.Live,
                AccountId = FirmLedger.AccountFor(VenueId.Kraken, TradingEnvironment.Live), Side = OrderSide.Buy, Type = OrderType.Market, Quantity = 39.9m, VenueSymbol = "XBTUSD"
            }, 39.9m, 100m, 0m);
            Holds(10m);
            Read(39.9m);
            Assert.NotNull(await RefusalAsync(0.5m));
            Assert.Null(await RefusalAsync(0.1m));
        }

        [Fact]
        public async Task AnEntryIsNotCountedAgainstItself_WhenItsAdmissionTakesTheReading()
        {
            var rows = new DeploymentRepository(Db);
            await rows.InsertAsync(new DeploymentRow
            {
                Id = "dep", StrategyClass = "test", Mode = SessionMode.Live, Status = DeploymentStatus.Running,
                Config = new DeploymentConfig { StrategyClass = "test", Symbol = "BTCUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Live },
                CreatedUtc = DateTime.UtcNow, EquityInitial = 10_000m, EquityCurrent = 10_000m
            });
            var venue = new FakeVenue();
            LiveOrderDesk desk = null!;
            int readings = 0;
            SessionExposureGuard NewGuard()
            {
                SessionExposureGuard reader = null!;
                return reader = new(() => limits, instruments, (_, _) => Task.FromResult(100m), _ =>
                {
                    readings++;
                    LiveBook now;
                    lock (desk.BookLock) now = new LiveBook { Desk = desk.Capture() };
                    var view = new FirmPortfolioView { ReportingCurrency = "USD", AsOfUtc = DateTime.UtcNow };
                    reader.Observe(new RiskPortfolioState { RatesToReporting = new() { ["USD"] = 1m } }, SessionLimitsTests.KrakenRead(),
                        Array.Empty<VenueMarginPosition>(), PlatformExposure.From(view, ledger, instruments, new[] { now }));
                    return Task.CompletedTask;
                });
            }
            var current = NewGuard();
            var gate = new FirmGatedOrderRouter(venue, () => new EmergencyControls(), _ => _ => 0m, null, _ => Task.FromResult<SessionExposureGuard?>(current));
            desk = new LiveOrderDesk("dep", gate, new OrderRepository(Db), new FillRepository(Db), _ => { }, (_, _) => { }, venue);

            venue.LoseReply = _ => true;
            await desk.PlaceAsync(Buy(21m), CancellationToken.None); // 2,100 of 4,000
            Assert.Single(venue.Placed);
            Assert.Equal((1, 1), (readings, desk.UnknownCount));
            OrderRequest Another() => new() { IntentId = Guid.NewGuid().ToString("N"), Side = OrderSide.Buy, Type = OrderType.Limit, Symbol = "ETHUSDT", Qty = 21m, LimitPrice = 100m };
            Assert.Contains("4200.00", (await desk.PlaceAsync(Another(), CancellationToken.None)).Error);

            // After a restart nothing is remembered: the order whose answer was lost still counts, the new one once.
            current = NewGuard();
            Assert.Contains("4200.00", (await desk.PlaceAsync(Another(), CancellationToken.None)).Error);
            Assert.Equal((2, 1), (readings, venue.Placed.Count));
        }
    }

    /// <summary>The remaining problems of the package.</summary>
    public class SmallFixTests : TempDbTests
    {
        private async Task<(DeploymentRow Row, DeploymentRepository Rows)> DeploymentAsync()
        {
            var rows = new DeploymentRepository(Db);
            var row = new DeploymentRow
            {
                Id = Guid.NewGuid().ToString("N"), StrategyClass = "test", Mode = SessionMode.Paper, Status = DeploymentStatus.Running,
                Config = new DeploymentConfig { StrategyClass = "test", Symbol = "AAAUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Paper },
                CreatedUtc = DateTime.UtcNow, EquityInitial = 10_000m, EquityCurrent = 10_000m
            };
            await rows.InsertAsync(row);
            return (row, rows);
        }

        // ── firm-start-failure-blocks-live-entries-until-restart ──────────────────

        [Fact]
        public async Task AFailedFirmStartIsTriedAgain_UntilItSucceeds()
        {
            var waits = new List<double>();
            int tries = 0, failed = 0;
            await Trader.RetryAsync(_ => ++tries < 5 ? throw new InvalidOperationException("locked") : Task.CompletedTask, _ => failed++,
                (wait, _) => { waits.Add(wait.TotalSeconds); return Task.CompletedTask; }, CancellationToken.None);
            Assert.Equal((5, 4), (tries, failed));
            Assert.Equal(new[] { 30d, 60, 300, 300, 300 }, waits);
        }

        [Fact]
        public async Task ItIsNotTriedAgain_OnceTheServiceStops()
        {
            using var cts = new CancellationTokenSource();
            int tries = 0;
            await Trader.RetryAsync(_ => { tries++; cts.Cancel(); throw new InvalidOperationException("locked"); }, _ => { },
                (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }, cts.Token);
            Assert.Equal(1, tries);
        }

        // ── router-ambiguous-codes-narrower-than-adapter ──────────────────────────

        [Theory]
        [InlineData("EDatabase:Internal error", 200, true)]
        [InlineData("EService:Timeout", 200, true)]
        [InlineData("EDatabase:Internal error", 200, false)]
        [InlineData("something else", 200, false)]
        [InlineData("", 408, true)]
        [InlineData("", 408, false)]
        public async Task AnAnswerThatProvesNothing_IsLookedUp(string error, int status, bool placed)
        {
            var order = Market(OrderSide.Buy);
            var http = new StubHandler((request, _) => request.RequestUri!.AbsolutePath switch
            {
                "/0/private/AddOrder" => StubHandler.Json($$"""{"error":["{{error}}"]}""", (HttpStatusCode)status),
                "/0/private/OpenOrders" when placed => StubHandler.Json("""{"error":[],"result":{"open":{"O1":{"status":"open","vol_exec":"0","cl_ord_id":"ID"}}}}""".Replace("ID", order.IntentId)),
                _ => StubHandler.Json("""{"error":[],"result":{"open":{},"closed":{}}}""")
            });
            var intent = await PlaceAsync(http, order);
            Assert.Equal(placed ? OrderStatus.Open : OrderStatus.Pending, intent.Status);
            Assert.Equal(placed ? "O1" : null, intent.ExchangeOrderId);
        }

        [Theory]
        [InlineData("EOrder:Insufficient funds", 200)]
        [InlineData("", 403)]
        public async Task ARefusalStaysOne(string error, int status)
        {
            var http = new StubHandler((_, _) => StubHandler.Json($$"""{"error":["{{error}}"]}""", (HttpStatusCode)status));
            Assert.Equal(OrderStatus.Rejected, (await PlaceAsync(http, Market(OrderSide.Buy))).Status);
            Assert.Single(http.Calls);
        }

        private Task<OrderIntent> PlaceAsync(StubHandler http, OrderRequest order)
            => new KrakenOrderRouter("k", Convert.ToBase64String(new byte[64]), new KrakenNonceStore(Db), http) { AmbiguousLookupDelays = new[] { TimeSpan.Zero } }
                .PlaceOrderAsync("dep", order);

        private static OrderRequest Market(OrderSide side) => new()
        {
            IntentId = Guid.NewGuid().ToString("N"), Side = side, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 1m
        };

        // ── gate-holds-absent-close-longer-than-desk ──────────────────────────────

        [Fact]
        public async Task ACloseShownNeverPlaced_CanBeSentAgainAtOnce()
        {
            string id = (await DeploymentAsync()).Row.Id;
            var controls = new EmergencyControls();
            controls.Engage(new KillSwitch { Kind = KillScopeKind.Firm, Scope = "", Reason = "stop", TriggeredBy = "klives" });
            var venue = new FakeVenue { LoseReply = _ => true };
            var gate = new FirmGatedOrderRouter(venue, () => controls, _ => _ => 1m);
            var desk = new LiveOrderDesk(id, gate, new OrderRepository(Db), new FillRepository(Db), _ => { }, (_, _) => { }, venue) { AbsentAfter = TimeSpan.Zero };
            Assert.Equal(OrderStatus.Pending, (await desk.PlaceAsync(Market(OrderSide.Sell), CancellationToken.None)).Status);
            venue.LoseReply = _ => false;
            Assert.Equal(OrderStatus.Rejected, (await gate.PlaceOrderAsync(id, Market(OrderSide.Sell))).Status);
            for (int i = 0; i < 3; i++) await desk.ReconcileAsync(_ => Task.CompletedTask, CancellationToken.None);
            var again = await desk.PlaceAsync(Market(OrderSide.Sell), CancellationToken.None);
            Assert.True(again.Status == OrderStatus.Open, again.Error);
        }

        // ── riskgate-limit-sell-undersized ────────────────────────────────────────

        [Theory]
        [InlineData(OrderSide.Sell, 1, 0, false)]    // sold at about 100, not at 1
        [InlineData(OrderSide.Sell, 200, 0, false)]
        [InlineData(OrderSide.Sell, 1, 20, true)]    // only reduces
        [InlineData(OrderSide.Buy, 1, 0, true)]
        public void ALimitSellIsSizedAtTheMarkOrAbove(OrderSide side, int limit, int position, bool allowed)
        {
            var gate = new RiskGate(new RiskCaps { MaxPositionQuoteUsd = 1_000m });
            var outcome = gate.Check(new OrderRequest { IntentId = "a", Side = side, Type = OrderType.Limit, Symbol = "BTCUSDT", Qty = 20m, LimitPrice = limit }, 100m, position, out _);
            Assert.Equal(allowed, outcome == RiskCheckOutcome.Allow);
        }

        // ── script-bar-clock-still-pinned ─────────────────────────────────────────

        [Fact]
        public async Task AScriptsTimeExitFires_AfterTheHistoryCap()
        {
            var compiled = ScriptCompiler.Compile("""
                public class Timed : ScriptStrategy
                {
                    public override void OnBar()
                    {
                        if (IsFlat) BuyPercent(10);
                        else if (BarsInTrade >= 10) Exit();
                    }
                }
                """, "t_timed_" + Guid.NewGuid().ToString("N"));
            Assert.True(compiled.Success, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
            var strategy = (TradingStrategy)Activator.CreateInstance(compiled.StrategyType!)!;
            StrategyParams.Apply(strategy, new Dictionary<string, object?> { ["TradeSymbol"] = "AAAUSDT" });

            var start = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var candles = Enumerable.Range(0, 5030).Select(n => new OHLCCandle(start.AddHours(n), 100m, 101m, 99m, 100m, 1000)).ToList();
            var orders = new OrderRepository(Db);
            var (row, deployments) = await DeploymentAsync();
            var session = new PaperSession(row.Id, row.Config, strategy, new MarketDataRouter(new CandleCacheRepository(Db)),
                orders, new FillRepository(Db), new EquityRepository(Db), deployments, _ => { }, (_, _) => { });
            session.Seed(candles.Take(5000).ToList());
            foreach (var candle in candles.Skip(5000)) await session.ProcessClosedCandleAsync(candle, CancellationToken.None);

            var placed = await orders.ListByDeploymentAsync(row.Id);
            // Thirty bars: a round trip takes eleven or twelve.
            Assert.Equal(2, placed.Count(o => o.Side == "sell"));
        }
    }
}
