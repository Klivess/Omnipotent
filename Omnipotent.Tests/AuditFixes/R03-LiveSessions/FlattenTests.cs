using System.Reflection;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Tests.AuditFixes.P020OmniTrader;

namespace Omnipotent.Tests.AuditFixes.R03LiveSessions
{
    /// <summary>What a pause, a stop and a daily-loss trip do when closing does not go to plan.</summary>
    public partial class LiveBookTests
    {
        private List<OrderRequest> Sells => Kraken.Placed.Where(r => r.Side == OrderSide.Sell && r.Type == OrderType.Market).ToList();
        private OrderRequest? RestingStop => Strategy.Host.WorkingOrders.SingleOrDefault(o => o.Request.Type == OrderType.StopLoss)?.Request;
        private async Task<string?> ErrorAsync(string id) => (await deployments.GetAsync(id))!.Error;

        /// <summary>What the session does on its next bar (single) or step (basket).</summary>
        private async Task NextPassAsync(SessionManager manager, string id)
        {
            if (manager.TryGetMulti(id, out var multi)) { await multi!.TendLiveAsync(CancellationToken.None); return; }
            manager.TryGetLive(id, out var single);
            day = day.AddDays(1);
            await single!.OnBarAsync(new OHLCCandle(day, 100, 101, 99, 100, 1), CancellationToken.None);
        }

        private DateTime day = CandleClock.LastClosedOpen(DateTime.UtcNow, TimeInterval.OneDay);

        // ── a closing order that may already have executed ──

        [Fact]
        public async Task A_close_whose_fill_cannot_be_read_is_not_sent_again()
        {
            var (manager, id) = await HoldingAsync();
            Kraken.BeforePlace = r =>
            {
                if (r.Side == OrderSide.Sell) { Kraken.LargestQuery = 0; Kraken.RefuseCancel = true; }   // rate-limited from here on
                return Task.CompletedTask;
            };
            var first = await Assert.ThrowsAsync<LiveFlattenException>(() => manager.KillAsync(id));
            Assert.Contains("keepposition=true", first.Message);
            Assert.Single(Sells);

            var second = await Assert.ThrowsAsync<LiveFlattenException>(() => manager.KillAsync(id));
            Assert.Contains("still open at the venue", second.Message);
            Assert.Single(Sells);
            Assert.NotNull(manager.LiveOf(id));

            Kraken.LargestQuery = 50;
            Assert.True(await manager.KillAsync(id));
            Assert.Single(Sells);
            Assert.Equal(DeploymentStatus.Stopped, await StatusAsync(id));
        }

        // ── margin ──

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_margin_position_closed_elsewhere_is_written_off_and_nothing_is_sent(bool basket)
        {
            var (manager, id) = await HoldingAsync(basket, leverage: 2m);
            venue.Holds = _ => 0m;
            Assert.True(await manager.KillAsync(id));
            Assert.Empty(Sells);
            Assert.Contains("C1", Kraken.Cancelled);
            Assert.Contains(errors, e => e.Contains("written off"));
            Assert.Equal(DeploymentStatus.Stopped, await StatusAsync(id));
        }

        [Fact]
        public async Task A_margin_close_is_no_larger_than_what_is_open_and_only_reduces()
        {
            var (manager, id) = await HoldingAsync(leverage: 2m);
            venue.Holds = _ => 0.5m;
            Assert.True(await manager.KillAsync(id));
            var close = Assert.Single(Sells);
            Assert.Equal((0.5m, 2m, true), (close.Qty, close.Leverage, close.ReduceOnly));

            (manager, id) = await HoldingAgainAsync(leverage: 2m);
            venue.Holds = null;                                         // cannot be read
            Assert.True(await manager.KillAsync(id));
            Assert.Equal((2m, true), (Sells[^1].Qty, Sells[^1].ReduceOnly));
        }

        private async Task<(SessionManager, string)> HoldingAgainAsync(decimal leverage)
        {
            var manager = Manager();
            string id = await manager.CreateDeploymentAsync(Config(leverage: leverage));
            Assert.True(await manager.ArmLiveAsync(id));
            await Strategy.Host.SubmitOrderAsync(Order(OrderSide.Buy, 2m));
            await manager.LiveOf(id)!.ReconcileFillsAsync(CancellationToken.None);
            return (manager, id);
        }

