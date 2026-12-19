using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Services.OmniTrader.Strategy;

namespace Omnipotent.Tests.AuditFixes.P004OmniTrader
{
    /// <summary>A venue that records what it is asked and reports what the test says.</summary>
    internal sealed class FakeVenue : IOrderRouter, ICloseLegLookup
    {
        public readonly List<OrderRequest> Placed = new();
        public readonly List<string> Cancelled = new();
        public readonly Dictionary<string, ExchangeFill> Orders = new();
        public readonly Dictionary<string, List<string>> Legs = new();
        public Func<OrderRequest, Task>? BeforePlace;
        public Func<OrderRequest, bool> Refuse = _ => false;
        public bool RefuseCancel;
        private int next;

        public async Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default)
        {
            if (BeforePlace != null) await BeforePlace(request);
            Placed.Add(request);
            bool refused = Refuse(request);
            string id = "O" + (++next);
            if (!refused) Orders[id] = Report(id, request.Side, 0m, 0m, closed: false, request.Symbol);
            return new OrderIntent
            {
                Id = Guid.NewGuid().ToString("N"), IntentId = request.IntentId, DeploymentId = deploymentId, Request = request,
                Status = refused ? OrderStatus.Rejected : OrderStatus.Open, PlacedUtc = DateTime.UtcNow,
                ExchangeOrderId = refused ? null : id, Error = refused ? "EOrder:Insufficient funds" : null,
            };
        }

