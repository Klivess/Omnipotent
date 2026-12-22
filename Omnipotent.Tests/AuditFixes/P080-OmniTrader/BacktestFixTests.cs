using Newtonsoft.Json;
using Omnipotent.Services.OmniTrader.Backtesting;
using Omnipotent.Services.OmniTrader.Backtesting.Studies;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Strategy;

namespace Omnipotent.Tests.AuditFixes.P080OmniTrader
{
    public class BacktestFixTests
    {
        private static readonly DateTime T0 = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>Sends one signed market order per bar.</summary>
        private sealed class Scripted : TradingStrategy
        {
            private readonly decimal[] orders;
            private int bar;
            public Scripted(params decimal[] orders) { this.orders = orders; }
            public override async Task OnUniverseBar(PortfolioBar b, CancellationToken ct)
            {
                decimal qty = bar < orders.Length ? orders[bar] : 0m;
                bar++;
                if (qty == 0m) return;
                await SubmitOrder(new OrderRequest
                {
                    IntentId = Guid.NewGuid().ToString("N"), Side = qty > 0 ? OrderSide.Buy : OrderSide.Sell,
                    Type = OrderType.Market, Symbol = "AAA", Qty = Math.Abs(qty),
                }, ct);
            }
        }

        private static Task<BacktestResult> RunAsync(decimal[] prices, decimal[] orders, decimal fee = 0m, decimal leverage = 1m)
        {
            var bars = prices.Select((p, i) => new OHLCCandle(T0.AddDays(i), p, p, p, p, 1_000m)).ToList();
            var input = new PortfolioInput { Candles = new Dictionary<string, IReadOnlyList<OHLCCandle>> { ["AAA"] = bars }, RegimeSymbol = "AAA" };
            var cfg = new BacktestConfig
            {
                StrategyClass = "scripted", Coin = "AAA", Currency = "", Interval = TimeInterval.OneDay, CandleCount = bars.Count,
                FeeFraction = fee, SlippageFraction = 0m,
                Margin = new MarginSettings { Leverage = leverage, OpeningFeeFraction = 0m, BorrowAnnualRate = 0m },
            };
            return new BacktestSession(new Scripted(orders), input, cfg).RunPortfolioAsync();
        }

        [Fact]
        public async Task Scaling_out_books_each_part_at_its_own_price()
        {
            var r = await RunAsync(new[] { 100m, 120m, 90m, 90m }, new[] { 10m, -5m, -5m });

            Assert.Equal(new[] { 100m, -50m }, r.Trades.Select(t => t.RealizedPnL));
            Assert.Equal(new[] { 5m, 5m }, r.Trades.Select(t => t.Qty));
            Assert.Equal(r.TotalPnL, r.Trades.Sum(t => t.RealizedPnL));
            Assert.Equal(1, r.WinningTrades);
            Assert.Equal(1, r.LosingTrades);
        }

        [Theory]
        [InlineData(1, 10, -4, 6, -7, -5)]        // out, in, out, flat
        [InlineData(3, -10, 4, -6, 7, 5)]         // the same short
        [InlineData(3, 10, -4, -12, 3, 3)]        // out, then through zero into a short scaled out of
        public async Task Trades_add_up_to_the_equity_change_with_fees(int leverage, int a, int b, int c, int d, int e)
        {
            var r = await RunAsync(new[] { 100m, 120m, 90m, 110m, 95m, 95m }, new decimal[] { a, b, c, d, e }, fee: 0.001m, leverage: leverage);

            Assert.True(r.TotalFeesPaid > 0m);
            Assert.Equal(0m, r.Trades.Sum(t => t.Fees) - r.TotalFeesPaid, 10);
            Assert.Equal(0m, r.Trades.Sum(t => t.RealizedPnL) - r.TotalPnL, 10);
        }

