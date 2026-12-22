using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Ops;
using Omnipotent.Services.OmniTrader.OrderFlow;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Services.OmniTrader.Venues;
using Omnipotent.Tests.AuditFixes.P004OmniTrader;
using Omnipotent.Tests.AuditFixes.P010_OmniTrader;

namespace Omnipotent.Tests.AuditFixes.R04_FirmCore
{
    /// <summary>The gate is one per process, and every test that arms a live session asks it.</summary>
    [CollectionDefinition("LiveOrderGate", DisableParallelization = true)]
    public sealed class LiveOrderGateCollection { }

    /// <summary>I0367: what the firm's limits and stops do to the strategy engine's live sessions.</summary>
    [Collection("LiveOrderGate")]
    public sealed class SessionLimitsTests : IDisposable
    {
        private readonly string dbPath = Path.Combine(Path.GetTempPath(), $"ot-r04s-{Guid.NewGuid():N}.db");
        private readonly OmniTraderDb db;
        private readonly InstrumentMaster instruments;
        private readonly FakeVenue venue = new();
        private readonly EmergencyControls controls = new();
        private readonly RiskLimits limits = new() { MaxGrossExposure = 5_000m, MaxVenueExposure = 1_000m };
        private SessionExposureGuard guard;
        private readonly FirmGatedOrderRouter router;
        private decimal held;

        /// <summary>400 of the 1,000 allowed at Kraken; a unit is 100 dollars, 50 in the reporting currency.</summary>
        private static RiskPortfolioState Firm(decimal atKraken = 400m) => new()
        {
            GrossExposure = atKraken, ExposureByVenue = new() { [VenueId.Kraken] = atKraken }, RatesToReporting = new() { ["USD"] = 0.5m }
        };

        public SessionLimitsTests()
        {
            db = new OmniTraderDb(dbPath);
            db.InitialiseAsync().GetAwaiter().GetResult();
            instruments = new InstrumentMaster(new InstrumentRepository(db), new VenueRegistry());
            guard = NewGuard();
            router = new FirmGatedOrderRouter(venue, () => controls, _ => _ => held, null, _ => Task.FromResult<SessionExposureGuard?>(guard));
        }

        public void Dispose()
        {
            LiveOrderGate.Detach();
            db.Dispose();
            try { File.Delete(dbPath); } catch { }
        }

        private SessionExposureGuard NewGuard() => new(() => limits, instruments, (_, _) => Task.FromResult(100m), _ => Task.CompletedTask);

        internal static ReconciliationRun KrakenRead(DateTime? startedUtc = null, params VenueOrderSnapshot[] working)
        {
            var run = new ReconciliationRun
            {
                Id = "r", Venue = VenueId.Kraken, Environment = TradingEnvironment.Live, Trigger = "test", StartedUtc = startedUtc ?? DateTime.UtcNow,
                CheckedKinds = { BreakKind.Order, BreakKind.Position }
            };
            run.Working.AddRange(working);
            return run;
        }

        private static DateTime Later => DateTime.UtcNow.AddSeconds(1);

        private static VenueOrderSnapshot AtKraken(string id, decimal quantity, decimal filled = 0m, OrderSide side = OrderSide.Buy, bool margin = false) => new()
        {
            Venue = VenueId.Kraken, VenueOrderId = id, VenueSymbol = "XBTUSD", Side = side, Quantity = quantity, FilledQuantity = filled,
            Status = OrderStatus.Open, Price = 100m, OnMargin = margin
        };

        private static VenueMarginPosition Margin(decimal quantity)
            => new() { BaseAsset = "BTC", QuoteCurrency = "USD", Quantity = quantity, Notional = Math.Abs(quantity) * 100m };

        private static readonly VenueMarginPosition[] NoMargin = Array.Empty<VenueMarginPosition>();

        private Task<OrderIntent> SendAsync(OrderSide side, decimal quantity, decimal? limit = null, decimal leverage = 1m) => router.PlaceOrderAsync("dep", new OrderRequest
        {
            IntentId = Guid.NewGuid().ToString("N"), Side = side, Type = limit == null ? OrderType.Market : OrderType.Limit,
            Symbol = "BTCUSDT", Qty = quantity, LimitPrice = limit, Leverage = leverage
        });