        [Theory]
        [InlineData(2, true, true)]
        [InlineData(2, false, false)]
        [InlineData(1, true, false)]
        public async Task Kraken_is_told_a_margin_close_only_reduces(int leverage, bool reduceOnly, bool sent)
        {
            string body = "";
            var nonces = new KrakenNonceStore(db);
            await nonces.InitialiseAsync();
            var router = new KrakenOrderRouter("k", Convert.ToBase64String(new byte[64]), nonces, new StubHandler((_, b) =>
            {
                body = b;
                return new HttpResponseMessage { Content = new StringContent(@"{""error"":[],""result"":{""txid"":[""O1""]}}") };
            }));
            await router.PlaceOrderAsync("d", new OrderRequest
            {
                IntentId = "x", Side = OrderSide.Sell, Type = OrderType.Market, Symbol = "BTCUSD", Qty = 1m, Leverage = leverage, ReduceOnly = reduceOnly,
            });
            Assert.Equal(sent, body.Contains("reduce_only=true"));
        }

        // ── orders on their way out ──

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_stop_waits_for_an_order_on_its_way_and_closes_what_it_bought(bool basket)
        {
            var manager = Manager(basket);
            string id = await manager.CreateDeploymentAsync(Config());
            await manager.ArmLiveAsync(id);
            Kraken.FillMarketsAt = 100m;
            var answer = new TaskCompletionSource();
            Kraken.BeforePlace = r => r.Side == OrderSide.Buy ? answer.Task : Task.CompletedTask;
            var buy = Strategy.Host.SubmitOrderAsync(Order(OrderSide.Buy, 2m));
            while (!manager.LiveOf(id)!.HasOpenOrders) await Task.Delay(10);

            var kill = manager.KillAsync(id);
            await Task.Delay(300);
            Assert.False(kill.IsCompleted);
            answer.SetResult();
            Assert.Equal(OrderStatus.Open, (await buy).Status);
            Assert.True(await kill);
            Assert.Equal(2m, Assert.Single(Sells).Qty);
            Assert.Null(await ErrorAsync(id));
        }

        [Fact]
        public async Task An_order_still_unanswered_fails_the_flatten()
        {
            string id = await RowAsync();
            var desk = new LiveOrderDesk(id, venue, orders, fills, _ => { }, (_, _) => { }) { AnswerWait = TimeSpan.FromMilliseconds(100) };
            var answer = new TaskCompletionSource();
            Kraken.BeforePlace = _ => answer.Task;
            var buy = desk.PlaceAsync(Order(OrderSide.Buy, 1m), CancellationToken.None);
            while (!desk.HasWork) await Task.Delay(10);
            var ex = await Assert.ThrowsAsync<LiveFlattenException>(() => desk.FlattenAsync(() => new Dictionary<string, decimal>(), r => r, _ => Task.CompletedTask, CancellationToken.None));
            Assert.Contains("unknown", ex.Message);
            answer.SetResult();
            await buy;
        }

        [Fact]
        public async Task An_order_still_being_checked_when_the_deployment_is_disarmed_is_not_sent()
        {
            string id = await RowAsync();
            var probe = new SymbolProbe("AAAUSDT");
            LiveSession session = null!;
            session = new LiveSession(id, Config(), probe, new MarketDataRouter(new CandleCacheRepository(db)), venue, orders, fills, new EquityRepository(db),
                deployments, _ => { }, (_, _) => { }) { PriceSource = (_, _) => { session.Disarm(); return Task.FromResult(100m); } };
            session.Arm();
            var placed = await probe.Host.SubmitOrderAsync(Order(OrderSide.Buy, 1m));
            Assert.Equal(OrderStatus.Rejected, placed.Status);
            Assert.Contains("disarmed", placed.Error);
            Assert.Empty(Kraken.Placed);
        }

        private async Task<string> RowAsync()
        {
            string id = Guid.NewGuid().ToString("N");
            await deployments.InsertAsync(new DeploymentRow
            {
                Id = id, StrategyClass = "x", Config = Config(), Mode = SessionMode.Live, Status = DeploymentStatus.Paused,
                CreatedUtc = DateTime.UtcNow, EquityInitial = 1m, EquityCurrent = 1m,
            });
            return id;
        }

        // ── stops ──

