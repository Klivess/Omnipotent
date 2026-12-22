using Microsoft.Data.Sqlite;
using Omnipotent.Services.KliveAPI.Caching;
using Omnipotent.Services.OmniTrader.Api;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Screening;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Services.OmniTrader.Strategy;
using Omnipotent.Services.OmniTrader.Strategy.Params;
using Omnipotent.Services.OmniTrader.Technicals;
using Omnipotent.Tests.OmniTrader;
using System.Collections.Concurrent;
using System.Reflection;

namespace Omnipotent.Tests.AuditFixes.P080OmniTrader
{
    public class RouteFixTests
    {
        private static readonly DateTime Now = new(2026, 12, 1, 18, 0, 0, DateTimeKind.Utc);

        private static BarSeries Closes(params double[] closes) => BarSeries.From(closes
            .Select((c, i) => new OHLCCandle(new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(i), (decimal)c, (decimal)c, (decimal)c, (decimal)c, 1)).ToList(), 365);

        [Fact]
        public void One_day_return_is_measured_from_the_previous_close()
        {
            var bars = Closes(50, 80, 100);
            Assert.Equal(10, TerminalRoutes.TrailingReturns(bars, 110)["1D"]!.Value, 6);            // live price: the newest closed bar
            Assert.Equal(25, TerminalRoutes.TrailingReturns(bars, null)["1D"]!.Value, 6);           // no quote: the last bar's own move
            Assert.Equal(25, TerminalRoutes.TrailingReturns(bars, 100, 80)["1D"]!.Value, 6);        // equity after its session closed
        }

        [Fact]
        public void A_chart_range_is_cut_to_the_bar_cap()
        {
            var (from, to) = TerminalRoutes.ChartRange(new DateTime(2017, 1, 1), null, TimeInterval.OneMinute, Now);
            Assert.Equal(Now, to);
            Assert.Equal(TerminalRoutes.MaxChartBars, (to - from).TotalMinutes);

            // A far-off end must not move the start past the data.
            (from, to) = TerminalRoutes.ChartRange(Now.AddDays(-2), DateTime.MaxValue, TimeInterval.OneMinute, Now);
            Assert.Equal((Now.AddDays(-2), Now), (from, to));

            var asked = (new DateTime(2017, 1, 1), new DateTime(2020, 1, 1));
            Assert.Equal(asked, TerminalRoutes.ChartRange(asked.Item1, asked.Item2, TimeInterval.OneDay, Now));
            Assert.Equal(DateTime.MinValue, TerminalRoutes.ChartRange(DateTime.MinValue, null, TimeInterval.OneMonth, Now.AddYears(-1000)).From);
        }

        [Fact]
        public void A_screen_lists_a_bounded_number_of_symbols()
        {
            ScreenDefinition Def(int n) => ScreenerEngine.Normalise(new ScreenDefinition { Universe = "", Symbols = Enumerable.Range(0, n).Select(i => "S" + i).ToList() });
            Assert.Empty(TerminalRoutes.ScreenErrors(Def(TerminalRoutes.MaxScreenSymbols)));
            Assert.Single(TerminalRoutes.ScreenErrors(Def(TerminalRoutes.MaxScreenSymbols + 1)));
        }

        [Theory]
        [InlineData(null, true, null)]
        [InlineData("", true, null)]
        [InlineData("succeeded", true, "Succeeded")]
        [InlineData("foo", false, null)]
        [InlineData("99", false, null)]
        public void An_unknown_status_filter_is_refused(string? raw, bool ok, string? expected)
        {
            Assert.Equal(ok, TerminalRoutes.TryParseStatus(raw, out var status));
            Assert.Equal(expected, status?.ToString());
        }