        [Fact]
        public async Task ALeveragedPositionGoesOnCounting()
        {
            guard.Observe(Firm(), KrakenRead(), NoMargin);
            Assert.Equal(OrderStatus.Open, (await SendAsync(OrderSide.Buy, 6m, leverage: 3m)).Status); // 700
            held = 6m;
            for (int i = 0; i < 2; i++)
            {
                // The valuation never contains it; the margin positions do.
                Assert.True(guard.Observe(Firm(), KrakenRead(Later), new[] { Margin(6m) }));
                Assert.Equal(OrderStatus.Rejected, (await SendAsync(OrderSide.Buy, 7m, leverage: 3m)).Status);
            }

            // Also after a restart, when nothing is remembered.
            guard = NewGuard();
            guard.Observe(Firm(), KrakenRead(), new[] { Margin(6m) });
            Assert.Equal(OrderStatus.Rejected, (await SendAsync(OrderSide.Buy, 7m, leverage: 3m)).Status);

            // Its close makes room once, and once only.
            Assert.Equal(OrderStatus.Open, (await SendAsync(OrderSide.Sell, 6m, leverage: 3m)).Status);
            held = 0m;
            guard.Observe(Firm(), KrakenRead(Later), NoMargin);
            Assert.Equal(OrderStatus.Rejected, (await SendAsync(OrderSide.Buy, 13m)).Status);
            Assert.Equal(OrderStatus.Open, (await SendAsync(OrderSide.Buy, 12m)).Status);
        }

        [Fact]
        public async Task ARestingEntryGoesOnCounting_UntilItFillsOrIsCancelled()
        {
            guard.Observe(Firm(), KrakenRead(), NoMargin);
            var entry = await SendAsync(OrderSide.Buy, 8m, limit: 100m); // 800
            Assert.True(guard.Observe(Firm(), KrakenRead(Later, AtKraken(entry.ExchangeOrderId!, 8m)), NoMargin));
            Assert.Equal(OrderStatus.Rejected, (await SendAsync(OrderSide.Buy, 5m)).Status);

            // Two filled and are in the valuation; six still rest.
            Assert.True(guard.Observe(Firm(500m), KrakenRead(Later, AtKraken(entry.ExchangeOrderId!, 8m, 2m)), NoMargin));
            Assert.Equal(OrderStatus.Rejected, (await SendAsync(OrderSide.Buy, 5m)).Status);

            // Cancelled with nothing filled since: its room is free at once.
            venue.Fill(entry.ExchangeOrderId!, 2m, 100m, closed: false);
            await router.CancelOrderAsync(entry);
            Assert.Equal(OrderStatus.Open, (await SendAsync(OrderSide.Buy, 10m)).Status);
        }

        [Fact]
        public async Task OrdersFromBeforeARestartCount_ExceptThoseThatOnlyClose()
        {
            var run = KrakenRead();
            run.EngineWorking.Add(AtKraken("entry", 8m)); // 400
            run.EngineWorking.Add(AtKraken("exit", 9m, side: OrderSide.Sell));
            run.EngineWorking.Add(AtKraken("margin-stop", 1m, side: OrderSide.Sell, margin: true));
            guard.Observe(Firm(), run, new[] { Margin(1m) }); // 50
            Assert.Equal(OrderStatus.Rejected, (await SendAsync(OrderSide.Buy, 4m)).Status);
            Assert.Equal(OrderStatus.Open, (await SendAsync(OrderSide.Buy, 3m)).Status);
        }

