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
        /// <summary>The words of a refusal; null refuses nothing.</summary>
        public Func<OrderRequest, string?> RefuseWith = _ => null;
        public Func<OrderRequest, bool> LoseReply = _ => false;
        /// <summary>Orders the venue has although its reply was lost, by client id.</summary>
        public readonly Dictionary<string, string> ByClientId = new();
        public bool RefuseCancel;
        /// <summary>Market orders execute in full at this price as they arrive; null leaves them open.</summary>
        public decimal? FillMarketsAt;
        /// <summary>How much of each such market order executes before it ends.</summary>
        public decimal FillShare = 1m;
        public int LargestQuery = 50;
        private int next;

        // Kraken's cl_ord_id: a UUID with or without dashes, or free text of at most 18 characters.
        private static bool ValidClientId(string id) => id.Length <= 18 || Guid.TryParseExact(id, "N", out _) || Guid.TryParseExact(id, "D", out _);

        public async Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default)
        {
            if (BeforePlace != null) await BeforePlace(request);
            Placed.Add(request);
            bool badId = !ValidClientId(request.IntentId);
            string? words = RefuseWith(request);
            bool refused = badId || words != null || Refuse(request);
            string id = "O" + (++next);
            if (!refused && LoseReply(request))
                return new OrderIntent
                {
                    Id = Guid.NewGuid().ToString("N"), IntentId = request.IntentId, DeploymentId = deploymentId, Request = request,
                    Status = OrderStatus.Pending, PlacedUtc = DateTime.UtcNow, Error = "timeout",
                };
            if (!refused) Orders[id] = Report(id, request.Side, 0m, 0m, closed: false, request.Symbol);
            if (!refused && request.Type == OrderType.Market && FillMarketsAt is { } price) Fill(id, request.Qty * FillShare, price);
            return new OrderIntent
            {
                Id = Guid.NewGuid().ToString("N"), IntentId = request.IntentId, DeploymentId = deploymentId, Request = request,
                Status = refused ? OrderStatus.Rejected : OrderStatus.Open, PlacedUtc = DateTime.UtcNow,
                ExchangeOrderId = refused ? null : id, Error = badId ? "EGeneral:Invalid arguments:cl_ord_id" : refused ? words ?? "EOrder:Insufficient funds" : null,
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
        {
            var ids = exchangeOrderIds.ToList();
            if (ids.Count > LargestQuery) return Task.FromResult<IReadOnlyList<ExchangeFill>>(Array.Empty<ExchangeFill>());
            return Task.FromResult<IReadOnlyList<ExchangeFill>>(ids.Where(Orders.ContainsKey).Select(id => Orders[id]).ToList());
        }

        public Task<string?> FindByClientIdAsync(string clientOrderId, CancellationToken ct)
            => Task.FromResult(ByClientId.TryGetValue(clientOrderId, out var id) ? id : null);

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

        public void Open(string id, OrderSide side, string symbol) => Orders[id] = Report(id, side, 0m, 0m, closed: false, symbol);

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
        public Func<PortfolioBar, Task>? OnBar;
        public Func<Task>? OnCandle;
        public override StrategySymbols DeclareSymbols() => StrategySymbols.Of("BTCUSDT");
        public override Task OnUniverseBar(PortfolioBar bar, CancellationToken ct) => OnBar?.Invoke(bar) ?? Task.CompletedTask;
        public override Task OnCandleClose(OHLCCandle candle, CancellationToken ct) => OnCandle?.Invoke() ?? Task.CompletedTask;
        public override Task OnOrderFilled(FillEvent fill, CancellationToken ct) { Fills.Add(fill); return Task.CompletedTask; }
    }

    /// <summary>I0370, I0371, I0369, I0367, I0373, I0401, I0414, I0415: live order handling.</summary>
    [Collection("LiveOrderGate")] // the gate is one per process, and SessionLimitsTests attaches to it too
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
            TestSqlitePools.ClearUnder(dbPath);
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
            // No bars are loaded here, and the risk gate refuses an order it has no price to size.
            var session = new LiveSession(id, config, strategy, router, venue, orders, fills, equity, deployments, Log, Err) { PriceSource = (_, _) => Task.FromResult(100m) };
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
            IntentId = Guid.NewGuid().ToString("N"), Side = OrderSide.Buy, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 1m,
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
            await desk.ManageBracketsAsync(_ => quiet, TimeInterval.OneHour, _ => position, r => r, Book, CancellationToken.None);
            Assert.Empty(venue.Cancelled);

            var touched = new OHLCCandle(DateTime.UtcNow, 105, 121, 104, 118, 1);
            await desk.ManageBracketsAsync(_ => touched, TimeInterval.OneHour, _ => position, r => r, Book, CancellationToken.None);
            Assert.Equal(new[] { "C1" }, venue.Cancelled);
            var exit = venue.Placed[^1];
            Assert.Equal(OrderSide.Sell, exit.Side);
            Assert.Equal(OrderType.Market, exit.Type);
            Assert.Equal(1m, exit.Qty);
            Assert.Equal(OrderStatus.Open.ToString(), (await orders.ListByDeploymentAsync(id)).Single(r => r.IntentId == exit.IntentId).Status);
        }

        /// <summary>A desk whose entry of 1 at 100 has filled, with its stop resting at the venue as C1.</summary>
        private async Task<DeskRig> EnteredAsync(decimal? tp = 120m)
        {
            var rig = new DeskRig { Venue = new FakeVenue() };
            string id = await InsertRowAsync(new DeploymentConfig { StrategyClass = "x", Symbol = "BTCUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Live });
            rig.Desk = new LiveOrderDesk(id, rig.Venue, orders, fills, Log, Err);
            await rig.Desk.PlaceAsync(Entry(sl: 90m, tp: tp), CancellationToken.None);
            rig.Venue.Fill("O1", 1m, 100m);
            rig.Venue.OpenLeg("O1", "C1", OrderSide.Sell, "BTCUSDT");
            await rig.ReconcileAsync();
            return rig;
        }

        private sealed class DeskRig
        {
            public FakeVenue Venue = null!;
            public LiveOrderDesk Desk = null!;
            public decimal Position;
            private Task Book(LiveFill f) { Position += f.Side == OrderSide.Buy ? f.Fill.Qty : -f.Fill.Qty; return Task.CompletedTask; }
            public Task ReconcileAsync() => Desk.ReconcileAsync(Book, CancellationToken.None);
            public Task TendAsync(OHLCCandle? bar = null) => Desk.ManageBracketsAsync(_ => bar, TimeInterval.OneHour, _ => Position, r => r, Book, CancellationToken.None);
            public Task FlattenAsync() => Desk.FlattenAsync(() => new Dictionary<string, decimal> { ["BTCUSDT"] = Position }, r => r, Book, CancellationToken.None);
            public string LastId => Venue.Orders.Keys.Last();
            public List<OrderRequest> Exits => Venue.Placed.Where(r => r.Side == OrderSide.Sell && r.Type == OrderType.Market).ToList();
        }

        private static OHLCCandle Touching(DateTime? open = null) => new(open ?? DateTime.UtcNow, 105, 121, 104, 118, 1);

        [Fact]
        public async Task A_refused_target_exit_puts_the_stop_back_and_is_tried_again()
        {
            var rig = await EnteredAsync();
            rig.Venue.Refuse = r => r.Type == OrderType.Market;
            await rig.TendAsync(Touching());
            Assert.Single(rig.Exits);
            var stop = rig.Venue.Placed[^1];
            Assert.Equal((OrderType.StopLoss, 90m, 1m), (stop.Type, stop.StopPrice, stop.Qty));
            string stopId = rig.LastId;

            // The bar no longer matters: the target was reached, so the position is due to be closed.
            rig.Venue.Refuse = _ => false;
            await rig.TendAsync();
            Assert.Contains(stopId, rig.Venue.Cancelled);
            Assert.Equal(2, rig.Exits.Count);

            rig.Venue.Fill(rig.LastId, 1m, 118m);
            await rig.ReconcileAsync();
            Assert.Equal(0m, rig.Position);
            await rig.TendAsync(Touching());
            await rig.TendAsync(Touching());
            Assert.Equal(2, rig.Exits.Count);
            Assert.False(rig.Desk.HasWork);
        }

        [Fact]
        public async Task An_exit_refused_again_and_again_leaves_the_stop_resting_between_tries()
        {
            var rig = await EnteredAsync();
            rig.Venue.Refuse = r => r.Type == OrderType.Market;
            for (int i = 0; i < 10; i++) await rig.TendAsync(Touching());
            Assert.Equal(3, rig.Exits.Count);
            Assert.False(rig.Venue.Orders[rig.LastId].Closed);
        }

        [Fact]
        public async Task An_exit_whose_outcome_is_unknown_is_looked_up_and_never_sent_twice()
        {
            var rig = await EnteredAsync();
            rig.Venue.LoseReply = r => r.Type == OrderType.Market;
            await rig.TendAsync(Touching());
            var exit = Assert.Single(rig.Exits);
            for (int i = 0; i < 4; i++) { await rig.ReconcileAsync(); await rig.TendAsync(Touching()); }
            Assert.Single(rig.Exits);
            var ex = await Assert.ThrowsAsync<LiveFlattenException>(() => rig.FlattenAsync());
            Assert.Contains("unknown", ex.Message);
            Assert.Single(rig.Exits);

            rig.Venue.Open("LATE", OrderSide.Sell, "BTCUSDT");
            rig.Venue.Fill("LATE", 1m, 119m);
            rig.Venue.ByClientId[exit.IntentId] = "LATE";
            await rig.ReconcileAsync();
            Assert.Equal(0m, rig.Position);
        }

        [Theory]
        [InlineData("fills at once")]
        [InlineData("stays open")]
        [InlineData("outcome unknown")]
        public async Task A_bar_that_is_both_target_and_exit_signal_sells_once(string exit)
        {
            var (session, strategy, venue, _) = await LiveAsync();
            session.Arm();
            await strategy.Host.SubmitOrderAsync(Entry());
            venue.Fill("O1", 1m, 100m);
            venue.OpenLeg("O1", "C1", OrderSide.Sell, "BTCUSDT");
            await Reconcile(session);
            if (exit == "fills at once") venue.FillMarketsAt = 119m;
            if (exit == "outcome unknown") venue.LoseReply = r => r.Side == OrderSide.Sell;

            var refused = new List<OrderIntent>();
            bool acted = false;
            strategy.OnCandle = async () =>
            {
                acted = true;
                if (strategy.Host.CurrentPosition is not { Qty: > 0m } held) return;
                refused.Add(await strategy.Host.SubmitOrderAsync(new OrderRequest
                {
                    IntentId = Guid.NewGuid().ToString("N"), Side = OrderSide.Sell, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = held.Qty,
                }));
            };
            await session.OnBarAsync(Touching(), CancellationToken.None);

            Assert.True(acted);
            Assert.Equal(new[] { "C1" }, venue.Cancelled);
            var sell = Assert.Single(venue.Placed, r => r.Side == OrderSide.Sell);
            Assert.Equal(1m, sell.Qty);
            if (exit == "fills at once") { Assert.Empty(refused); Assert.Null(session.GetPosition()); }
            else Assert.Equal(OrderStatus.Rejected, Assert.Single(refused).Status);
            Assert.True(session.IsArmed);
        }

        [Fact]
        public async Task A_strategy_exit_of_unknown_outcome_is_not_followed_by_the_target_exit()
        {
            var rig = await EnteredAsync();
            rig.Venue.LoseReply = r => r.Type == OrderType.Market;
            var close = new OrderRequest { IntentId = "out", Side = OrderSide.Sell, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 1m };
            Assert.Equal(OrderStatus.Pending, (await rig.Desk.PlaceAsync(close, CancellationToken.None)).Status);
            await rig.TendAsync(Touching());
            Assert.Single(rig.Exits);
            Assert.Empty(rig.Venue.Cancelled);

            // Shown absent, the way is clear for the target's own exit.
            rig.Venue.LoseReply = _ => false;
            rig.Desk.AbsentAfter = TimeSpan.Zero;
            for (int i = 0; i < 3; i++) await rig.ReconcileAsync();
            await rig.TendAsync(Touching());
            Assert.Equal(2, rig.Exits.Count);
        }

        [Fact]
        public async Task A_replacement_stop_that_never_arrived_is_placed_again()
        {
            var rig = await EnteredAsync();
            await rig.Desk.PlaceAsync(new OrderRequest { IntentId = "reduce", Side = OrderSide.Sell, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 0.4m }, CancellationToken.None);
            rig.Venue.Fill("O2", 0.4m, 105m);
            await rig.ReconcileAsync();
            rig.Venue.LoseReply = r => r.Type == OrderType.StopLoss;
            await rig.TendAsync();
            rig.Venue.LoseReply = _ => false;
            int Stops() => rig.Venue.Placed.Count(r => r.Type == OrderType.StopLoss);
            Assert.Equal(1, Stops());

            for (int i = 0; i < 4; i++) { await rig.ReconcileAsync(); await rig.TendAsync(); }
            Assert.Equal(1, Stops());                                                    // too early to call it absent
            rig.Desk.AbsentAfter = TimeSpan.Zero;
            await rig.ReconcileAsync();
            await rig.TendAsync();
            Assert.Equal(2, Stops());
            var stop = rig.Venue.Placed[^1];
            Assert.Equal((OrderType.StopLoss, OrderSide.Sell, 90m, 0.6m), (stop.Type, stop.Side, stop.StopPrice, stop.Qty));

            await rig.TendAsync(Touching());                                             // the target is still watched
            Assert.Contains(rig.Venue.Orders.Keys.ElementAt(rig.Venue.Orders.Count - 2), rig.Venue.Cancelled);
            Assert.Equal(0.6m, rig.Exits[^1].Qty);
        }

        [Fact]
        public async Task A_target_is_only_judged_on_prices_after_the_entry()
        {
            var rig = await EnteredAsync();
            var now = DateTime.UtcNow;
            await rig.TendAsync(Touching(now.AddMinutes(-61)));                          // ended before the entry
            Assert.Empty(rig.Venue.Cancelled);
            await rig.TendAsync(Touching(now.AddMinutes(-30)));                          // under way: closed at 118, under 120
            Assert.Empty(rig.Venue.Cancelled);
            await rig.TendAsync(new OHLCCandle(now.AddMinutes(-30), 105, 125, 104, 122, 1)); // closed above the target
            Assert.Equal(new[] { "C1" }, rig.Venue.Cancelled);
            Assert.Single(rig.Exits);
        }

        [Fact]
        public async Task A_reduced_position_has_its_stop_cut_down()
        {
            var rig = await EnteredAsync();
            await rig.Desk.PlaceAsync(new OrderRequest { IntentId = "reduce", Side = OrderSide.Sell, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 0.4m }, CancellationToken.None);
            rig.Venue.Fill("O2", 0.4m, 105m);
            await rig.ReconcileAsync();
            rig.Venue.Refuse = r => r.Type == OrderType.StopLoss;
            await rig.TendAsync();
            Assert.Equal(new[] { "C1" }, rig.Venue.Cancelled);

            rig.Venue.Refuse = _ => false;                                               // the refused stop is tried again
            await rig.TendAsync();
            var stop = rig.Venue.Placed[^1];
            Assert.Equal((OrderType.StopLoss, OrderSide.Sell, 90m, 0.6m), (stop.Type, stop.Side, stop.StopPrice, stop.Qty));
            int placed = rig.Venue.Placed.Count;
            await rig.TendAsync();
            Assert.Equal(placed, rig.Venue.Placed.Count);

            rig.Venue.Fill(rig.LastId, 0.6m, 90m);
            await rig.ReconcileAsync();
            await rig.TendAsync();
            await rig.TendAsync();
            Assert.Equal(0m, rig.Position);
            Assert.False(rig.Desk.HasWork);
        }

        [Fact]
        public async Task An_exit_and_reentry_drops_the_older_stop_only()
        {
            var rig = await EnteredAsync();
            await rig.Desk.PlaceAsync(new OrderRequest { IntentId = "out", Side = OrderSide.Sell, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 1m }, CancellationToken.None);
            await rig.Desk.PlaceAsync(Entry(sl: 95m, tp: 130m), CancellationToken.None);
            rig.Venue.Fill("O2", 1m, 105m);
            rig.Venue.Fill("O3", 1m, 105m);
            rig.Venue.OpenLeg("O3", "C3", OrderSide.Sell, "BTCUSDT");
            await rig.ReconcileAsync();
            await rig.TendAsync();
            Assert.Equal(1m, rig.Position);
            Assert.Equal(new[] { "C1" }, rig.Venue.Cancelled);
            Assert.Equal(3, rig.Venue.Placed.Count);
        }

        [Fact]
        public async Task More_than_fifty_orders_are_asked_about_in_batches()
        {
            var venue = new FakeVenue();
            string id = await InsertRowAsync(new DeploymentConfig { StrategyClass = "x", Symbol = "BTCUSDT", Interval = TimeInterval.OneHour, Mode = SessionMode.Live });
            var desk = new LiveOrderDesk(id, venue, orders, fills, Log, Err);
            decimal position = 0m;
            Task Book(LiveFill f) { position += f.Fill.Qty; return Task.CompletedTask; }
            for (int i = 0; i < 120; i++) await desk.PlaceAsync(Entry(null, null), CancellationToken.None);
            foreach (var order in venue.Orders.Keys.ToList()) venue.Fill(order, 1m, 100m);

            venue.LargestQuery = 0;
            await desk.ReconcileAsync(Book, CancellationToken.None);
            Assert.Equal(0m, position);
            Assert.Equal(3, errors.Count(e => e.Contains("left out")));

            venue.LargestQuery = 50;
            await desk.ReconcileAsync(Book, CancellationToken.None);
            Assert.Equal(120m, position);
            Assert.Equal(0, desk.TrackedCount);
        }

        [Fact]
        public async Task A_strategy_exit_takes_the_stop_off_the_venue_at_once()
        {
            var (session, strategy, venue, _) = await LiveAsync();
            session.Arm();
            await strategy.Host.SubmitOrderAsync(Entry());
            venue.Fill("O1", 1m, 100m);
            venue.OpenLeg("O1", "C1", OrderSide.Sell, "BTCUSDT");
            await Reconcile(session);

            await strategy.Host.SubmitOrderAsync(new OrderRequest { IntentId = "exit", Side = OrderSide.Sell, Type = OrderType.Market, Symbol = "BTCUSDT", Qty = 1m });
            venue.Fill("O2", 1m, 104m);
            await session.SettleAfterStrategyAsync(CancellationToken.None);
            Assert.Null(session.GetPosition());
            Assert.Equal(new[] { "C1" }, venue.Cancelled);
            Assert.Equal(2, venue.Placed.Count);
        }

        [Fact]
        public async Task A_basket_entry_is_not_closed_by_the_bar_that_signalled_it()
        {
            var (session, strategy, venue, _) = await BasketAsync();
            session.Arm();
            var open = CandleClock.LastClosedOpen(DateTime.UtcNow, TimeInterval.OneHour);
            static Dictionary<string, IReadOnlyList<OHLCCandle>> Bar(OHLCCandle c) => new() { ["ETHUSDT"] = new[] { c } };
            session.Seed(Bar(new OHLCCandle(open.AddHours(-1), 100, 101, 99, 100, 1)));
            strategy.OnBar = async _ =>
            {
                strategy.OnBar = null;
                await strategy.Host.SubmitOrderAsync(new OrderRequest
                {
                    IntentId = "in", Side = OrderSide.Buy, Type = OrderType.Market, Symbol = "ETHUSDT", Qty = 1m, StopLossPrice = 95m, TakeProfitPrice = 103m,
                });
                venue.Fill("O1", 1m, 100m);
                venue.OpenLeg("O1", "C1", OrderSide.Sell, "ETHUSDT");
            };

            Assert.True(await session.IngestAsync(Bar(new OHLCCandle(open, 100, 104, 99, 100, 1)), CancellationToken.None)); // high above the target
            await session.TendLiveAsync(CancellationToken.None);
            await session.TendLiveAsync(CancellationToken.None);
            Assert.Equal(1m, session.PortfolioPositions()["ETHUSDT"]);
            Assert.Empty(venue.Cancelled);
            Assert.Single(venue.Placed);

            await session.IngestAsync(Bar(new OHLCCandle(open.AddHours(1), 100, 104, 99, 103.5m, 1)), CancellationToken.None);
            await session.TendLiveAsync(CancellationToken.None);
            Assert.Equal(new[] { "C1" }, venue.Cancelled);
            Assert.Equal(2, venue.Placed.Count);
        }

        [Fact]
        public async Task A_basket_stop_out_is_booked_before_the_next_bar_is_decided()
        {
            var (session, strategy, venue, _) = await BasketAsync();
            session.Arm();
            var open = CandleClock.LastClosedOpen(DateTime.UtcNow, TimeInterval.OneHour);
            static Dictionary<string, IReadOnlyList<OHLCCandle>> Bar(DateTime at) => new() { ["ETHUSDT"] = new[] { new OHLCCandle(at, 100, 101, 99, 100, 1) } };
            session.Seed(Bar(open.AddHours(-1)));
            await strategy.Host.SubmitOrderAsync(new OrderRequest
            {
                IntentId = "in", Side = OrderSide.Buy, Type = OrderType.Market, Symbol = "ETHUSDT", Qty = 1m, StopLossPrice = 97m,
            });
            venue.Fill("O1", 1m, 100m);
            venue.OpenLeg("O1", "C1", OrderSide.Sell, "ETHUSDT");
            await session.TendLiveAsync(CancellationToken.None);
            Assert.Equal(1m, session.PortfolioPositions()["ETHUSDT"]);

            venue.Fill("C1", 1m, 97m);
            decimal equitySeen = 0m;
            strategy.OnBar = async _ =>
            {
                equitySeen = strategy.Host.Equity;
                foreach (var (symbol, qty) in strategy.Host.PortfolioPositions)
                    await strategy.Host.SubmitOrderAsync(new OrderRequest
                    {
                        IntentId = Guid.NewGuid().ToString("N"), Side = OrderSide.Sell, Type = OrderType.Market, Symbol = symbol, Qty = qty,
                    });
            };
            Assert.True(await session.IngestAsync(Bar(open), CancellationToken.None));
            Assert.Equal(9_997m, equitySeen);
            Assert.Single(venue.Placed);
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
            await desk.ManageBracketsAsync(_ => touched, TimeInterval.OneHour, _ => position, r => r, Book, CancellationToken.None);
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
            venue.Refuse = r => r.Side == OrderSide.Sell;

            session.Disarm();
            await Assert.ThrowsAsync<LiveFlattenException>(() => session.FlattenAsync());
            Assert.NotNull(session.FlattenFailure);
            Assert.Contains(errors, e => e.Contains("flatten failed"));
        }

        [Theory]
        [InlineData(KillScopeKind.Venue, "Kraken", false)]
        [InlineData(KillScopeKind.Account, "kraken-live", false)]
        [InlineData(KillScopeKind.Account, "kraken-live", true)]
        public async Task A_firm_kill_switch_stops_an_armed_deployment(KillScopeKind kind, string scope, bool basket)
        {
            LiveSession? single = null;
            MultiAssetSession? multi = null;
            HostProbe strategy; FakeVenue venue; string id;
            if (basket) (multi, strategy, venue, id) = await BasketAsync();
            else (single, strategy, venue, id) = await LiveAsync();
            single?.Arm();
            multi?.Arm();
            await deployments.SetArmedLiveAsync(id, DateTime.UtcNow);
            Assert.Equal(DeploymentStatus.Running, (await deployments.GetAsync(id))!.Status);
            var controls = new EmergencyControls();
            controls.Engage(new KillSwitch { Kind = kind, Scope = scope, Reason = "stop everything", TriggeredBy = "test" });
            LiveOrderGate.Attach(controls);
            try
            {
                var placed = await strategy.Host.SubmitOrderAsync(Entry(null, null));
                Assert.Equal(OrderStatus.Rejected, placed.Status);
                Assert.Contains("stop everything", placed.Error);
                Assert.Empty(venue.Placed);
                Assert.False(single?.IsArmed ?? multi!.IsArmed);
                Assert.Equal(DeploymentStatus.Paused, (await deployments.GetAsync(id))!.Status);
            }
            finally { LiveOrderGate.Detach(); }
        }

        private async Task<(MultiAssetSession Session, HostProbe Strategy, FakeVenue Venue, string Id)> BasketAsync()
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
                orders, fills, equity, deployments, Log, Err, basket: new[] { "ETHUSDT", "BTCUSDT" }) { PriceSource = (_, _) => Task.FromResult(100m) };
            return (session, strategy, venue, id);
        }

        [Fact]
        public async Task A_live_basket_books_only_fills_and_trips_on_its_daily_loss()
        {
            var (session, strategy, venue, id) = await BasketAsync();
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