        private sealed class RecordingRouter : IOrderRouter
        {
            public ConcurrentQueue<OrderRequest> Placed { get; } = new();
            public Task<OrderIntent> PlaceOrderAsync(string deploymentId, OrderRequest request, CancellationToken ct = default)
            {
                Placed.Enqueue(request);
                return Task.FromResult(new OrderIntent
                {
                    Id = Guid.NewGuid().ToString("N"), IntentId = request.IntentId, DeploymentId = deploymentId, Request = request,
                    Status = OrderStatus.Open, PlacedUtc = DateTime.UtcNow, ExchangeOrderId = "O" + Placed.Count,   // no id would mean the outcome is unknown
                });
            }
            public Task CancelOrderAsync(OrderIntent intent, CancellationToken ct = default) => Task.CompletedTask;
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Pausing_sells_the_position_only_for_a_caller_who_may_place_orders(bool mayClose)
        {
            string path = Path.Combine(Path.GetTempPath(), $"ot-p080-{Guid.NewGuid():N}.db");
            using var db = new OmniTraderDb(path);
            await db.InitialiseAsync();
            var deployments = new DeploymentRepository(db);
            var cache = new CandleCacheRepository(db);
            var interval = TimeInterval.OneDay;
            var last = CandleClock.LastClosedOpen(DateTime.UtcNow, interval);
            await cache.UpsertManyAsync("AAAUSDT", interval, Enumerable.Range(0, 900).Select(i => new OHLCCandle(last.AddDays(i - 899), 100, 101, 99, 100, 1)).ToList());

            var registry = new StrategyRegistry();
            registry.RegisterDynamic(new StrategyDescriptor
            {
                Name = "p080", Description = "", ClassName = "test:p080", Type = typeof(TestBuyOnceStrategy), RequiresUniverse = false,
                Parameters = StrategyParams.For(typeof(TestBuyOnceStrategy)), Source = "script", Factory = () => new TestBuyOnceStrategy(),
            });
            var exchange = new RecordingRouter();
            var manager = new SessionManager(new MarketDataRouter(cache), registry, deployments, new OrderRepository(db), new FillRepository(db),
                new EquityRepository(db), () => exchange, _ => { }, (_, _) => { });
            string id = await manager.CreateDeploymentAsync(new DeploymentConfig { StrategyClass = "test:p080", Symbol = "AAAUSDT", Interval = interval, Mode = SessionMode.Live });
            try
            {
                Assert.True(await manager.ArmLiveAsync(id));
                Assert.True(manager.TryGetLive(id, out var session));
                var ledger = (LiveLedger)typeof(LiveSession).GetField("ledger", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(session)!;
                ledger.ApplyFill(OrderSide.Buy, 2m, 100m, 0m, "AAAUSDT", DateTime.UtcNow);

                var (ok, kept) = await OmniTraderRoutes.PauseAsync(manager, deployments, id, mayClose);

                Assert.True(ok);
                Assert.Equal(!mayClose, kept);
                Assert.False(manager.IsDeploymentArmed(id));
                Assert.Equal(DeploymentStatus.Paused, (await deployments.GetAsync(id))!.Status);
                if (mayClose) Assert.Equal((OrderSide.Sell, 2m), (Assert.Single(exchange.Placed).Side, exchange.Placed.First().Qty));
                else Assert.Empty(exchange.Placed);
            }
            finally
            {
                await manager.ShutdownAsync();
                SqliteConnection.ClearAllPools();
                try { File.Delete(path); } catch { }
            }
        }

        /// <summary>/portfolio/equity reads its series this way; a read the response cache misses would be served stale.</summary>
        [Fact]
        public async Task Parallel_equity_reads_stay_tracked_by_the_response_cache()
        {
            string path = Path.Combine(Path.GetTempPath(), $"ot-p080-{Guid.NewGuid():N}.db");
            using var db = new OmniTraderDb(path);
            await db.InitialiseAsync();
            var equity = new EquityRepository(db);
            var scope = CacheDeps.OpenScope();
            await Parallel.ForEachAsync(Enumerable.Range(0, 20), new ParallelOptions { MaxDegreeOfParallelism = 4 },
                async (i, ct) => await equity.GetSeriesAsync("d" + i, ct: ct, maxPoints: 1500));
            CacheDeps.Seal(scope);
            Assert.Equal(20, scope.ReadCount);
        }

        [Fact]
        public async Task Pausing_an_unknown_deployment_is_not_found()
        {
            string path = Path.Combine(Path.GetTempPath(), $"ot-p080-{Guid.NewGuid():N}.db");
            using var db = new OmniTraderDb(path);
            await db.InitialiseAsync();
            var deployments = new DeploymentRepository(db);
            var manager = new SessionManager(new MarketDataRouter(new CandleCacheRepository(db)), new StrategyRegistry(), deployments, new OrderRepository(db),
                new FillRepository(db), new EquityRepository(db), () => null, _ => { }, (_, _) => { });
            Assert.Equal((false, false), await OmniTraderRoutes.PauseAsync(manager, deployments, "nope", false));
        }
    }
}