        [Fact]
        public async Task A_stop_order_that_was_not_found_fails_every_try_until_it_is()
        {
            var manager = Manager();
            string id = await manager.CreateDeploymentAsync(Config());
            await manager.ArmLiveAsync(id);
            Kraken.FillMarketsAt = 100m;
            venue.LegLookupDown = true;
            await Strategy.Host.SubmitOrderAsync(Order(OrderSide.Buy, 2m, sl: 90m));
            Kraken.OpenLeg("O1", "C1", OrderSide.Sell, "AAAUSDT");
            for (int i = 0; i < 2; i++)
            {
                var ex = await Assert.ThrowsAsync<LiveFlattenException>(() => manager.PauseAsync(id));
                Assert.Contains("may still rest at the venue", ex.Message);
                Assert.Equal(DeploymentStatus.Errored, await StatusAsync(id));
                Assert.Single(Sells);
            }
            venue.LegLookupDown = false;
            Assert.True(await manager.PauseAsync(id));
            Assert.Equal(new[] { "C1" }, Kraken.Cancelled);
            Assert.False(manager.LiveOf(id)!.HasOpenOrders);
            Assert.Single(Sells);
            await manager.ShutdownAsync();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_refused_close_puts_the_stop_back(bool basket)
        {
            var (manager, id) = await HoldingAsync(basket);
            venue.Holds = _ => 2m;
            Kraken.Refuse = r => r.Side == OrderSide.Sell && r.Type == OrderType.Market;
            await Assert.ThrowsAsync<LiveFlattenException>(() => manager.PauseAsync(id));
            Assert.Equal((2m, 90m), (RestingStop!.Qty, RestingStop.StopPrice));
            Assert.Equal(120m, Assert.Single((await books.GetAsync(id))!.Desk.Brackets).TakeProfit);

            // The next pass leaves it alone, and a later pause takes it off again.
            await NextPassAsync(manager, id);
            Assert.Single(Kraken.Placed, r => r.Type == OrderType.StopLoss);
            Kraken.Refuse = _ => false;
            Assert.True(await manager.PauseAsync(id));
            Assert.Null(RestingStop);
            Assert.False(manager.LiveOf(id)!.HasOpenOrders);
            await manager.ShutdownAsync();
        }

        // ── a closing order that ends short ──

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_pause_whose_close_ends_part_filled_is_an_error(bool basket)
        {
            var (manager, id) = await HoldingAsync(basket);
            Kraken.FillShare = 0.25m;
            var ex = await Assert.ThrowsAsync<LiveFlattenException>(() => manager.PauseAsync(id));
            Assert.Contains("still held", ex.Message);
            Assert.Equal(DeploymentStatus.Errored, await StatusAsync(id));
            Assert.Equal(1.5m, RestingStop!.Qty);
            await manager.ShutdownAsync();
        }

        [Theory]
        [InlineData(false, 0)]
        [InlineData(false, 2)]
        [InlineData(true, 0)]
        [InlineData(true, 2)]
        public async Task A_close_still_working_after_a_pause_is_watched(bool basket, int filled)
        {
            var (manager, id) = await HoldingAsync(basket);
            venue.Holds = _ => 2m;
            Kraken.FillMarketsAt = null;
            Assert.True(await manager.PauseAsync(id));
            Assert.Equal(DeploymentStatus.Paused, await StatusAsync(id));
            await NextPassAsync(manager, id);
            Assert.Equal(DeploymentStatus.Paused, await StatusAsync(id));
            Assert.Null(RestingStop);                                   // not while the close may still sell
            Assert.False(await manager.ArmLiveAsync(id));
            Assert.Contains("still working", manager.RecoveryHoldOf(id));

            Kraken.Fill("O2", filled, 100m);
            await NextPassAsync(manager, id);
            Assert.Equal(filled == 2 ? DeploymentStatus.Paused : DeploymentStatus.Errored, await StatusAsync(id));
            if (filled == 0) Assert.Contains("still held", await ErrorAsync(id));
            await NextPassAsync(manager, id);
            Assert.Equal(filled == 0 ? 2m : null, RestingStop?.Qty);
            Assert.Single(Sells);
            await manager.ShutdownAsync();
        }

        [Fact]
        public async Task A_bar_during_a_pause_does_not_drop_the_stop()
        {
            var (manager, id) = await HoldingAsync(basket: true);
            Kraken.FillMarketsAt = null;
            var pause = manager.PauseAsync(id);
            while (Sells.Count == 0) await Task.Delay(10);
            await NextPassAsync(manager, id);                           // while the pause waits for the fill
            Assert.False(pause.IsCompleted);
            Assert.True(await pause);
            Kraken.Fill("O2", 0m, 0m);
            await NextPassAsync(manager, id);
            Assert.Equal(2m, RestingStop?.Qty);
            await manager.ShutdownAsync();
        }

        [Fact]
        public async Task A_restart_goes_on_watching_a_close()
        {
            var (first, id) = await HoldingAsync();
            Kraken.FillMarketsAt = null;
            venue.Holds = _ => 2m;
            Assert.True(await first.PauseAsync(id));
            var manager = await RestartAsync(first);
            Assert.Equal(DeploymentStatus.Paused, await StatusAsync(id));
            Kraken.Fill("O2", 0m, 0m);
            await NextPassAsync(manager, id);
            Assert.Equal(DeploymentStatus.Errored, await StatusAsync(id));
            await manager.ShutdownAsync();
        }

        [Theory]
        [InlineData(false, 1, DeploymentStatus.Paused)]
        [InlineData(true, 1, DeploymentStatus.Paused)]
        [InlineData(false, 0, DeploymentStatus.Errored)]
        [InlineData(true, 0, DeploymentStatus.Errored)]
        public async Task A_tripped_deployment_reads_paused_only_once_it_is_flat(bool basket, int share, DeploymentStatus expected)
        {
            var (manager, id) = await HoldingAsync(basket);
            object session = manager.LiveOf(id)!;
            var gate = session is LiveSession single ? single.Risk
                : (RiskGate)typeof(MultiAssetSession).GetField("risk", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(session)!;
            gate.Trip("daily loss");
            Kraken.FillShare = share;
            await NextPassAsync(manager, id);
            Assert.False(manager.IsDeploymentArmed(id));
            Assert.Equal(expected, await StatusAsync(id));
            Assert.Equal(share == 0, RestingStop != null);
            await manager.ShutdownAsync();
        }

        // ── arming against a pause or stop ──

        [Theory]
        [InlineData("pause")]
        [InlineData("disarm")]
        [InlineData("kill")]
        public async Task A_pause_or_stop_pressed_while_arming_is_checked_wins(string pressed)
        {
            var (manager, id) = await HoldingAsync();
            Assert.True(await manager.PauseAsync(id, closePositions: false));
            venue.Holds = _ => 2m;
            venue.BeforeRead = async () =>
            {
                venue.BeforeRead = null;
                Assert.True(pressed == "kill" ? await manager.KillAsync(id) : await manager.PauseAsync(id, closePositions: pressed == "pause"));
            };
            Assert.False(await manager.ArmLiveAsync(id));
            Assert.False(manager.IsDeploymentArmed(id));
            Assert.Equal(pressed == "kill" ? DeploymentStatus.Stopped : DeploymentStatus.Paused, await StatusAsync(id));
            if (pressed != "kill") Assert.True(await manager.ArmLiveAsync(id));
            await manager.ShutdownAsync();
        }

        // ── too small to close ──

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_rest_below_the_minimum_order_size_does_not_block_a_pause_or_stop(bool basket)
        {
            Kraken.RefuseWith = r => r.Side == OrderSide.Sell ? "EOrder:Order minimum not met" : null;
            venue.Holds = _ => 2m;
            var (manager, id) = await HoldingAsync(basket);
            Assert.True(await manager.PauseAsync(id));
            Assert.Equal(DeploymentStatus.Paused, await StatusAsync(id));
            Assert.Empty(manager.LiveOf(id)!.Holdings);
            Assert.False(manager.LiveOf(id)!.HasOpenOrders);
            Assert.Contains(errors, e => e.Contains("below Kraken's minimum order size"));
            await manager.ShutdownAsync();
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_stop_records_the_rest_it_could_not_close(bool basket)
        {
            Kraken.RefuseWith = r => r.Side == OrderSide.Sell ? "EGeneral:Invalid arguments:volume minimum not met" : null;
            var (manager, id) = await HoldingAsync(basket);
            Assert.True(await manager.KillAsync(id));
            Assert.Equal(DeploymentStatus.Stopped, await StatusAsync(id));
            Assert.Contains("2 AAAUSDT left on Kraken", await ErrorAsync(id));
        }

        [Fact]
        public async Task A_position_sold_by_hand_down_to_dust_can_be_stopped()
        {
            Kraken.RefuseWith = r => r.Side != OrderSide.Sell ? null : r.Qty > 0.0001m ? "EOrder:Insufficient funds" : "EOrder:Order minimum not met";
            venue.Holds = _ => 0.0001m;
            var (manager, id) = await HoldingAsync();
            Assert.True(await manager.DeleteAsync(id));
            Assert.Equal(new[] { 2m, 0.0001m }, Sells.Select(s => s.Qty));
            Assert.Contains(errors, e => e.Contains("written off"));
            Assert.Null(await deployments.GetAsync(id));
        }
    }
}
