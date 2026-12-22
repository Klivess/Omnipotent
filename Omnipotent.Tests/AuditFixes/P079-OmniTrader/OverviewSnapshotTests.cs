using System.Reflection;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader;
using Omnipotent.Services.OmniTrader.Api;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Portfolio;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Strategy;
using Trader = Omnipotent.Services.OmniTrader.OmniTrader;

namespace Omnipotent.Tests.AuditFixes.P079OmniTrader;

public sealed class OverviewSnapshotTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 9, 26, 12, 0, 0, DateTimeKind.Utc);
    private readonly string directory = Path.Combine(Path.GetTempPath(), "ot-overview-" + Guid.NewGuid().ToString("N"));
    private readonly OmniTraderDb db;
    private readonly Trader trader = new();

    public OverviewSnapshotTests()
    {
        Directory.CreateDirectory(directory);
        db = new OmniTraderDb(Path.Combine(directory, "trader.db"));
        db.InitialiseAsync().GetAwaiter().GetResult();
        Set(nameof(Trader.Db), db);
        Set(nameof(Trader.MarketData), new MarketDataRouter(new CandleCacheRepository(db)));
    }

    public void Dispose()
    {
        db.Dispose();
        try { Directory.Delete(directory, recursive: true); } catch { }
    }

    private void Set(string property, object value)
        => typeof(Trader).GetProperty(property)!.SetValue(trader, value);

    private static FirmValuePoint Point(DateTime ts, decimal value)
        => new() { Ts = ts, Currency = "GBP", TotalValue = value };

    // ── value history ────────────────────────────────────────────────────────────

    [Fact]
    public void OnlyNewPointsAreAdded_AndAnUnchangedHistoryIsNotCopied()
    {
        var oldest = Now.AddDays(-365);
        var first = FirmRoutes.AppendHistory(Array.Empty<FirmValueTrendPoint>(),
            new() { Point(oldest.AddMinutes(1), 1m), Point(Now, 2m) }, oldest);
        Assert.Equal(new[] { 1m, 2m }, first.Select(p => p.Value));

        // The next read starts at the last known point and returns it again.
        Assert.Same(first, FirmRoutes.AppendHistory(first, new() { Point(Now, 2m) }, oldest));

        var next = FirmRoutes.AppendHistory(first,
            new() { Point(Now, 2m), Point(Now.AddMinutes(5), 3m) }, oldest.AddMinutes(5));
        Assert.Equal(new[] { 2m, 3m }, next.Select(p => p.Value));
        Assert.Equal(2, first.Length);
    }

    // ── trend windows ────────────────────────────────────────────────────────────

    [Fact]
    public void AWindowIsBuiltOnceAndOnlyWhenAsked()
    {
        var built = new List<int>();
        var snapshots = new FirmOverviewSnapshots(Now, new string?[366], days => { built.Add(days); return $"{{\"d\":{days}}}"; });
        Assert.Empty(built);
        Assert.Equal("{\"d\":90}", snapshots.GetBody(90, Now, TimeSpan.FromMinutes(5)));
        Assert.Equal("{\"d\":90}", snapshots.GetBody(90, Now, TimeSpan.FromMinutes(5)));
        Assert.Null(snapshots.GetBody(366, Now, TimeSpan.FromMinutes(5)));
        Assert.Null(snapshots.GetBody(7, Now.AddMinutes(6), TimeSpan.FromMinutes(5)));
        Assert.Equal(new[] { 90 }, built);
    }

    [Fact]
    public void AStoredSnapshotThatHoldsItsOwnControlsIsNotRestored()
    {
        string path = Path.Combine(directory, "stored.json");
        const string stored = "{\"AsOfUtc\":\"2026-09-26T12:00:00Z\",\"Portfolio\":{},\"Trend\":{\"WindowDays\":30}";
        File.WriteAllText(path, stored + "}");
        Assert.NotNull(FirmOverviewSnapshots.LoadDefault(path, Now, TimeSpan.FromMinutes(5)));
        File.WriteAllText(path, stored + ",\"Controls\":{\"SafeModeActive\":false}}");
        Assert.Null(FirmOverviewSnapshots.LoadDefault(path, Now, TimeSpan.FromMinutes(5)));
    }

    // ── the served body ──────────────────────────────────────────────────────────

    [Fact]
    public async Task ServedOverview_ShowsAKillSwitchAtOnce_AndEveryWindow()
    {
        var firm = new FirmContext(trader);
        Set(nameof(Trader.Firm), firm);
        Set(nameof(Trader.DeploymentRepo), new DeploymentRepository(db));
        Set(nameof(Trader.StrategyRegistry), new StrategyRegistry());
        await firm.FirmValueRepo.RecordAsync(Point(DateTime.UtcNow.AddDays(-60), 50m));
        await firm.FirmValueRepo.RecordAsync(Point(DateTime.UtcNow.AddDays(-2), 100m));
        await firm.FirmValueRepo.RecordAsync(Point(DateTime.UtcNow.AddMinutes(-1), 110m));

        var routes = new FirmRoutes(trader);
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var build = typeof(FirmRoutes).GetMethod("BuildOverviewSnapshotsAsync", hidden)!;
        var snapshots = await (Task<FirmOverviewSnapshots>)build.Invoke(routes, new object[] { CancellationToken.None })!;
        typeof(FirmRoutes).GetField("overviewSnapshots", hidden)!.SetValue(routes, snapshots);
        typeof(FirmRoutes).GetField("overviewLoopStarted", hidden)!.SetValue(routes, 1);
        var get = typeof(FirmRoutes).GetMethod("GetOverviewSnapshot", hidden)!;
        JObject Read(int days) => JObject.Parse((string)get.Invoke(routes, new object[] { days })!);

        var before = Read(30);
        Assert.False(before["Controls"]!.Value<bool>("SafeModeActive"));
        Assert.Empty((JArray)before["Controls"]!["KillSwitches"]!);
        foreach (string field in new[] { "AsOfUtc", "Portfolio", "Simulated", "Health", "Exceptions", "Alerts", "Venues", "Strategies" })
            Assert.True(before.ContainsKey(field), field);
        Assert.Equal(2, ((JArray)before["Trend"]!["Points"]!).Count);
        Assert.Equal(10m, before["Trend"]!.Value<decimal>("Change24h"));

        var quarter = Read(90)["Trend"]!;
        Assert.Equal(90, quarter.Value<int>("WindowDays"));
        Assert.Equal(3, ((JArray)quarter["Points"]!).Count);
        Assert.Equal(50m, quarter.Value<decimal>("TroughValue"));

        firm.Emergency.Engage(new KillSwitch { Kind = KillScopeKind.Firm, Reason = "test", TriggeredBy = "owner" });
        firm.Emergency.EnterSafeMode("breach", "risk-engine", automatic: true);
        var after = Read(30);
        Assert.True(after["Controls"]!.Value<bool>("SafeModeActive"));
        Assert.Equal("breach", after["Controls"]!.Value<string>("SafeModeReason"));
        Assert.Equal("test", after["Controls"]!["KillSwitches"]![0]!.Value<string>("Reason"));
        Assert.Equal(before["AsOfUtc"], after["AsOfUtc"]);
    }

    // ── one valuation for both pages ─────────────────────────────────────────────

    [Fact]
    public async Task TwoWorkersShareOneValuation_UntilSomethingChanges()
    {
        var shared = new SharedPortfolioView();
        int builds = 0;
        async Task<FirmPortfolioView> Build(CancellationToken ct)
        {
            Interlocked.Increment(ref builds);
            var view = new FirmPortfolioView { ReportingCurrency = "GBP", AsOfUtc = DateTime.UtcNow };
            await Task.Delay(30, ct);
            return view;
        }

        var both = await Task.WhenAll(shared.GetAsync(Build, default), shared.GetAsync(Build, default));
        Assert.Same(both[0], both[1]);
        Assert.Equal(1, builds);

        shared.Invalidate();
        Assert.NotSame(both[0], await shared.GetAsync(Build, default));
        Assert.Equal(2, builds);
    }

    [Fact]
    public async Task AValuationStartedBeforeAChange_IsNotReusedAfterIt()
    {
        var shared = new SharedPortfolioView();
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var early = shared.GetAsync(async _ =>
        {
            var view = new FirmPortfolioView { ReportingCurrency = "GBP", AsOfUtc = DateTime.UtcNow };
            started.SetResult();
            await release.Task;
            return view;
        }, default);
        await started.Task;
        await Task.Delay(20);
        shared.Invalidate();
        release.SetResult();
        var stale = await early;

        var fresh = new FirmPortfolioView { ReportingCurrency = "GBP", AsOfUtc = DateTime.UtcNow };
        Assert.Same(fresh, await shared.GetAsync(_ => Task.FromResult(fresh), default));
        Assert.NotSame(stale, fresh);
    }

    [Fact]
    public async Task AValuationThatTookLongerThanTheReuseWindow_IsStillShared()
    {
        var clock = new ManualClock();
        var shared = new SharedPortfolioView(clock);
        var release = new TaskCompletionSource();
        int builds = 0;
        async Task<FirmPortfolioView> SlowBuild(CancellationToken ct)
        {
            Interlocked.Increment(ref builds);
            var view = new FirmPortfolioView { ReportingCurrency = "GBP", AsOfUtc = DateTime.UtcNow.AddSeconds(-40) };
            await release.Task;
            clock.Advance(TimeSpan.FromSeconds(40));
            return view;
        }

        var first = shared.GetAsync(SlowBuild, default);
        var second = shared.GetAsync(SlowBuild, default);
        Assert.False(second.IsCompleted);
        release.SetResult();

        Assert.Same(await first, await second);
        Assert.Equal(1, builds);
        Assert.True(DateTime.UtcNow - (await first).AsOfUtc >= TimeSpan.FromSeconds(40));
    }

    [Fact]
    public async Task AnOldOrFailedValuationIsBuiltAgain()
    {
        var clock = new ManualClock();
        var shared = new SharedPortfolioView(clock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => shared.GetAsync(_ => throw new InvalidOperationException(), default));
        var old = new FirmPortfolioView { ReportingCurrency = "GBP", AsOfUtc = DateTime.UtcNow };
        await shared.GetAsync(_ => Task.FromResult(old), default);
        var next = new FirmPortfolioView { ReportingCurrency = "GBP", AsOfUtc = DateTime.UtcNow };
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.Same(old, await shared.GetAsync(_ => Task.FromResult(next), default));
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Same(next, await shared.GetAsync(_ => Task.FromResult(next), default));
    }

    private sealed class ManualClock : TimeProvider
    {
        private long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
    }

    // ── formula_check ────────────────────────────────────────────────────────────

    [Fact]
    public async Task FormulaCheckReadsAnotherSymbolsBars()
    {
        var last = CandleClock.LastClosedOpen(DateTime.UtcNow, TimeInterval.OneDay);
        var cache = new CandleCacheRepository(db);
        foreach (var (symbol, price) in new[] { ("AAAUSDT", 100m), ("BBBUSDT", 7m) })
            await cache.UpsertManyAsync(symbol, TimeInterval.OneDay, Enumerable.Range(0, 700)
                .Select(i => new OHLCCandle(last.AddDays(i - 699), price, price, price, price, 1m)).ToList());

        var result = JObject.FromObject(await trader.Agent.FormulaCheckAsync("ext('bbbusdt', 'close')", "AAAUSDT"));

        Assert.True(result.Value<bool>("Ok"), result.ToString());
        Assert.Equal(7d, result["Last"]!.Last!.Value<double>("V"));
    }
}