        [Fact]
        public async Task AFlipIsChargedForItsNetIncrease()
        {
            guard.Observe(Firm(), KrakenRead(), NoMargin);
            Assert.Equal(OrderStatus.Open, (await SendAsync(OrderSide.Buy, 11m, leverage: 3m)).Status); // 950
            held = 11m;

            // Eleven long to eleven short: as much is held after it as before.
            var flip = await SendAsync(OrderSide.Sell, 22m, leverage: 3m);
            Assert.Equal((OrderStatus.Open, 22m), (flip.Status, flip.Request.Qty));
            held = -11m;
            Assert.Equal(OrderStatus.Rejected, (await SendAsync(OrderSide.Sell, 2m, leverage: 3m)).Status);

            // One to thirteen long adds two, which is over: only the close goes, without its stop.
            var cut = await router.PlaceOrderAsync("dep", new OrderRequest
            {
                IntentId = "flip", Side = OrderSide.Buy, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 24m, Leverage = 3m, StopLossPrice = 90m
            });
            Assert.Equal(OrderStatus.Open, cut.Status);
            Assert.Equal((11m, (decimal?)null, "flip"), (cut.Request.Qty, cut.Request.StopLossPrice, cut.Request.IntentId));
            Assert.Contains("firm limit", cut.Error);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ACloseOnItsWayIsNotClosedTwice(bool safeMode)
        {
            limits.MaxVenueExposure = 430m; // 30 of room, 0.6 of a unit
            guard.Observe(Firm(), KrakenRead(), NoMargin);
            held = -1m;
            if (safeMode) controls.EnterSafeMode("breach", "risk-engine", automatic: true);

            venue.FillMarketsAt = null;
            var close = await SendAsync(OrderSide.Buy, 1m);
            Assert.Equal(OrderStatus.Open, close.Status);
            var second = await SendAsync(OrderSide.Buy, 0.9m);
            if (safeMode)
            {
                Assert.Equal(OrderStatus.Rejected, second.Status);
                Assert.Contains("breach", second.Error);
            }
            else
            {
                // It opens 45, and the close made room for 50 more: it is counted, so a third has 25 left.
                Assert.Equal(OrderStatus.Open, second.Status);
                Assert.Equal(OrderStatus.Rejected, (await SendAsync(OrderSide.Buy, 0.9m)).Status);
            }

            // Booked: the next short can be closed again.
            controls.ExitSafeMode("klives");
            held = 0m;
            await SendAsync(OrderSide.Buy, 0.01m);
            held = -1m;
            controls.EnterSafeMode("breach", "risk-engine", automatic: true);
            Assert.Equal(OrderStatus.Open, (await SendAsync(OrderSide.Buy, 1m)).Status);
        }

        [Fact]
        public async Task ACloseThatIsRefused_CanBeSentAgain()
        {
            guard.Observe(Firm(), KrakenRead(), NoMargin);
            held = 1m;
            controls.EnterSafeMode("breach", "risk-engine", automatic: true);
            var refusing = new RefusingRouter();
            var gate = new FirmGatedOrderRouter(refusing, () => controls, _ => _ => held);
            for (int i = 0; i < 2; i++)
                await gate.PlaceOrderAsync("dep", Order(OrderSide.Sell));
            Assert.Equal(2, refusing.Asked);
        }

        private sealed class RefusingRouter : IOrderRouter
        {
            public int Asked;
            public Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default)
            {
                Asked++;
                return Task.FromResult(new OrderIntent
                {
                    Id = request.IntentId, IntentId = request.IntentId, DeploymentId = deploymentId, Request = request,
                    Status = OrderStatus.Rejected, PlacedUtc = DateTime.UtcNow
                });
            }
            public Task CancelOrderAsync(OrderIntent intent, CancellationToken ct = default) => Task.CompletedTask;
        }

        [Fact]
        public async Task AFailedKrakenReadDropsNothing()
        {
            var kraken = new ScriptedVenue { Venue = VenueId.Kraken, Holdings = () => throw new HttpRequestException("down") };
            var venues = new VenueRegistry();
            venues.Register(kraken);
            var repo = new ReconciliationRepository(db);
            var orders = new FirmOrderRepository(db);
            var ledger = new FirmLedger(new LedgerRepository(db), repo, instruments);
            var alerts = new AlertService(new AlertRepository(db));
            var service = new OrderService(venues, instruments, new RiskEngine(() => limits), controls, orders, new RiskDecisionRepository(db),
                ledger, alerts, new AuditRepository(db), () => Task.FromResult(new RiskPortfolioState()));
            var reconciliation = new ReconciliationService(venues, instruments, ledger, orders, repo, new AccountRepository(db), service, alerts, controls);

            guard.Observe(Firm(), KrakenRead(), NoMargin);
            Assert.Equal(OrderStatus.Open, (await SendAsync(OrderSide.Buy, 12m)).Status); // 1,000
            var failed = await reconciliation.ReconcileVenueAsync(kraken, "test");
            Assert.False(guard.Observe(Firm(), failed, NoMargin));
            Assert.False(guard.Observe(Firm(), null, NoMargin));
            Assert.False(guard.Observe(Firm(), KrakenRead(Later), null));
            Assert.Equal(OrderStatus.Rejected, (await SendAsync(OrderSide.Buy, 1m)).Status);

            kraken.Holdings = () => Array.Empty<VenuePositionSnapshot>();
            Assert.True(guard.Observe(Firm(), await reconciliation.ReconcileVenueAsync(kraken, "test"), NoMargin));
            Assert.Equal(OrderStatus.Open, (await SendAsync(OrderSide.Buy, 1m)).Status);
        }