        public Task CancelOrderAsync(OrderIntent intent, CancellationToken ct = default)
        {
            if (RefuseCancel) { intent.Error = "EService:Unavailable"; return Task.CompletedTask; }
            intent.Status = OrderStatus.Cancelled;
            Cancelled.Add(intent.ExchangeOrderId!);
            if (Orders.TryGetValue(intent.ExchangeOrderId!, out var o))
                Orders[intent.ExchangeOrderId!] = Report(o.ExchangeOrderId, o.Side, o.CumulativeQty, o.AvgPrice, closed: true, o.Symbol);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ExchangeFill>> QueryFillsAsync(IEnumerable<string> exchangeOrderIds, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<ExchangeFill>>(exchangeOrderIds.Where(Orders.ContainsKey).Select(id => Orders[id]).ToList());

        public Task<IReadOnlyList<string>> FindCloseLegsAsync(string parentExchangeOrderId, DateTime placedUtc, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<string>>(Legs.TryGetValue(parentExchangeOrderId, out var l) ? l : new List<string>());

        public void Fill(string id, decimal qty, decimal price, bool closed = true)
        {
            var o = Orders[id];
            Orders[id] = Report(id, o.Side, qty, price, closed, o.Symbol);
        }

        public void OpenLeg(string parent, string leg, OrderSide side, string symbol)
        {
            Legs[parent] = new List<string> { leg };
            Orders[leg] = Report(leg, side, 0m, 0m, closed: false, symbol);
        }

        private static ExchangeFill Report(string id, OrderSide side, decimal qty, decimal price, bool closed, string symbol) => new()
        {
            ExchangeOrderId = id, Side = side, CumulativeQty = qty, AvgPrice = price, CumulativeFee = 0m, Closed = closed, Symbol = symbol,
        };
    }

    /// <summary>Hands the test the strategy host the session built.</summary>
    internal sealed class HostProbe : TradingStrategy
    {
        public IStrategyHost Host => Ctx.Host;
        public readonly List<FillEvent> Fills = new();
        public override StrategySymbols DeclareSymbols() => StrategySymbols.Of("BTCUSDT");
        public override Task OnOrderFilled(FillEvent fill, CancellationToken ct) { Fills.Add(fill); return Task.CompletedTask; }
    }

    /// <summary>I0370, I0371, I0369, I0367, I0373, I0401, I0414, I0415: live order handling.</summary>
    public class LiveSessionTests : IDisposable
    {
        private readonly string dbPath;
        private readonly OmniTraderDb db;
        private readonly MarketDataRouter router;
        private readonly DeploymentRepository deployments;
        private readonly OrderRepository orders;
        private readonly FillRepository fills;
        private readonly EquityRepository equity;
        private readonly List<string> errors = new();

        public LiveSessionTests()
        {
            dbPath = Path.Combine(Path.GetTempPath(), $"ot-live-{Guid.NewGuid():N}.db");
            db = new OmniTraderDb(dbPath);
            db.InitialiseAsync().GetAwaiter().GetResult();
            router = new MarketDataRouter(new CandleCacheRepository(db));
            deployments = new DeploymentRepository(db);
            orders = new OrderRepository(db);
            fills = new FillRepository(db);
            equity = new EquityRepository(db);
        }

        public void Dispose()
        {
            db.Dispose();
            SqliteConnection.ClearAllPools();
            try { File.Delete(dbPath); } catch { }
        }

        private void Log(string _) { }
        private void Err(string m, Exception? e) { lock (errors) errors.Add(e == null ? m : $"{m}: {e.Message}"); }

        private async Task<(LiveSession Session, HostProbe Strategy, FakeVenue Venue, string Id)> LiveAsync(decimal leverage = 1m, RiskCaps? caps = null)
        {
            var config = new DeploymentConfig
            {
                StrategyClass = "HostProbe", Symbol = "BTCUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Live,
                InitialQuoteBalance = 10_000m, Margin = new MarginSettings { Leverage = leverage },
                Caps = caps ?? new RiskCaps { MaxPositionQuoteUsd = 1_000_000m, MaxDailyLossUsd = 1_000m },
            };
            string id = await InsertRowAsync(config);
            var venue = new FakeVenue();
            var strategy = new HostProbe();
            var session = new LiveSession(id, config, strategy, router, venue, orders, fills, equity, deployments, Log, Err);
            return (session, strategy, venue, id);
        }

        private async Task<string> InsertRowAsync(DeploymentConfig config)
        {
            var row = new DeploymentRow
            {
                Id = Guid.NewGuid().ToString("N"), StrategyClass = config.StrategyClass, Config = config, Mode = config.Mode,
                Status = DeploymentStatus.Paused, CreatedUtc = DateTime.UtcNow, EquityInitial = config.InitialQuoteBalance, EquityCurrent = config.InitialQuoteBalance,
            };
            await deployments.InsertAsync(row);
            return row.Id;
        }

        private static OrderRequest Entry(decimal? sl = 90m, decimal? tp = 120m) => new()
        {
            IntentId = "e-" + Guid.NewGuid().ToString("N"), Side = OrderSide.Buy, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 1m,
            StopLossPrice = sl, TakeProfitPrice = tp,
        };

        private static Task Reconcile(LiveSession s) => s.ReconcileFillsAsync(CancellationToken.None);

        [Fact]
        public async Task A_leveraged_entry_keeps_its_stop_and_target()
        {
            var (session, strategy, venue, _) = await LiveAsync(leverage: 3m);
            session.Arm();
            await strategy.Host.SubmitOrderAsync(Entry());
            var sent = Assert.Single(venue.Placed);
            Assert.Equal(3m, sent.Leverage);
            Assert.Equal(90m, sent.StopLossPrice);
            Assert.Equal(120m, sent.TakeProfitPrice);
        }

        [Fact]
        public async Task The_order_row_exists_before_the_order_is_sent()
        {
            var (session, strategy, venue, id) = await LiveAsync();
            session.Arm();
            bool rowFirst = false;
            venue.BeforePlace = async r => rowFirst = await orders.ExistsByIntentAsync(id, r.IntentId);
            var req = Entry(null, null);
            var placed = await strategy.Host.SubmitOrderAsync(req);
            Assert.True(rowFirst);
            Assert.Equal(OrderStatus.Open, placed.Status);
            var row = Assert.Single(await orders.ListByDeploymentAsync(id));
            Assert.Equal("O1", row.ExchangeOrderId);
            Assert.Equal(placed.Id, row.Id);

            var again = await strategy.Host.SubmitOrderAsync(req);
            Assert.Equal(OrderStatus.Rejected, again.Status);
            Assert.Single(venue.Placed);
        }

        [Fact]
        public async Task An_order_that_cannot_be_recorded_is_not_sent()
        {
            var venue = new FakeVenue();
            // No deployment row: the orders table's foreign key refuses the insert.
            var desk = new LiveOrderDesk("no-such-deployment", venue, orders, fills, Log, Err);
            var placed = await desk.PlaceAsync(Entry(null, null), CancellationToken.None);
            Assert.Equal(OrderStatus.Rejected, placed.Status);
            Assert.Empty(venue.Placed);
        }

        [Fact]
        public async Task A_stop_out_at_the_venue_reaches_the_ledger()
        {
            var (session, strategy, venue, id) = await LiveAsync();
            session.Arm();
            await strategy.Host.SubmitOrderAsync(Entry());
            venue.Fill("O1", 1m, 100m);
            venue.OpenLeg("O1", "C1", OrderSide.Sell, "BTCUSDT");
            await Reconcile(session);
            Assert.Equal(1m, session.GetPosition()!.Qty);

            venue.Fill("C1", 1m, 90m);
            await Reconcile(session);
            Assert.Null(session.GetPosition());
            Assert.Equal(9_990m, session.GetQuoteBalance());
            Assert.Equal(2, strategy.Fills.Count);
            var rows = await orders.ListByDeploymentAsync(id);
            Assert.Contains(rows, r => r.ExchangeOrderId == "C1" && r.Status == "Filled");
        }

        [Fact]
        public async Task Touching_the_target_cancels_the_stop_before_closing()
        {
            var venue = new FakeVenue();
            string id = await InsertRowAsync(new DeploymentConfig { StrategyClass = "x", Symbol = "BTCUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Live });
            var desk = new LiveOrderDesk(id, venue, orders, fills, Log, Err);
            decimal position = 0m;
            Task Book(LiveFill f) { position += f.Side == OrderSide.Buy ? f.Fill.Qty : -f.Fill.Qty; return Task.CompletedTask; }

            await desk.PlaceAsync(Entry(sl: 90m, tp: 120m), CancellationToken.None);
            venue.Fill("O1", 1m, 100m);
            venue.OpenLeg("O1", "C1", OrderSide.Sell, "BTCUSDT");
            await desk.ReconcileAsync(Book, CancellationToken.None);
            Assert.Equal(1m, position);

            var quiet = new OHLCCandle(DateTime.UtcNow, 100, 110, 95, 105, 1);
            await desk.ManageBracketsAsync(_ => quiet, _ => position, r => r, Book, CancellationToken.None);
            Assert.Empty(venue.Cancelled);

            var touched = new OHLCCandle(DateTime.UtcNow, 105, 121, 104, 118, 1);
            await desk.ManageBracketsAsync(_ => touched, _ => position, r => r, Book, CancellationToken.None);
            Assert.Equal(new[] { "C1" }, venue.Cancelled);
            var exit = venue.Placed[^1];
            Assert.Equal(OrderSide.Sell, exit.Side);
            Assert.Equal(OrderType.Market, exit.Type);
            Assert.Equal(1m, exit.Qty);
        }

        [Fact]
        public async Task A_stop_that_will_not_cancel_blocks_the_target_exit()
        {
            var venue = new FakeVenue();
            string id = await InsertRowAsync(new DeploymentConfig { StrategyClass = "x", Symbol = "BTCUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Live });
            var desk = new LiveOrderDesk(id, venue, orders, fills, Log, Err);
            decimal position = 0m;
            Task Book(LiveFill f) { position += f.Side == OrderSide.Buy ? f.Fill.Qty : -f.Fill.Qty; return Task.CompletedTask; }
            await desk.PlaceAsync(Entry(sl: 90m, tp: 120m), CancellationToken.None);
            venue.Fill("O1", 1m, 100m);
            venue.OpenLeg("O1", "C1", OrderSide.Sell, "BTCUSDT");
            await desk.ReconcileAsync(Book, CancellationToken.None);

            venue.RefuseCancel = true;
            var touched = new OHLCCandle(DateTime.UtcNow, 105, 121, 104, 118, 1);
            await desk.ManageBracketsAsync(_ => touched, _ => position, r => r, Book, CancellationToken.None);
            Assert.Single(venue.Placed);   // only the entry: no second sell while the stop may still execute
        }

        [Fact]
        public async Task A_flatten_cancels_the_resting_stop_and_closes()
        {
            var (session, strategy, venue, _) = await LiveAsync();
            session.Arm();
            await strategy.Host.SubmitOrderAsync(Entry());
            venue.Fill("O1", 1m, 100m);
            venue.OpenLeg("O1", "C1", OrderSide.Sell, "BTCUSDT");

            session.Disarm();
            await session.FlattenAsync();
            Assert.Contains("C1", venue.Cancelled);
            var close = venue.Placed[^1];
            Assert.Equal(OrderSide.Sell, close.Side);
            Assert.Equal(1m, close.Qty);
            Assert.Null(session.FlattenFailure);
        }

        [Fact]
        public async Task A_refused_flatten_throws_and_is_reported()
        {
            var (session, strategy, venue, _) = await LiveAsync();
            session.Arm();
            await strategy.Host.SubmitOrderAsync(Entry(null, null));
            venue.Fill("O1", 1m, 100m);
            venue.Refuse = r => r.IntentId.StartsWith("flatten-");

            session.Disarm();
            await Assert.ThrowsAsync<LiveFlattenException>(() => session.FlattenAsync());
            Assert.NotNull(session.FlattenFailure);
            Assert.Contains(errors, e => e.Contains("flatten failed"));
        }

        [Fact]
        public async Task A_firm_kill_switch_stops_an_armed_deployment()
        {
            var (session, strategy, venue, _) = await LiveAsync();
            session.Arm();
            var controls = new EmergencyControls();
            controls.Engage(new KillSwitch { Kind = KillScopeKind.Venue, Scope = "Kraken", Reason = "stop everything", TriggeredBy = "test" });
            LiveOrderGate.Attach(controls);
            try
            {
                var placed = await strategy.Host.SubmitOrderAsync(Entry(null, null));
                Assert.Equal(OrderStatus.Rejected, placed.Status);
                Assert.Contains("stop everything", placed.Error);
                Assert.Empty(venue.Placed);
                Assert.False(session.IsArmed);
            }
            finally { LiveOrderGate.Detach(); }
        }

        [Fact]
        public async Task A_live_basket_books_only_fills_and_trips_on_its_daily_loss()
        {
            var config = new DeploymentConfig
            {
                StrategyClass = "HostProbe", Symbol = "BTCUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Live,
                InitialQuoteBalance = 10_000m, Caps = new RiskCaps { MaxPositionQuoteUsd = 1_000_000m, MaxDailyLossUsd = 5m },
            };
            string id = await InsertRowAsync(config);
            var venue = new FakeVenue();
            var strategy = new HostProbe();
            var session = new MultiAssetSession(id, config, strategy, SessionMode.Live, router, new BinanceUniverseProvider(), venue,
                orders, fills, equity, deployments, Log, Err, basket: new[] { "BTCUSDT", "ETHUSDT" });
            session.Arm();

            await strategy.Host.SubmitOrderAsync(new OrderRequest { IntentId = "b1", Side = OrderSide.Buy, Type = OrderType.Limit, Symbol = "ETHUSDT", Qty = 1m, LimitPrice = 100m });
            Assert.Empty(session.PortfolioPositions());          // an accepted limit is not a position
            Assert.Equal(10_000m, strategy.Host.QuoteBalance);

            venue.Fill("O1", 1m, 100m);
            await session.TendLiveAsync(CancellationToken.None);
            Assert.Equal(1m, session.PortfolioPositions()["ETHUSDT"]);
            Assert.Equal(9_900m, strategy.Host.QuoteBalance);

            await strategy.Host.SubmitOrderAsync(new OrderRequest { IntentId = "s1", Side = OrderSide.Sell, Type = OrderType.Market, Symbol = "ETHUSDT", Qty = 1m });
            venue.Fill("O2", 1m, 90m);
            await session.TendLiveAsync(CancellationToken.None);
            Assert.Empty(session.PortfolioPositions());
            Assert.False(session.IsArmed);                       // -10 realized against a 5 cap
            Assert.Equal(DeploymentStatus.Paused, (await deployments.GetAsync(id))!.Status);
        }

        [Fact]
        public void Kraken_close_orders_are_found_by_their_parent()
        {
            var response = JObject.Parse(@"{ ""error"": [], ""result"": { ""open"": {
                ""OCHILD"": { ""refid"": ""OPARENT"", ""status"": ""open"" },
                ""OTHER"": { ""refid"": null, ""status"": ""open"" } } } }");
            Assert.Equal(new[] { "OCHILD" }, KrakenCloseLegs.Parse(response, "open", "OPARENT"));
        }
    }
}