        [Fact]
        public async Task Overlapping_parts_count_once_towards_exposure()
        {
            // Held from the first bar to the third of five: half of the run.
            var r = await RunAsync(new[] { 100m, 100m, 100m, 100m, 100m }, new[] { 10m, -5m, -5m });
            Assert.Equal(2, r.Trades.Count);
            Assert.Equal(50m, r.ExposurePercent);
            Assert.Equal(50, r.Analysis!.ExposurePct, 6);
        }

        [Fact]
        public void A_short_profitable_run_serialises()
        {
            var r = new BacktestResult { InitialEquity = 10_000m, FinalEquity = 10_700m, Duration = TimeSpan.FromMinutes(499), MaxDrawdownPercent = 0.0000000001m };
            var json = JsonConvert.SerializeObject(r);
            Assert.Contains("AnnualizedReturnPercent", json);
            Assert.Equal((decimal)BacktestResult.MaxAnnualizedPercent, r.AnnualizedReturnPercent);

            var shorter = new BacktestResult { InitialEquity = 1m, FinalEquity = 50m, Duration = TimeSpan.FromSeconds(1) };
            Assert.Equal((decimal)BacktestResult.MaxAnnualizedPercent, shorter.AnnualizedReturnPercent);

            var year = new BacktestResult { InitialEquity = 100m, FinalEquity = 110m, Duration = TimeSpan.FromDays(365) };
            Assert.Equal(10m, year.AnnualizedReturnPercent, 6);
        }

        [Fact]
        public void The_momentum_runner_changes_only_the_margin()
        {
            var margin = new MarginSettings { Leverage = 3m };
            var c = new BacktestConfig
            {
                StrategyClass = "m", Coin = "BTCUSDT", Currency = "USD", Interval = TimeInterval.OneWeek, CandleCount = 77,
                FromUtc = T0, ToUtc = T0.AddDays(9), InitialQuoteBalance = 5m, InitialBaseBalance = 6m, FeeFraction = 0.7m, SlippageFraction = 0.8m,
                Momentum = new(), Validation = new(), Parameters = new() { ["a"] = 1 }, Execution = ExecutionTiming.NextOpen,
                Benchmark = "SPY", Label = "l", Origin = "lab", StudyId = "s",
            };
            var copy = MomentumBacktestRunner.WithMargin(c, margin);

            Assert.Same(margin, copy.Margin);
            // Every other property, so one added later cannot be left out unnoticed.
            foreach (var p in typeof(BacktestConfig).GetProperties().Where(p => p.Name != nameof(BacktestConfig.Margin)))
                Assert.True(Equals(p.GetValue(c), p.GetValue(copy)), p.Name + " was dropped");
        }

        private static StudyRequest Sweep(int axes, int values) => new()
        {
            Base = new BacktestConfig { StrategyClass = "x", Coin = "X", Currency = "", Interval = TimeInterval.OneDay, CandleCount = 10 },
            Params = Enumerable.Range(0, axes).Select(i => new SweepParam { Name = "p" + i, Values = Enumerable.Range(0, values).Select(v => (double)v).ToList() }).ToList(),
            MaxRuns = 50,
        };

        [Theory]
        [InlineData(16, 16)]        // 2^64 wraps to zero
        [InlineData(13, 32)]        // 2^65 wraps to zero
        [InlineData(9, 128)]        // values are cut to 50 an axis
        public void A_huge_grid_is_sampled_not_built(int axes, int values)
        {
            var combos = StudyRunner.Combinations(Sweep(axes, values));
            Assert.Equal(50, combos.Count);
            Assert.All(combos, c => Assert.Equal(axes, c.Count));
        }

        [Fact]
        public void A_sweep_has_a_parameter_limit()
        {
            Assert.Throws<ArgumentException>(() => StudyRunner.Combinations(Sweep(StudyRunner.MaxSweepParams + 1, 2)));
            Assert.Equal(27, StudyRunner.Combinations(Sweep(3, 3)).Count);
        }
    }
}