        [Fact]
        public async Task AnOrderWhoseAnswerWasLostCounts_UntilItIsShownGone()
        {
            guard.Observe(Firm(), KrakenRead(), NoMargin);
            venue.LoseReply = _ => true;
            await SendAsync(OrderSide.Buy, 12m); // 1,000
            venue.LoseReply = _ => false;
            guard.Observe(Firm(), KrakenRead(Later), NoMargin);
            Assert.Equal(OrderStatus.Rejected, (await SendAsync(OrderSide.Buy, 1m)).Status);
            guard.Observe(Firm(), KrakenRead(DateTime.UtcNow.AddMinutes(3)), NoMargin);
            Assert.Equal(OrderStatus.Open, (await SendAsync(OrderSide.Buy, 1m)).Status);
        }

        private sealed class Answers(Func<string, string> body) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
                => Task.FromResult(new HttpResponseMessage { Content = new StringContent(body(request.RequestUri!.AbsolutePath)) });
        }

        [Fact]
        public async Task KrakenMarginPositionsAreRead_AndAnErrorIsNotAnEmptyAnswer()
        {
            string answer = """{"error":["EGeneral:Temporary lockout"]}""";
            var adapter = new KrakenVenueAdapter(new KrakenOrderRouter("k", Convert.ToBase64String(new byte[64]), new KrakenNonceStore(db), new Answers(_ => answer)), null!);
            await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.GetMarginPositionsAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.GetWorkingOrdersAsync());

            answer = """
                {"error":[],"result":{
                  "A":{"pair":"XXBTZUSD","type":"buy","vol":"2","vol_closed":"0.5","cost":"200","value":"180"},
                  "B":{"pair":"XETHZEUR","type":"sell","vol":"4","vol_closed":"1","cost":"400"},
                  "C":{"pair":"XXBTZUSD","type":"buy","vol":"1","vol_closed":"1","cost":"100"}}}
                """;
            var open = await adapter.GetMarginPositionsAsync();
            Assert.Equal(new[] { ("BTC", "USD", 1.5m, 180m), ("ETH", "EUR", -3m, 300m) },
                open.Select(p => (p.BaseAsset, p.QuoteCurrency, p.Quantity, p.Notional)));

