using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Research.Alpha;
using Omnipotent.Services.OmniTrader.Screening;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Services.OmniTrader.Strategy;
using Omnipotent.Services.OmniTrader.Strategy.Params;
using Omnipotent.Services.OmniTrader.Strategy.Strategies;
using Omnipotent.Services.OmniTrader.Studio;
using Omnipotent.Services.OmniTrader.Technicals;

namespace Omnipotent.Tests.AuditFixes.P004OmniTrader
{
    /// <summary>I1104 duplicate column keys, I0398 unbounded symbol lists, I0399 crypto change periods,
    /// I0400 the 1h default for every built-in.</summary>
    public class ScreenerAndDeployTests
    {
        [Fact]
        public void Repeated_column_keys_are_made_unique()
        {
            var def = ScreenerEngine.Normalise(new ScreenDefinition
            {
                Columns = new()
                {
                    new() { Key = "", Expr = "rsi(close, 2)" },
                    new() { Key = " ", Expr = "rsi(close, 2)" },
                    new() { Key = "RSI(close, 2)", Expr = "close" },
                },
            });
            Assert.Equal(new[] { "rsi(close, 2)", "rsi(close, 2)_2", "RSI(close, 2)_3" }, def.Columns.Select(c => c.Key));
            Assert.Empty(ScreenerEngine.Validate(def));
        }

        [Fact]
        public void A_screen_listing_too_many_symbols_is_refused()
        {
            var def = ScreenerEngine.Normalise(new ScreenDefinition
            {
                Symbols = Enumerable.Range(0, ScreenerEngine.MaxSymbols + 1).Select(i => $"S{i}USDT").ToList(),
            });
            Assert.Contains(ScreenerEngine.Validate(def), e => e.Contains("at most"));
        }

        [Fact]
        public async Task One_caller_cannot_hold_every_screen_slot()
        {
            var release = new TaskCompletionSource<List<string>>();
            var engine = new ScreenerEngine(null!, null!, (_, _) => release.Task);
            ScreenDefinition Def() => ScreenerEngine.Normalise(new ScreenDefinition { Universe = "watchlist:any" });

            var first = engine.RunAsync(Def(), caller: "guest");
            await Assert.ThrowsAsync<ScreenerBusyException>(() => engine.RunAsync(Def(), caller: "guest"));
            var other = engine.RunAsync(Def(), caller: "klives");
            release.SetResult(new());
            Assert.Empty((await first).Rows);
            Assert.Empty((await other).Rows);
            Assert.Empty((await engine.RunAsync(Def(), caller: "guest")).Rows);
        }

        private static BarSeries Daily(int n)
        {
            var t0 = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            // Close i = 100 + i, so the change over k bars identifies k.
            var candles = Enumerable.Range(0, n).Select(i => new OHLCCandle(t0.AddDays(i), 100 + i, 101 + i, 99 + i, 100 + i, 1000)).ToList();
            return BarSeries.From(candles);
        }

        private static double ChangeOver(BarSeries bars, int back) => ((double)bars.Close[^1] / bars.Close[^(1 + back)] - 1) * 100;

        [Fact]
        public void A_coin_counts_calendar_days_and_a_share_trading_days()
        {
            var bars = Daily(400);
            var crypto = ScreenerEngine.ComputeFields(bars, TimeInterval.OneDay, continuous: true, quote: null);
            var equity = ScreenerEngine.ComputeFields(bars, TimeInterval.OneDay, continuous: false, quote: null);

            Assert.Equal(ChangeOver(bars, 30), crypto["chg1m"]!.Value, 6);
            Assert.Equal(ChangeOver(bars, 365), crypto["chg1y"]!.Value, 6);
            Assert.Equal(ChangeOver(bars, 182), crypto["chg6m"]!.Value, 6);
            Assert.Equal(ChangeOver(bars, 21), equity["chg1m"]!.Value, 6);
            Assert.Equal(ChangeOver(bars, 252), equity["chg1y"]!.Value, 6);
            Assert.Equal(ChangeOver(bars, 5), crypto["chg5d"]!.Value, 6);
        }

        private static StrategyDescriptor Describe(Type t) => new()
        {
            Name = t.Name, Description = "", ClassName = t.Name, Type = t, Parameters = StrategyParams.For(t),
        };

        [Fact]
        public void Day_named_strategies_default_to_daily_bars()
        {
            Assert.Equal(TimeInterval.OneDay, DeployPlanner.DefaultIntervalFor(Describe(typeof(CrossSectionalMomentumStrategy))));
            Assert.Equal(TimeInterval.OneHour, DeployPlanner.DefaultIntervalFor(Describe(typeof(IBSMeanReversionStrategy))));
        }

        [Fact]
        public void The_catalog_offers_momentum_on_daily_bars()
        {
            var registry = new StrategyRegistry();
            registry.DiscoverFrom(typeof(CrossSectionalMomentumStrategy).Assembly);
            var rows = DeployCatalog.Build(Array.Empty<AlphaCandidate>(), Array.Empty<StudioStrategy>(), registry);
            Assert.Equal("OneDay", rows.Single(r => r.Key == nameof(CrossSectionalMomentumStrategy)).Interval);
            Assert.Equal("OneHour", rows.Single(r => r.Key == nameof(IBSMeanReversionStrategy)).Interval);
        }
    }
}
