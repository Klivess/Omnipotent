using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Api;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Services.OmniTrader.Strategy;
using Omnipotent.Tests.AuditFixes.P004OmniTrader;

namespace Omnipotent.Tests.AuditFixes.R03LiveSessions
{
    /// <summary>The recording venue, plus what the account behind it holds.</summary>
    internal sealed class AccountVenue : IOrderRouter, ICloseLegLookup, IVenueHoldings
    {
        public readonly FakeVenue Orders = new();
        public Func<string, decimal>? Holds;
        public int Reads;
        public Func<Task>? BeforeRead;
        public bool LegLookupDown;

        public Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default) => Orders.PlaceOrderAsync(deploymentId, request, ct);
        public Task CancelOrderAsync(OrderIntent intent, CancellationToken ct = default) => Orders.CancelOrderAsync(intent, ct);
        public Task<IReadOnlyList<ExchangeFill>> QueryFillsAsync(IEnumerable<string> ids, CancellationToken ct = default) => Orders.QueryFillsAsync(ids, ct);
        public Task<IReadOnlyList<string>> FindCloseLegsAsync(string parent, DateTime placedUtc, CancellationToken ct) => LegLookupDown ? throw new HttpRequestException("Kraken is down") : Orders.FindCloseLegsAsync(parent, placedUtc, ct);
        public Task<string?> FindByClientIdAsync(string id, CancellationToken ct) => Orders.FindByClientIdAsync(id, ct);
        public async Task<Func<string, decimal>> ReadHoldingsAsync(bool margin, CancellationToken ct)
        {
            Reads++;
            if (BeforeRead != null) await BeforeRead();
            return Holds ?? throw new HttpRequestException("Kraken is down");
        }
    }

    internal sealed class SymbolProbe : TradingStrategy
    {
        private readonly string[] symbols;
        public SymbolProbe(params string[] symbols) => this.symbols = symbols;
        public IStrategyHost Host => Ctx.Host;
        public override StrategySymbols DeclareSymbols() => symbols.Length == 1 ? StrategySymbols.Of(symbols[0]) : new StrategySymbols { Fixed = symbols };
        public override Task OnUniverseBar(PortfolioBar bar, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>I0369, I0372, I0407, I0307: flattening, the saved live book, working orders and the position cap.</summary>
    public partial class LiveBookTests : IDisposable
    {
        private readonly string dbPath = Path.Combine(Path.GetTempPath(), $"ot-r03-{Guid.NewGuid():N}.db");
        private readonly OmniTraderDb db;
        private readonly DeploymentRepository deployments;
        private readonly OrderRepository orders;
        private readonly FillRepository fills;
        private readonly LiveBookStore books;
        private readonly AccountVenue venue = new();
        private readonly List<string> errors = new();
        private readonly List<SymbolProbe> strategies = new();

        public LiveBookTests()
        {
            db = new OmniTraderDb(dbPath);
            db.InitialiseAsync().GetAwaiter().GetResult();
            deployments = new DeploymentRepository(db);
            orders = new OrderRepository(db);
            fills = new FillRepository(db);
            books = new LiveBookStore(db);
            var last = CandleClock.LastClosedOpen(DateTime.UtcNow, TimeInterval.OneDay);
            var bars = Enumerable.Range(0, 600).Select(i => new OHLCCandle(last.AddDays(i - 599), 100m, 101m, 99m, 100m, 1000)).ToList();
            foreach (string s in new[] { "AAAUSDT", "BBBUSDT" }) new CandleCacheRepository(db).UpsertManyAsync(s, TimeInterval.OneDay, bars).GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            db.Dispose();
            TestSqlitePools.ClearUnder(dbPath);
            try { File.Delete(dbPath); } catch { }
        }

        private SymbolProbe Strategy => strategies[^1];
        private FakeVenue Kraken => venue.Orders;

        /// <summary>One process's session manager; a second one is a restart.</summary>
        private SessionManager Manager(bool basket = false)
        {
            string[] symbols = basket ? new[] { "AAAUSDT", "BBBUSDT" } : new[] { "AAAUSDT" };
            var registry = new StrategyRegistry();
            registry.RegisterDynamic(new StrategyDescriptor
            {
                Name = "r03", Description = "", ClassName = "test:r03", Type = typeof(SymbolProbe), Source = "script",
                Factory = () => { var s = new SymbolProbe(symbols); strategies.Add(s); return s; },
            });
            return new SessionManager(new MarketDataRouter(new CandleCacheRepository(db)), registry, deployments, orders, fills, new EquityRepository(db),
                () => venue, _ => { }, (m, e) => { lock (errors) errors.Add(e == null ? m : $"{m}: {e.Message}"); }, liveBooks: books);
        }

        private static DeploymentConfig Config(decimal cap = 100_000m, decimal leverage = 1m) => new()
        {
            StrategyClass = "test:r03", Symbol = "AAAUSDT", Interval = TimeInterval.OneDay, Mode = SessionMode.Live,
            Caps = new RiskCaps { MaxPositionQuoteUsd = cap, MaxDailyLossUsd = 1_000m }, Margin = new MarginSettings { Leverage = leverage },
        };

        private static OrderRequest Order(OrderSide side, decimal qty, OrderType type = OrderType.Market, decimal? stop = null, decimal? limit = null,
            decimal? sl = null, decimal? tp = null) => new()
        {
            IntentId = Guid.NewGuid().ToString("N"), Side = side, Type = type, Symbol = "AAAUSDT", Qty = qty,
            StopPrice = stop, LimitPrice = limit, StopLossPrice = sl, TakeProfitPrice = tp,
        };

        /// <summary>An armed deployment that bought 2 at 100 with its stop resting as C1.</summary>
        private async Task<(SessionManager Manager, string Id)> HoldingAsync(bool basket = false, decimal leverage = 1m)
        {
            var manager = Manager(basket);
            string id = await manager.CreateDeploymentAsync(Config(leverage: leverage));
            if (basket) await StopLoopAsync(manager.LiveOf(id)!);
            Assert.True(await manager.ArmLiveAsync(id));
            Kraken.FillMarketsAt = 100m;
            await Strategy.Host.SubmitOrderAsync(Order(OrderSide.Buy, 2m, sl: 90m, tp: 120m));
            Kraken.OpenLeg("O1", "C1", OrderSide.Sell, "AAAUSDT");
            await manager.LiveOf(id)!.ReconcileFillsAsync(CancellationToken.None);
            Assert.Equal(2m, manager.LiveOf(id)!.Holdings["AAAUSDT"]);
            return (manager, id);
        }

        /// <summary>A basket steps by itself, at any moment of a test that takes its steps by hand: whichever came first
        /// did the work, and the other found it half done.</summary>
        private static async Task StopLoopAsync(object session)
        {
            object? Field(string name) => typeof(MultiAssetSession).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(session);
            ((CancellationTokenSource)Field("cts")!).Cancel();
            await ((Task)Field("loopTask")!).WaitAsync(TimeSpan.FromSeconds(60));
        }

        private async Task<SessionManager> RestartAsync(SessionManager old, bool basket = false)
        {
            await old.ShutdownAsync();
            var next = Manager(basket);
            await next.RecoverAsync().WaitAsync(TimeSpan.FromSeconds(60));
            return next;
        }

        private async Task<DeploymentStatus> StatusAsync(string id) => (await deployments.GetAsync(id))!.Status;

        // ── I0369 ──

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_pause_that_cannot_close_is_an_error_not_a_pause(bool basket)
        {
            var (manager, id) = await HoldingAsync(basket);
            Kraken.Refuse = r => r.Side == OrderSide.Sell;
            var ex = await Assert.ThrowsAsync<LiveFlattenException>(() => manager.PauseAsync(id));
            Assert.Contains("refused", ex.Message);
            Assert.False(manager.IsDeploymentArmed(id));
            Assert.Equal(DeploymentStatus.Errored, await StatusAsync(id));
            Assert.Contains("may still be open", (await deployments.GetAsync(id))!.Error);

            Kraken.Refuse = _ => false;
            Assert.True(await manager.PauseAsync(id));
            Assert.Empty(manager.LiveOf(id)!.Holdings);
            Assert.Equal(DeploymentStatus.Paused, await StatusAsync(id));
            Assert.Null((await deployments.GetAsync(id))!.Error);
            await manager.ShutdownAsync();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_stop_that_cannot_close_keeps_the_session_and_can_be_tried_again(bool basket)
        {
            var (manager, id) = await HoldingAsync(basket);
            Kraken.LoseReply = r => r.Side == OrderSide.Sell;
            await Assert.ThrowsAsync<LiveFlattenException>(() => manager.DeleteAsync(id));
            Assert.NotNull(manager.LiveOf(id));
            Assert.Equal(DeploymentStatus.Errored, await StatusAsync(id));

            // The close had gone through after all: it is found by its client id, and not sent twice.
            var close = Kraken.Placed[^1];
            Kraken.Open("LATE", OrderSide.Sell, "AAAUSDT");
            Kraken.Fill("LATE", 2m, 101m);
            Kraken.ByClientId[close.IntentId] = "LATE";
            int sent = Kraken.Placed.Count;
            Assert.True(await manager.KillAsync(id));
            Assert.Equal(sent, Kraken.Placed.Count);
            Assert.Null(manager.LiveOf(id));
            Assert.Equal(DeploymentStatus.Stopped, await StatusAsync(id));
            Assert.Null((await deployments.GetAsync(id))!.Error);
        }

        [Fact]
        public async Task Stopping_a_basket_closes_what_it_holds()
        {
            var (manager, id) = await HoldingAsync(basket: true);
            Assert.True(await manager.KillAsync(id));
            Assert.Contains("C1", Kraken.Cancelled);
            Assert.Equal((OrderSide.Sell, 2m), (Kraken.Placed[^1].Side, Kraken.Placed[^1].Qty));
        }

        [Fact]
        public async Task A_position_already_sold_by_hand_does_not_make_a_deployment_unstoppable()
        {
            var (manager, id) = await HoldingAsync();
            venue.Holds = _ => 0.5m;
            Kraken.Refuse = r => r.Side == OrderSide.Sell && r.Qty > 0.5m;
            Assert.True(await manager.KillAsync(id));
            Assert.Equal(0.5m, Kraken.Placed[^1].Qty);
            Assert.Equal(DeploymentStatus.Stopped, await StatusAsync(id));
            Assert.Contains(errors, e => e.Contains("written off"));
        }

        [Fact]
        public async Task A_deployment_can_be_stopped_as_it_stands_and_says_what_it_left()
        {
            var (manager, id) = await HoldingAsync();
            int sent = Kraken.Placed.Count;
            Assert.True(await manager.KillAsync(id, closePositions: false));
            Assert.Equal(sent, Kraken.Placed.Count);
            Assert.Empty(Kraken.Cancelled);
            Assert.Contains("2 AAAUSDT held", (await deployments.GetAsync(id))!.Error);
        }

        [Fact]
        public async Task Pausing_a_basket_without_the_order_permission_only_disarms_it()
        {
            var (manager, id) = await HoldingAsync(basket: true);
            int sent = Kraken.Placed.Count;
            Assert.Equal((true, true), await OmniTraderRoutes.PauseAsync(manager, id, mayClosePositions: false));
            Assert.Equal(sent, Kraken.Placed.Count);
            Assert.False(manager.IsDeploymentArmed(id));
            await manager.ShutdownAsync();
        }

        // ── I0372 ──

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_restart_brings_back_the_position_cash_and_orders(bool basket)
        {
            var (first, id) = await HoldingAsync(basket);
            venue.Holds = _ => 2m;
            var manager = await RestartAsync(first, basket);
            var session = manager.LiveOf(id)!;
            Assert.Equal(DeploymentStatus.Paused, await StatusAsync(id));
            Assert.False(manager.IsDeploymentArmed(id));
            Assert.False(session.Unverified);
            Assert.Equal(2m, session.Holdings["AAAUSDT"]);
            Assert.Equal(9_800m, Strategy.Host.QuoteBalance);
            if (!basket) Assert.Equal(100m, Strategy.Host.CurrentPosition!.AveragePrice);
            Assert.Equal((OrderType.StopLoss, 90m), (Strategy.Host.WorkingOrders.Single().Request.Type, Strategy.Host.WorkingOrders.Single().Request.StopPrice));
            Assert.True(await manager.ArmLiveAsync(id));

            Assert.True(await manager.KillAsync(id));
            Assert.Contains("C1", Kraken.Cancelled);
            Assert.Equal(2m, Kraken.Placed[^1].Qty);
        }

        [Fact]
        public async Task A_stop_that_filled_while_the_process_was_down_is_booked_once()
        {
            var (first, id) = await HoldingAsync();
            await first.ShutdownAsync();
            Kraken.Fill("C1", 2m, 90m);
            var manager = Manager();
            await manager.RecoverAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Empty(manager.LiveOf(id)!.Holdings);
            Assert.Equal(9_980m, Strategy.Host.QuoteBalance);
            Assert.True(await manager.ArmLiveAsync(id));

            manager = await RestartAsync(manager);
            Assert.Equal(9_980m, Strategy.Host.QuoteBalance);
            Assert.Empty(manager.LiveOf(id)!.Holdings);
            await manager.ShutdownAsync();
        }

        [Fact]
        public async Task The_target_is_still_carried_out_after_a_restart()
        {
            var (first, id) = await HoldingAsync();
            venue.Holds = _ => 2m;
            var manager = await RestartAsync(first);
            Assert.True(manager.TryGetLive(id, out var session));
            Kraken.FillMarketsAt = 120m;
            await session!.OnBarAsync(new OHLCCandle(CandleClock.LastClosedOpen(DateTime.UtcNow, TimeInterval.OneDay).AddDays(1), 105, 121, 104, 120.5m, 1), CancellationToken.None);
            Assert.Equal(new[] { "C1" }, Kraken.Cancelled);
            Assert.Null(session.GetPosition());
            await manager.ShutdownAsync();
        }

        [Fact]
        public async Task Arming_is_refused_while_the_book_and_the_account_disagree()
        {
            var (first, id) = await HoldingAsync();
            venue.Holds = null;                                         // the account cannot be read
            var manager = await RestartAsync(first);
            Assert.True(manager.LiveOf(id)!.Unverified);
            Assert.False(await manager.ArmLiveAsync(id));
            Assert.Contains("could not be read", manager.RecoveryHoldOf(id));

            // Unchecked, its target is not acted on: the coins may be somebody else's by now.
            manager.TryGetLive(id, out var session);
            var day = CandleClock.LastClosedOpen(DateTime.UtcNow, TimeInterval.OneDay).AddDays(1);
            await session!.OnBarAsync(new OHLCCandle(day, 105, 125, 104, 122, 1), CancellationToken.None);
            Assert.Empty(Kraken.Cancelled);

            venue.Holds = _ => 0.3m;                                    // sold by hand
            Assert.False(await manager.ArmLiveAsync(id));
            Assert.Contains("0.3 AAA", manager.RecoveryHoldOf(id));
            Assert.False(manager.IsDeploymentArmed(id));

            venue.Holds = _ => 5m;                                      // his own coins on top are no disagreement
            Assert.True(await manager.ArmLiveAsync(id));
            Assert.Null(manager.RecoveryHoldOf(id));
            await manager.ShutdownAsync();
        }

        [Fact]
        public async Task An_order_that_was_on_its_way_at_the_crash_is_found_with_its_stop()
        {
            var first = Manager();
            string id = await first.CreateDeploymentAsync(Config());
            await first.ArmLiveAsync(id);
            LiveBook? atSend = null;
            Kraken.BeforePlace = async _ => atSend = await books.GetAsync(id);
            var entry = Order(OrderSide.Buy, 2m, sl: 90m, tp: 120m);
            await Strategy.Host.SubmitOrderAsync(entry);
            await first.ShutdownAsync();
            Assert.Equal(entry.IntentId, Assert.Single(atSend!.Desk.Unknown).Request.IntentId);

            // The process died between sending and hearing back.
            await books.SaveAsync(atSend);
            Kraken.BeforePlace = null;
            Kraken.Fill("O1", 2m, 100m);
            Kraken.ByClientId[entry.IntentId] = "O1";
            Kraken.OpenLeg("O1", "C1", OrderSide.Sell, "AAAUSDT");
            venue.Holds = _ => 2m;
            var manager = Manager();
            await manager.RecoverAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal(2m, manager.LiveOf(id)!.Holdings["AAAUSDT"]);
            Assert.Equal(90m, Assert.Single(Strategy.Host.WorkingOrders).Request.StopPrice);
            Assert.Single(Kraken.Placed);
            await manager.ShutdownAsync();
        }

        [Fact]
        public async Task An_order_missing_from_the_saved_book_is_taken_from_the_table()
        {
            var first = Manager();
            string id = await first.CreateDeploymentAsync(Config());
            var flat = await books.GetAsync(id);
            await first.ArmLiveAsync(id);
            Kraken.FillMarketsAt = 100m;
            await Strategy.Host.SubmitOrderAsync(Order(OrderSide.Buy, 2m));
            await first.LiveOf(id)!.ReconcileFillsAsync(CancellationToken.None);
            await first.ShutdownAsync();
            await books.SaveAsync(flat!);                               // as if every later save had failed
            venue.Holds = _ => 2m;
            var manager = Manager();
            await manager.RecoverAsync().WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal(2m, manager.LiveOf(id)!.Holdings["AAAUSDT"]);
            Assert.Equal(9_800m, Strategy.Host.QuoteBalance);
            var order = Assert.Single(await orders.ListByDeploymentAsync(id));
            Assert.Single(await fills.ListByOrderAsync(order.Id));      // the fill was already on record
            await manager.ShutdownAsync();
        }

        [Fact]
        public async Task A_damaged_book_holds_the_deployment_and_is_left_alone()
        {
            var (first, id) = await HoldingAsync();
            await first.ShutdownAsync();
            await db.WithWriteLockAsync(async conn =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE documents SET json='{broken' WHERE collection='live-books'";
                await cmd.ExecuteNonQueryAsync();
            });
            for (int restart = 0; restart < 2; restart++)
            {
                var manager = Manager();
                await manager.RecoverAsync().WaitAsync(TimeSpan.FromSeconds(60));
                Assert.False(await manager.ArmLiveAsync(id));
                Assert.Contains("could not be read", manager.RecoveryHoldOf(id));
                await manager.ShutdownAsync();
            }
            await Assert.ThrowsAsync<InvalidDataException>(() => books.GetAsync(id));
        }

        [Fact]
        public async Task An_errored_deployment_that_still_holds_coins_gets_its_session_back()
        {
            var (first, id) = await HoldingAsync();
            Kraken.Refuse = r => r.Side == OrderSide.Sell;
            await Assert.ThrowsAsync<LiveFlattenException>(() => first.KillAsync(id));
            venue.Holds = _ => 2m;
            var manager = await RestartAsync(first);
            Assert.Equal(DeploymentStatus.Errored, await StatusAsync(id));
            Kraken.Refuse = _ => false;
            Assert.True(await manager.KillAsync(id));
            Assert.Equal(2m, Kraken.Placed[^1].Qty);
            Assert.Equal(DeploymentStatus.Stopped, await StatusAsync(id));
        }

        // ── lookups behind the firm's gate ──

        [Fact]
        public async Task Close_legs_and_unknown_orders_are_looked_up_through_the_firm_gate()
        {
            string id = Guid.NewGuid().ToString("N");
            await deployments.InsertAsync(new DeploymentRow
            {
                Id = id, StrategyClass = "x", Config = Config(), Mode = SessionMode.Live, Status = DeploymentStatus.Paused,
                CreatedUtc = DateTime.UtcNow, EquityInitial = 1m, EquityCurrent = 1m,
            });
            var gated = new FirmGatedOrderRouter(venue, () => new EmergencyControls(), _ => null);
            var desk = new LiveOrderDesk(id, gated, orders, fills, _ => { }, (_, _) => { });
            await desk.PlaceAsync(Order(OrderSide.Buy, 1m, sl: 90m), CancellationToken.None);
            Kraken.Fill("O1", 1m, 100m);
            Kraken.OpenLeg("O1", "C1", OrderSide.Sell, "AAAUSDT");
            await desk.ReconcileAsync(_ => Task.CompletedTask, CancellationToken.None);
            Assert.Equal("C1", Assert.Single(desk.WorkingOrders()).ExchangeOrderId);
            Assert.NotNull(LiveOrderDesk.HoldingsFor(gated));
        }

        [Fact]
        public void Balances_and_margin_positions_are_read_by_symbol()
        {
            var spot = KrakenCloseLegs.ParseBalances(JObject.Parse(@"{""error"":[],""result"":{""XXBT"":""0.5"",""XBT.F"":""0.25"",""SOL"":""3"",""ZUSD"":""10""}}"));
            Assert.Equal(0.75m, spot("BTCUSDT"));
            Assert.Equal(3m, spot("SOLUSD"));
            Assert.Equal(0m, spot("ETHUSDT"));
            var margin = KrakenCloseLegs.ParseMarginPositions(JObject.Parse(@"{""error"":[],""result"":{
                ""T1"":{""pair"":""XXBTZUSD"",""type"":""sell"",""vol"":""2"",""vol_closed"":""0.5""},
                ""T2"":{""pair"":""XTZUSD"",""type"":""buy"",""vol"":""7"",""vol_closed"":""0""}}}"));
            Assert.Equal(-1.5m, margin("BTCUSD"));
            Assert.Equal(7m, margin("XTZUSDT"));
            Assert.Throws<InvalidOperationException>(() => KrakenCloseLegs.ParseBalances(JObject.Parse(@"{""error"":[""EAPI:Rate limit exceeded""]}")));
        }

        // ── I0407 ──

        [Fact]
        public async Task A_live_strategy_sees_its_working_orders()
        {
            var manager = Manager();
            string id = await manager.CreateDeploymentAsync(Config());
            await manager.ArmLiveAsync(id);
            Assert.Empty(Strategy.Host.WorkingOrders);
            var limit = Order(OrderSide.Buy, 1m, OrderType.Limit, limit: 95m);
            await Strategy.Host.SubmitOrderAsync(limit);
            await Strategy.Host.SubmitOrderAsync(Order(OrderSide.Buy, 1m));
            Assert.Equal(new[] { OrderStatus.Open, OrderStatus.Pending }, Strategy.Host.WorkingOrders.Select(o => o.Status));

            await Strategy.Host.CancelOrderAsync(limit.IntentId);
            Kraken.Fill("O2", 1m, 100m);
            Assert.Equal(OrderType.Market, Assert.Single(Strategy.Host.WorkingOrders).Request.Type);
            await manager.LiveOf(id)!.ReconcileFillsAsync(CancellationToken.None);
            Assert.Empty(Strategy.Host.WorkingOrders);
            await manager.ShutdownAsync();
        }

        [Fact]
        public async Task A_paper_basket_sees_its_resting_orders()
        {
            var config = new DeploymentConfig { StrategyClass = "x", Symbol = "AAAUSDT", Interval = TimeInterval.OneDay, Mode = SessionMode.Paper };
            string id = Guid.NewGuid().ToString("N");
            await deployments.InsertAsync(new DeploymentRow
            {
                Id = id, StrategyClass = "x", Config = config, Mode = SessionMode.Paper, Status = DeploymentStatus.Running,
                CreatedUtc = DateTime.UtcNow, EquityInitial = 10_000m, EquityCurrent = 10_000m,
            });
            var probe = new SymbolProbe("AAAUSDT", "BBBUSDT");
            var session = new MultiAssetSession(id, config, probe, SessionMode.Paper, new MarketDataRouter(new CandleCacheRepository(db)), new BinanceUniverseProvider(), null,
                orders, fills, new EquityRepository(db), deployments, _ => { }, (_, _) => { }, basket: new[] { "AAAUSDT", "BBBUSDT" });
            await probe.Host.SubmitOrderAsync(Order(OrderSide.Buy, 1m, OrderType.Limit, limit: 95m));
            Assert.Equal(OrderType.Limit, Assert.Single(probe.Host.WorkingOrders).Request.Type);
            await session.DisposeAsync();
        }

        // ── I0307 ──

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task The_cap_covers_stops_and_the_whole_position(bool basket)
        {
            var manager = Manager(basket);
            string id = await manager.CreateDeploymentAsync(Config(cap: 250m));
            await manager.ArmLiveAsync(id);
            async Task<OrderStatus> Submit(OrderRequest r) => (await Strategy.Host.SubmitOrderAsync(r)).Status;

            Assert.Equal(OrderStatus.Rejected, await Submit(Order(OrderSide.Buy, 50m, OrderType.StopLoss, stop: 110m)));
            Assert.Equal(OrderStatus.Open, await Submit(Order(OrderSide.Buy, 2m)));
            // Not filled yet, so the ledger still says flat: the order counts all the same.
            Assert.Equal(OrderStatus.Rejected, await Submit(Order(OrderSide.Buy, 2m)));
            Kraken.Fill("O1", 2m, 100m);
            await manager.LiveOf(id)!.ReconcileFillsAsync(CancellationToken.None);
            Assert.Equal(OrderStatus.Rejected, await Submit(Order(OrderSide.Buy, 1m)));
            Assert.Equal(OrderStatus.Open, await Submit(Order(OrderSide.Sell, 2m, OrderType.StopLoss, stop: 90m)));   // protective
            Assert.Equal(OrderStatus.Open, await Submit(Order(OrderSide.Sell, 2m)));                                 // the exit, with the stop resting
            Assert.Equal(OrderStatus.Rejected, await Submit(Order(OrderSide.Sell, 3m)));                             // would open a short over the cap
            Assert.Contains((await orders.ListByDeploymentAsync(id)), o => o.Error?.Contains("Blocked by RiskGate") == true);
            await manager.ShutdownAsync();
        }

        [Fact]
        public async Task An_order_that_cannot_be_priced_is_not_sent()
        {
            string id = Guid.NewGuid().ToString("N");
            await deployments.InsertAsync(new DeploymentRow
            {
                Id = id, StrategyClass = "x", Config = Config(), Mode = SessionMode.Live, Status = DeploymentStatus.Paused,
                CreatedUtc = DateTime.UtcNow, EquityInitial = 1m, EquityCurrent = 1m,
            });
            var probe = new SymbolProbe("AAAUSDT");
            var session = new LiveSession(id, Config(), probe, new MarketDataRouter(new CandleCacheRepository(db)), venue, orders, fills, new EquityRepository(db),
                deployments, _ => { }, (_, _) => { }) { PriceSource = (_, _) => Task.FromResult(0m) };
            session.Arm();
            var placed = await probe.Host.SubmitOrderAsync(Order(OrderSide.Buy, 1m));
            Assert.Contains("No price", placed.Error);
            session.PriceSource = (_, _) => Task.FromResult(100m);
            Assert.Equal(OrderStatus.Open, (await probe.Host.SubmitOrderAsync(Order(OrderSide.Buy, 1m))).Status);
        }
    }
}
