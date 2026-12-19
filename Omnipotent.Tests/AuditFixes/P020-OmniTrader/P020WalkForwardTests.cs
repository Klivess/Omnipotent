using Omnipotent.Services.OmniTrader.Backtesting;
using Omnipotent.Services.OmniTrader.Backtesting.Validation;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Strategy.Momentum;
using Omnipotent.Services.OmniTrader.Strategy.Strategies;

namespace Omnipotent.Tests.AuditFixes.P020OmniTrader
{
    public class WalkForwardBoundsTests
    {
        private static readonly DateTime T0 = new(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static List<OHLCCandle> Coin(int seed, decimal drift, int days)
        {
            var rng = new Random(seed);
            var list = new List<OHLCCandle>(days);
            decimal p = 100m;
            for (int i = 0; i < days; i++)
            {
                list.Add(new OHLCCandle(T0.AddDays(i), p, p, p, p, 50_000_000m));
                p *= (1m + drift + (decimal)((rng.NextDouble() - 0.5) * 0.04));
                if (p < 1m) p = 1m;
            }
            return list;
        }

        private static (PortfolioInput Input, List<MomentumConfig> Grid, Func<MomentumConfig, PortfolioInput, BacktestSession> Factory) Setup(int days)
        {
            var candles = new Dictionary<string, IReadOnlyList<OHLCCandle>> { ["BTCUSDT"] = Coin(1, 0.003m, days) };
            for (int i = 0; i < 12; i++) candles[$"C{i}USDT"] = Coin(10 + i, i % 2 == 0 ? 0.004m : -0.002m, days);
            var caps = candles.ToDictionary(kv => kv.Key,
                kv => (IReadOnlyList<MarketCapPoint>)kv.Value.Select(c => new MarketCapPoint(c.Timestamp, c.Close * 1_000_000m)).ToList());
            var input = new PortfolioInput { Candles = candles, MarketCaps = caps, RegimeSymbol = "BTCUSDT" };
            var baseline = new MomentumConfig
            {
                MinUniverseSize = 5, TopFraction = 0.30, BottomFraction = 0.0, LookbackDays = 20, VolLookbackDays = 20, SkipDays = 1,
                RebalanceDays = 7, RegimeMaDays = 50, TargetPortfolioVol = 0.5, MaxGrossLeverage = 1.0, MaxWeightPerAsset = 0.30,
                LiquidityFloorUsd = 0, ParticipationCap = 0, UniverseCap = 100,
            };
            var cfg = new BacktestConfig
            {
                StrategyClass = "CrossSectionalMomentumStrategy", Coin = "BTC", Currency = "USD",
                Interval = TimeInterval.OneDay, CandleCount = days, FeeFraction = 0.0005m, SlippageFraction = 0.0005m,
            };
            BacktestSession Factory(MomentumConfig p, PortfolioInput slice)
                => new(new CrossSectionalMomentumStrategy { RegimeSymbol = "BTCUSDT", Config = p }, slice, cfg);
            return (input, WalkForward.DefaultGrid(baseline).Take(2).ToList(), Factory);
        }

        [Fact]
        public async Task ZeroOosWindow_StillAdvancesAndFinishes()
        {
            var (input, grid, factory) = Setup(160);
            var res = await WalkForward.RunAsync(input, grid, factory, 10_000m, inSampleDays: 100, oosDays: 0, warmupDays: 50)
                .WaitAsync(TimeSpan.FromMinutes(2));
            Assert.True(res.Folds > 0);
        }

        [Fact]
        public async Task JobCancellation_StopsTheRun()
        {
            var (input, grid, factory) = Setup(160);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                WalkForward.RunAsync(input, grid, factory, 10_000m, 60, 20, 50, default, () => Task.FromResult(true)));
        }

        [Fact]
        public async Task OosSharpe_IsAnnualisedWithTheRunsBarsPerYear()
        {
            var (input, grid, factory) = Setup(200);
            var res = await WalkForward.RunAsync(input, grid, factory, 10_000m, 80, 30, 50);
            Assert.True(res.Folds > 0);
            // Daily crypto is continuous: 365 bars a year, not 252.
            decimal expected = BacktestMetrics.Sharpe(res.StitchedOosEquity, 365);
            Assert.Equal(expected, res.OosSharpe);
        }
    }
}