            answer = """{"error":[],"result":{"open":{"O1":{"status":"open","vol":"2","vol_exec":"0.5","cost":"50","descr":{"pair":"XBTUSD","type":"buy","price":"100","leverage":"3:1"}}}}}""";
            var order = Assert.Single(await adapter.GetWorkingOrdersAsync());
            Assert.True(order.OnMargin);
            Assert.Equal(100m, order.Price);
        }

        // ── what the firm asks Kraken ──────────────────────────────────────────────

        private (KrakenVenueAdapter Adapter, List<string> Asked, List<TimeSpan> Waits) Paced(Func<string, string> answer)
        {
            var now = DateTime.UtcNow;
            var asked = new List<string>();
            var waits = new List<TimeSpan>();
            var pacer = new KrakenCallPacer(() => now, (wait, _) => { waits.Add(wait); now += wait; return Task.CompletedTask; });
            var http = new Answers(path => { asked.Add(path["/0/private/".Length..]); return answer(path); });
            return (new KrakenVenueAdapter(new KrakenOrderRouter("k", Convert.ToBase64String(new byte[64]), new KrakenNonceStore(db), http), null!, pacer), asked, waits);
        }

        private const string TooMany = """{"error":["EAPI:Rate limit exceeded"]}""";

        [Fact]
        public async Task ABurstOfKrakenReadsIsSpacedOut_AndACancelDoesNotWait()
        {
            var (adapter, asked, waits) = Paced(_ => """{"error":[],"result":{}}""");
            for (int i = 0; i < 10; i++) await adapter.GetWorkingOrdersAsync();
            Assert.Empty(waits);
            await adapter.GetPositionsAsync();
            Assert.Equal(1, Assert.Single(waits).TotalSeconds, 3);
            Assert.Equal("Balance", asked[^1]);
            Assert.True(await adapter.CancelOrderAsync("O1"));
            Assert.Single(waits);
        }

        [Fact]
        public async Task ARateLimitRefusalIsWaitedOut()
        {
            int refusals = 2;
            var (adapter, asked, waits) = Paced(path => refusals-- > 0 ? TooMany
                : path.EndsWith("AddOrder") ? """{"error":[],"result":{"txid":["O1"]}}""" : """{"error":[],"result":{"open":{}}}""");
            Assert.Empty(await adapter.GetWorkingOrdersAsync());
            Assert.Equal(3, asked.Count);
            Assert.All(waits, w => Assert.Equal(3, w.TotalSeconds, 3));

            // Refused for the rate, an order was not placed, so the same one goes again.
            refusals = 1;
            var order = new OrderRequest { IntentId = "OT1", Side = OrderSide.Sell, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 1m };
            Assert.Equal(SubmissionOutcome.Accepted, (await adapter.SubmitOrderAsync(order, "OT1")).Outcome);

            // One that does not end is still an error, never an empty book or a placed order.
            refusals = int.MaxValue;
            await Assert.ThrowsAsync<InvalidOperationException>(() => adapter.GetWorkingOrdersAsync());
            Assert.Equal(SubmissionOutcome.Rejected, (await adapter.SubmitOrderAsync(order, "OT1")).Outcome);
        }

        // ── safe mode and kill switches ───────────────────────────────────────────

        private async Task<(LiveSession Session, HostProbe Strategy)> SessionAsync()
        {
            var config = new DeploymentConfig
            {
                StrategyClass = "HostProbe", Symbol = "BTCUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Live,
                InitialQuoteBalance = 10_000m, Caps = new RiskCaps { MaxPositionQuoteUsd = 1_000_000m, MaxDailyLossUsd = 1_000m }
            };
            var deployments = new DeploymentRepository(db);
            await deployments.InsertAsync(new DeploymentRow
            {
                Id = "dep-live", StrategyClass = "HostProbe", Config = config, Mode = SessionMode.Live, Status = DeploymentStatus.Paused,
                CreatedUtc = DateTime.UtcNow, EquityInitial = 10_000m, EquityCurrent = 10_000m
            });
            var strategy = new HostProbe();
            LiveSession session = null!;
            var gated = new FirmGatedOrderRouter(venue, () => controls, _ => _ => session.GetPosition()?.Qty ?? 0m);
            session = new LiveSession("dep-live", config, strategy, new MarketDataRouter(new CandleCacheRepository(db)), gated,
                new OrderRepository(db), new FillRepository(db), new EquityRepository(db), deployments, _ => { }, (_, _) => { });
            LiveOrderGate.Attach(controls, new AlertService(new AlertRepository(db)));
            // The risk gate sizes an order at the last bar's close.
            await session.OnBarAsync(new OHLCCandle(DateTime.UtcNow.AddHours(-1), 100m, 100m, 100m, 100m, 1m), CancellationToken.None);
            session.Arm();
            return (session, strategy);
        }

        private static OrderRequest Order(OrderSide side) => new()
        {
            IntentId = Guid.NewGuid().ToString("N"), Side = side, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 1m
        };

        private async Task BuyAsync(LiveSession session, HostProbe strategy)
        {
            venue.FillMarketsAt = 100m;
            Assert.NotEqual(OrderStatus.Rejected, (await strategy.Host.SubmitOrderAsync(Order(OrderSide.Buy))).Status);
            await session.ReconcileFillsAsync(CancellationToken.None);
            Assert.Equal(1m, session.GetPosition()!.Qty);
        }

        [Fact]
        public async Task AutomaticSafeModeHoldsBackEntries_AndLeavesTheSessionArmed()
        {
            var (session, strategy) = await SessionAsync();
            await BuyAsync(session, strategy);

            controls.EnterSafeMode("firm drawdown", "risk-engine", automatic: true);
            var entry = await strategy.Host.SubmitOrderAsync(Order(OrderSide.Buy));
            Assert.Equal(OrderStatus.Rejected, entry.Status);
            Assert.Contains("firm drawdown", entry.Error);
            Assert.True(session.IsArmed);

            var exit = await strategy.Host.SubmitOrderAsync(Order(OrderSide.Sell));
            Assert.NotEqual(OrderStatus.Rejected, exit.Status);
            await session.ReconcileFillsAsync(CancellationToken.None);
            Assert.Null(session.GetPosition());

            controls.ExitSafeMode("risk-engine");
            Assert.NotEqual(OrderStatus.Rejected, (await strategy.Host.SubmitOrderAsync(Order(OrderSide.Buy))).Status);
            Assert.True(session.IsArmed);
        }

        [Fact]
        public async Task AFlipDuringAutomaticSafeMode_ClosesAndOpensNothing()
        {
            var (session, strategy) = await SessionAsync();
            await BuyAsync(session, strategy);
            controls.EnterSafeMode("firm drawdown", "risk-engine", automatic: true);

            var flip = await strategy.Host.SubmitOrderAsync(new OrderRequest
            {
                IntentId = Guid.NewGuid().ToString("N"), Side = OrderSide.Sell, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 2m, StopLossPrice = 120m
            });
            Assert.NotEqual(OrderStatus.Rejected, flip.Status);
            Assert.Contains("firm drawdown", flip.Error);
            Assert.Equal((1m, (decimal?)null), (flip.Request.Qty, flip.Request.StopLossPrice));
            await session.ReconcileFillsAsync(CancellationToken.None);
            Assert.Null(session.GetPosition());
            Assert.True(session.IsArmed);

            // Flat now, so the same order opens only.
            Assert.Equal(OrderStatus.Rejected, (await strategy.Host.SubmitOrderAsync(Order(OrderSide.Sell))).Status);

            // The stop was never sent, so nothing is looked for at the venue and there is nothing to report.
            int sent = venue.Placed.Count;
            await session.FlattenAsync();
            Assert.Equal(sent, venue.Placed.Count);
            Assert.Empty(await new AlertRepository(db).ListAsync(openOnly: true, limit: 10));
            var row = Assert.Single(await new OrderRepository(db).ListByDeploymentAsync("dep-live"), o => o.IntentId == flip.IntentId);
            Assert.Equal((1m, nameof(OrderStatus.Filled)), (row.Qty, row.Status));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TheDeskFollowsTheOrderThatWasSent_NotTheOneItAskedFor(bool replyLost)
        {
            await SessionAsync(); // its deployment row
            controls.EnterSafeMode("firm drawdown", "risk-engine", automatic: true);
            held = 1m;
            var gated = new FirmGatedOrderRouter(venue, () => controls, _ => _ => held);
            var errors = new List<string>();
            var desk = new LiveOrderDesk("dep-live", gated, new OrderRepository(db), new FillRepository(db), _ => { }, (m, _) => errors.Add(m), venue);
            Task BookAsync(LiveFill f) { held += f.Side == OrderSide.Buy ? f.Fill.Qty : -f.Fill.Qty; return Task.CompletedTask; }

            venue.FillMarketsAt = 100m;
            venue.LoseReply = _ => replyLost;
            var flip = await desk.PlaceAsync(new OrderRequest
            {
                IntentId = Guid.NewGuid().ToString("N"), Side = OrderSide.Sell, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 2m, StopLossPrice = 120m
            }, CancellationToken.None);
            if (replyLost)
            {
                Assert.Null(flip.ExchangeOrderId);
                venue.ByClientId[flip.IntentId] = "O-LOST";
                venue.Orders["O-LOST"] = new ExchangeFill
                {
                    ExchangeOrderId = "O-LOST", Side = OrderSide.Sell, Symbol = "BTCUSDT", CumulativeQty = 1m, AvgPrice = 100m, CumulativeFee = 0m, Closed = true
                };
            }
            errors.Clear();
            await desk.ReconcileAsync(BookAsync, CancellationToken.None);
            Assert.Equal(0m, held);
            Assert.False(desk.HasWork);
            await desk.FlattenAsync(() => new Dictionary<string, decimal> { ["BTCUSDT"] = held }, r => r, BookAsync, CancellationToken.None);
            Assert.DoesNotContain(errors, e => e.Contains("close order"));
            Assert.Equal(1m, Assert.Single(await new OrderRepository(db).ListByDeploymentAsync("dep-live")).Qty);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AStopSetByHandDisarms_AndSaysWhatIsStillHeld(bool killSwitch)
        {
            var (session, strategy) = await SessionAsync();
            await BuyAsync(session, strategy);

            if (killSwitch)
            {
                // Also while an automatic safe mode is on.
                controls.EnterSafeMode("firm drawdown", "risk-engine", automatic: true);
                controls.Engage(new KillSwitch { Kind = KillScopeKind.Strategy, Scope = "dep-live", Reason = "stop it", TriggeredBy = "klives" });
            }
            else controls.EnterSafeMode("stop it", "klives");
            Assert.Equal(OrderStatus.Rejected, (await strategy.Host.SubmitOrderAsync(Order(OrderSide.Buy))).Status);
            Assert.False(session.IsArmed);

            var alert = Assert.Single(await new AlertRepository(db).ListAsync(openOnly: true, limit: 10));
            Assert.Contains("dep-live", alert.Message);
            Assert.Contains("1 BTCUSDT", alert.Message);
            Assert.Contains("stop it", alert.Message);
        }
    }
}
