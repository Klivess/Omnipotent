using Omnipotent.Services.OmniTrader.Analytics;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Tests.AuditFixes.P079OmniTrader;

public sealed class MarketRowTests
{
    private static OHLCCandle Bar(DateTime t, decimal close) => new(t, close, close, close, close, 1000m);

    private static List<OHLCCandle> Hourly(Func<int, decimal> close, int count = 200)
        => Enumerable.Range(0, count)
            .Select(i => Bar(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddHours(i), close(i))).ToList();

    [Theory]
    [InlineData(TimeInterval.OneHour, true)]
    [InlineData(TimeInterval.OneHour, false)]
    [InlineData(TimeInterval.OneDay, true)]
    [InlineData(TimeInterval.OneWeek, false)]
    public void VolatilityIsAnnualisedByTheBarsInAYear(TimeInterval interval, bool continuous)
    {
        var candles = Hourly(i => i % 2 == 0 ? 100m : 100.5m);
        double barsPerYear = CandleClock.BarsPerYear(interval, continuous);
        double perBar = MarketAnalytics.RealizedVolatility(candles, 100, barsPerYear: 1);

        Assert.Equal(perBar * Math.Sqrt(barsPerYear), MarketAnalytics.RealizedVolatility(candles, 100, barsPerYear), 10);
        Assert.Equal(perBar * Math.Sqrt(barsPerYear) * 100,
            (double)MarketAnalytics.ClassifyRegime(candles, 100, barsPerYear).AnnualizedVolatility, 6);
    }

    [Fact]
    public void AnHourlySeriesCanBeVolatile()
    {
        // About 2% an hour: some 190% a year, which used to be reported as 38%.
        var candles = Hourly(i => i % 2 == 0 ? 100m : 102m);
        double hourly = CandleClock.BarsPerYear(TimeInterval.OneHour, continuousMarket: true);

        Assert.Equal(MarketRegime.Volatile, MarketAnalytics.ClassifyRegime(candles, barsPerYear: hourly).Regime);
        Assert.NotEqual(MarketRegime.Volatile, MarketAnalytics.ClassifyRegime(candles).Regime);
    }

    [Fact]
    public void SignalToNoiseDoesNotDependOnTheAnnualisation()
    {
        var candles = Hourly(i => 100m + i * 0.05m + (i % 2));
        var hourly = MarketAnalytics.ClassifyRegime(candles, barsPerYear: CandleClock.BarsPerYear(TimeInterval.OneHour, true));
        var daily = MarketAnalytics.ClassifyRegime(candles, barsPerYear: CandleClock.BarsPerYear(TimeInterval.OneDay, false));
        Assert.Equal(daily.Confidence, hourly.Confidence, 9);
    }

    [Fact]
    public void AnEquityIsComparedWithTheSameTimeTheSessionBefore()
    {
        // Seven hourly bars a session, Monday to Wednesday; each session trades at its own price.
        var candles = new List<OHLCCandle>();
        foreach (var (day, price) in new[] { (5, 100m), (6, 110m), (7, 121m) })
            for (int h = 0; h < 7; h++)
                candles.Add(Bar(new DateTime(2026, 1, day, 14, 30, 0, DateTimeKind.Utc).AddHours(h), price));

        Assert.Equal(10m, WatchlistService.ChangeOver24Hours(candles));
    }

    [Fact]
    public void AMondayBarIsComparedWithFriday()
    {
        var candles = new List<OHLCCandle>
        {
            Bar(new DateTime(2026, 1, 8, 20, 30, 0, DateTimeKind.Utc), 50m),
            Bar(new DateTime(2026, 1, 9, 20, 30, 0, DateTimeKind.Utc), 100m),
            Bar(new DateTime(2026, 1, 12, 14, 30, 0, DateTimeKind.Utc), 104m),
            Bar(new DateTime(2026, 1, 12, 15, 30, 0, DateTimeKind.Utc), 105m)
        };
        Assert.Equal(5m, WatchlistService.ChangeOver24Hours(candles));
    }

    [Fact]
    public void ACryptoHourlyRowStillLooksBack24Bars()
    {
        var candles = Hourly(i => 100m + i);
        Assert.Equal((299m - 275m) / 275m * 100m, WatchlistService.ChangeOver24Hours(candles));
        Assert.Equal(0m, WatchlistService.ChangeOver24Hours(candles.Take(1).ToList()));
    }

    [Theory]
    [InlineData(TimeInterval.OneMinute, TimeInterval.OneHour)]
    [InlineData(TimeInterval.FiveMinute, TimeInterval.OneHour)]
    [InlineData(TimeInterval.OneHour, TimeInterval.OneHour)]
    [InlineData(TimeInterval.OneDay, TimeInterval.OneDay)]
    [InlineData(TimeInterval.OneWeek, TimeInterval.OneDay)]
    [InlineData(TimeInterval.OneMonth, TimeInterval.OneDay)]
    public void BarsThatCannotShowADayAreNotUsedForTheDailyChange(TimeInterval row, TimeInterval expected)
        => Assert.Equal(expected, WatchlistService.ChangeInterval(row));

    [Fact]
    public async Task OverlappingWatchlistChangesAllSurvive()
    {
        string path = Path.Combine(Path.GetTempPath(), $"ot-watchlist-{Guid.NewGuid():N}.db");
        var db = new OmniTraderDb(path);
        try
        {
            await db.InitialiseAsync();
            var service = new WatchlistService(new WatchlistRepository(db),
                new InstrumentMaster(new InstrumentRepository(db), new VenueRegistry()),
                new MarketDataRouter(new CandleCacheRepository(db)));
            await service.SaveAsync(new Watchlist { Id = "w", Name = "W", InstrumentIds = { "GONE" } });

            var ids = Enumerable.Range(0, 24).Select(i => $"SYM{i}").ToList();
            await Task.WhenAll(ids.Select(id => Task.Run(() => service.ToggleInstrumentAsync("w", id, remove: false)))
                .Append(Task.Run(() => service.ToggleInstrumentAsync("w", "GONE", remove: true))));

            var saved = Assert.Single(await service.ListAsync());
            Assert.Equal(ids.Order(), saved.InstrumentIds.Order());
        }
        finally
        {
            db.Dispose();
            try { File.Delete(path); } catch { }
        }
    }
}
