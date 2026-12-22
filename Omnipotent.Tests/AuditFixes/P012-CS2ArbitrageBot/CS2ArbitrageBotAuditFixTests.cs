using Omnipotent.Services.CS2ArbitrageBot.CSFloat;
using Omnipotent.Services.CS2ArbitrageBot.Engine;
using Omnipotent.Services.CS2ArbitrageBot.Steam;
using Omnipotent.Tests.CS2ArbitrageBot;
using System.Collections.Concurrent;
using System.Net;
using System.Web;
using static Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs.Scanalytics;
using Bot = Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBot;

namespace Omnipotent.Tests.AuditFixes.P012_CS2ArbitrageBot;

public class CS2ArbitrageBotAuditFixTests
{
    private const string Item = "Sticker | Test (Holo) | Cologne 2026";
    private static readonly DateTime T0 = DateTime.UtcNow;

    /// <summary>A liquid sticker worth $4 on CSFloat (as in ExitManagerTests).</summary>
    private static FakeHttpHandler CSFloat() => new((request, _) =>
    {
        string path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        if (path == $"/api/v1/history/{Item}/graph") return FakeHttpHandler.Json(CS2Fixtures.SalesGraph(T0, _ => 3, 384));
        if (path == $"/api/v1/history/{Item}/sales")
            return FakeHttpHandler.Json(CS2Fixtures.RecentSales(T0, Enumerable.Range(0, 30).Select(i => (372 + 4 * (i % 7), 400, 14.0, i * 8.0))));
        if (path == "/api/v1/listings" && request.Method == HttpMethod.Get)
            return FakeHttpHandler.Json(CS2Fixtures.ListingPage(
                CS2Fixtures.Listing("r1", Item, 388, 400, 400, floatValue: null),
                CS2Fixtures.Listing("r2", Item, 396, 400, 400, floatValue: null),
                CS2Fixtures.Listing("r3", Item, 404, 400, 400, floatValue: null)));
        return FakeHttpHandler.Json("{\"message\":\"unexpected\"}", HttpStatusCode.NotFound);
    });

    private static FakeHttpHandler Steam(int bid) => new((request, _) =>
    {
        if (request.RequestUri!.AbsolutePath == "/market/orderbook") return FakeHttpHandler.Json(CS2Fixtures.SteamBook(bid, bid + 30));
        if (request.RequestUri.AbsolutePath == "/market/actions") return FakeHttpHandler.Json(CS2Fixtures.SteamHistory(T0, _ => bid / 100.0 + 0.3));
        return FakeHttpHandler.Json("{\"data\":{\"success\":false}}");
    });

    private static PurchasedListing Position() => new()
    {
        CSFloatListingID = "bought-1",
        ItemMarketHashName = Item,
        CurrentStrategicStage = StrategicStages.JustRetrieved,
        PurchaseCostPence = 250,
        AnchorCentsAtPurchase = 400,
        AnchorFloatFactor = 1,
        PredictedTimeToBeResoldOnSteam = T0.AddHours(-1),
    };

    /// <summary>Relisted at T0 (Steam paid little then); returns a host for the review where Steam now pays far more.</summary>
    private static async Task<(FakeExitHost Review, PurchasedListing P)> RelistThenSteamWins()
    {
        var p = Position();
        Assert.Equal("relist", await new ExitManager(new FakeExitHost(CSFloat(), Steam(60)), () => T0).RunSaleAsync(p, CancellationToken.None));
        return (new FakeExitHost(CSFloat(), Steam(900)), p);
    }

    // ── I0996 / I1002: the review's switch to Steam ──

    [Fact]
    public async Task AReviewSwitchingToSteamReturnsAtOnceAndHoldsTheSaleClaimWhileSteamWaits()
    {
        var (host, p) = await RelistThenSteamWins();
        host.SteamConfirmation = new TaskCompletionSource();
        DateTime review = T0.AddDays(10);

        // Klives hasn't confirmed the Steam listing yet, but the review (and its loop) is not held up.
        Assert.Equal("steam", await new ExitManager(host, () => review).ReviewListingAsync(p, CancellationToken.None));
        var sale = Assert.Single(host.BackgroundSales);
        Assert.False(sale.IsCompleted);
        Assert.Equal(("delist", 0), host.Actions[^2]);
        Assert.Equal("steam", host.Actions[^1].Action);
        Assert.Equal(StrategicStages.JustRetrieved, p.CurrentStrategicStage);
        // The attempt is counted while it waits, so the scheduler's 6-hour rule also holds it back.
        Assert.Equal(review, p.LastSaleAttemptUtc);

        host.SteamConfirmation.SetResult();
        await sale;
        Assert.Equal(StrategicStages.WaitingForMarketSaleOnSteam, p.CurrentStrategicStage);
        Assert.Equal("", p.LastSaleFailure);
    }

    [Fact]
    public async Task ARefusedSteamSaleFromAReviewCountsAsAnAttemptSoTheSchedulerWaits()
    {
        var (host, p) = await RelistThenSteamWins();
        host.SteamResult = new SteamSellResult(SteamSellOutcome.NotConfirmed, "not confirmed in the Steam app");
        DateTime review = T0.AddDays(10);
        int attempts = p.SaleAttempts;

        Assert.Equal("steam", await new ExitManager(host, () => review).ReviewListingAsync(p, CancellationToken.None));
        await Task.WhenAll(host.BackgroundSales);
        Assert.Equal(StrategicStages.JustRetrieved, p.CurrentStrategicStage);
        Assert.Equal(attempts + 1, p.SaleAttempts);
        Assert.Equal(review, p.LastSaleAttemptUtc);
        Assert.Equal("not confirmed in the Steam app", p.LastSaleFailure);
    }

    [Fact]
    public async Task AReviewThatCannotClaimTheSaleChangesNothing()
    {
        var (host, p) = await RelistThenSteamWins();
        host.SaleClaimFree = false;
        Assert.Equal("skip", await new ExitManager(host, () => T0.AddDays(10)).ReviewListingAsync(p, CancellationToken.None));
        Assert.Empty(host.Actions);
        Assert.Equal(StrategicStages.WaitingForCSFloatResale, p.CurrentStrategicStage);
        Assert.Equal("relist-1", p.CSFloatResaleListingID);
    }

    // ── I1003: a relist CSFloat refuses counts as an attempt ──

    [Fact]
    public async Task ARelistCSFloatRefusesCountsAsAFailedAttempt()
    {
        var host = new FakeExitHost(CSFloat(), Steam(60)) { ListException = new HttpRequestException("CSFloat create-listing returned 422: limit", null, HttpStatusCode.UnprocessableEntity) };
        var p = Position();
        Assert.Equal("failed", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(1, p.SaleAttempts);
        Assert.Equal(T0, p.LastSaleAttemptUtc);
        Assert.StartsWith("CSFloat refused the relist", p.LastSaleFailure);
        Assert.Equal(StrategicStages.JustRetrieved, p.CurrentStrategicStage);

        // A lost answer is not a refusal: it is not counted, and it says the listing may exist.
        host.ListException = new TaskCanceledException("timed out");
        Assert.Equal("deferred", await new ExitManager(host, () => T0.AddHours(6)).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(1, p.SaleAttempts);
        Assert.Contains("outcome unknown", p.LastSaleFailure);
    }

    [Fact]
    public async Task ARateLimitedRelistWaitsForTheWindowWithoutCounting()
    {
        DateTime retryAt = T0.AddMinutes(20);
        var host = new FakeExitHost(CSFloat(), Steam(60)) { ListException = new CSFloatRateLimitedException(CSFloatWrapper.CreateListingBucket, retryAt) };
        var p = Position();
        Assert.Equal("deferred", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(0, p.SaleAttempts);
        Assert.Equal(default, p.LastSaleAttemptUtc);
        Assert.Equal(retryAt, p.SaleDeferredUntilUtc);
    }

    [Fact]
    public async Task ARelistAnsweredWithAServerErrorIsRecordedAsUnknown()
    {
        var host = new FakeExitHost(CSFloat(), Steam(60)) { ListException = new HttpRequestException("CSFloat create-listing returned 502", null, HttpStatusCode.BadGateway) };
        var p = Position();
        Assert.Equal("deferred", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(0, p.SaleAttempts);
        Assert.Equal(T0 + ExitManager.OutageRetry, p.SaleDeferredUntilUtc);
        Assert.Contains("outcome unknown", p.LastSaleFailure);
    }

    [Fact]
    public async Task AnUnreadableInventoryPostponesTheRelistWithoutCounting()
    {
        var host = new FakeExitHost(CSFloat(), Steam(60)) { ListException = new InventoryUnreadableException("the CSFloat inventory came back empty") };
        var p = Position();
        p.SaleAttempts = 2;
        p.LastSaleAttemptUtc = T0.AddHours(-7);
        Assert.Equal("deferred", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(2, p.SaleAttempts);
        Assert.Equal(T0.AddHours(-7), p.LastSaleAttemptUtc);
        Assert.Equal(T0 + ExitManager.SteamInventoryRetry, p.SaleDeferredUntilUtc);
        Assert.True(string.IsNullOrEmpty(p.LastSaleFailure));
    }

    [Fact]
    public async Task AMissingUnitCountsAndIsRecordedAsWhatItIs()
    {
        var host = new FakeExitHost(CSFloat(), Steam(60)) { ListException = new UnitNotInInventoryException("No unit with the bought float is in the inventory, so nothing was listed.") };
        var p = Position();
        Assert.Equal("failed", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(1, p.SaleAttempts);
        Assert.Equal("No unit with the bought float is in the inventory, so nothing was listed.", p.LastSaleFailure);
    }

    private static CSFloatWrapper InventoryClient(Func<HttpResponseMessage> answer) =>
        new(null, new HttpClient(new FakeHttpHandler((_, _) => answer())));

    [Fact]
    public async Task AFailedOrEmptyInventoryReadIsNotAMissingUnit()
    {
        var p = new PurchasedListing { ItemMarketHashName = "AK-47 | Redline (Field-Tested)", ItemFloatValue = 0.2512345f };
        Task<CSFloatWrapper.InventoryItem?> Find(Func<HttpResponseMessage> answer) => Bot.FindUnitToListAsync(InventoryClient(answer), p, CancellationToken.None);

        await Assert.ThrowsAsync<InventoryUnreadableException>(() => Find(() => FakeHttpHandler.Json("{}", HttpStatusCode.BadGateway)));
        await Assert.ThrowsAsync<InventoryUnreadableException>(() => Find(() => FakeHttpHandler.Json("<html>busy</html>")));
        await Assert.ThrowsAsync<InventoryUnreadableException>(() => Find(() => throw new TaskCanceledException("timed out")));
        await Assert.ThrowsAsync<InventoryUnreadableException>(() => Find(() => FakeHttpHandler.Json("[]")));
        Assert.Null(Bot.UnitToList(p, Array.Empty<CSFloatWrapper.InventoryItem>()));

        // A rate limit keeps its own type (it says when to come back), and a read without the unit is definite.
        await Assert.ThrowsAsync<CSFloatRateLimitedException>(() => Find(() => FakeHttpHandler.Json("{}", HttpStatusCode.TooManyRequests)));
        await Assert.ThrowsAsync<UnitNotInInventoryException>(() => Find(() => FakeHttpHandler.Json(
            "[{\"asset_id\":\"1\",\"market_hash_name\":\"AK-47 | Redline (Field-Tested)\",\"tradable\":1,\"float_value\":0.16}]")));
        Assert.Equal("2", (await Find(() => FakeHttpHandler.Json(
            "[{\"asset_id\":\"2\",\"market_hash_name\":\"AK-47 | Redline (Field-Tested)\",\"tradable\":1,\"float_value\":0.2512345}]")))!.AssetId);
    }

    // ── I1000: only the bot's own unit is relisted ──

    private static CSFloatWrapper.InventoryItem Unit(string asset, double? f, bool tradable, string name = "AK-47 | Redline (Field-Tested)") =>
        new() { AssetId = asset, MarketHashName = name, FloatValue = f, Tradable = tradable };

    [Fact]
    public void ASkinIsListedOnlyAtItsOwnFloat()
    {
        var p = new PurchasedListing { ItemMarketHashName = "AK-47 | Redline (Field-Tested)", ItemFloatValue = 0.2512345f };
        var ownLocked = Unit("ours", 0.2512345f, tradable: false);
        var klivesUnit = Unit("his", 0.1600000, tradable: true);

        // Ours is still locked on CSFloat: wait, never list his.
        Assert.Null(Bot.UnitToList(p, new[] { klivesUnit, ownLocked }));
        Assert.Equal("ours", Bot.UnitToList(p, new[] { klivesUnit, Unit("ours", 0.2512345f, tradable: true) })!.AssetId);
        // Which unit is ours can't be told yet.
        Assert.Null(Bot.UnitToList(p, new[] { klivesUnit, Unit("unknown", null, tradable: true) }));
        // No unit has the bought float at all.
        Assert.Throws<UnitNotInInventoryException>(() => Bot.UnitToList(p, new[] { klivesUnit }));
    }

    [Fact]
    public void AnItemWithoutAFloatTakesAnyTradableUnit()
    {
        var p = new PurchasedListing { ItemMarketHashName = Item };
        Assert.Equal("b", Bot.UnitToList(p, new[] { Unit("a", null, false, Item), Unit("b", null, true, Item) })!.AssetId);
        Assert.Null(Bot.UnitToList(p, new[] { Unit("a", null, false, Item) }));
    }

    // ── I0994: settled Steam sales no longer eat the wallet headroom ──

    [Fact]
    public void OnlyRecentSteamListingsCountAsPendingProceeds()
    {
        DateTime now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        PurchasedListing Listed(DateTime at) => new()
        {
            CurrentStrategicStage = StrategicStages.WaitingForMarketSaleOnSteam,
            ActualSalePriceOnSteam = 10f,
            ActualTimeResoldOnSteam = at.ToLocalTime(),
        };
        var positions = new[] { Listed(now.AddHours(-3)), Listed(now.AddDays(-30)), Listed(now.AddDays(-400)) };
        Assert.Equal(ArbitrageMath.SteamSellerReceives(1000), Bot.PendingSteamProceedsPence(positions, now));
    }

    // ── I1004: the converter's week is seven calendar days ──

    [Fact]
    public void AThinConvertersWeekIsTheLastSevenDaysNotItsLastSevenSaleDays()
    {
        DateTime now = new(2026, 10, 4, 10, 0, 0, DateTimeKind.Utc);
        var candidate = new ConverterCandidate { MarketHashName = "Sticker | Thin", CSFloatMinAskCents = 120, SteamUnitCostPence = 100 };
        // Seven sale days spread over two months; only two are inside the last week.
        var graph = new[] { 0, 3, 9, 20, 31, 45, 60 }
            .Select(d => new CSFloatWrapper.SalesGraphPoint { DayUtc = now.Date.AddDays(-d), Count = 10, AveragePriceCents = 100 }).ToList();
        ConversionModel.ApplySalesGraph(candidate, graph, 0.75, new ConversionModel.Options(), now);
        Assert.Equal(20, candidate.CSFloatSales7d);
        Assert.Equal(20 * 0.15 * 100, candidate.WeeklyCapacityPence, 6);
    }

    // ── I1005: the exit-signal caches are bounded ──

    [Fact]
    public async Task ExitSignalCachesForgetItemsNotAskedAboutForTwoDays()
    {
        DateTime now = T0;
        var client = new CSFloatWrapper(null, new HttpClient(CSFloat()));
        var market = new SteamMarketClient(() => null, _ => null, TimeSpan.FromMilliseconds(1), handler: Steam(260));
        var provider = new ExitSignalsProvider(client, market, () => now);
        await provider.GetAsync(Item, SignalUse.Review, CancellationToken.None);
        Assert.True(provider.CacheCounts.Graphs > 0 || provider.CacheCounts.Sales > 0);

        now = T0 + ExitSignalsProvider.CacheRetention + TimeSpan.FromHours(1);
        provider.SweepIfDue();
        Assert.Equal((0, 0, 0, 0), provider.CacheCounts);
    }

    [Fact]
    public void SteamHistoryIsTrimmedToWhatTheForecasterReads()
    {
        DateTime now = new(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc);
        var history = Enumerable.Range(0, 1000).Select(d => new SteamPricePoint(now.AddDays(-d), 1.0, 5)).ToList();
        var trimmed = ExitSignalsProvider.TrimHistory(history, now)!;
        Assert.Equal(ExitSignalsProvider.HistoryKeepDays + 1, trimmed.Count);

        // An item that last sold long ago keeps its latest point, so how long ago is still known.
        var old = new List<SteamPricePoint> { new(now.AddDays(-900), 1, 1), new(now.AddDays(-800), 1, 1) };
        Assert.Equal(now.AddDays(-800), Assert.Single(ExitSignalsProvider.TrimHistory(old, now)!).TimeUtc);
    }

    // ── I1009: expired alert cooldowns are dropped ──

    [Fact]
    public void ExpiredCooldownsArePruned()
    {
        DateTime now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var cooldowns = new ConcurrentDictionary<string, DateTime>();
        cooldowns["unbought-log:old"] = now.AddMinutes(-1);
        cooldowns["unbought-log:live"] = now.AddHours(5);
        Assert.Equal(1, Bot.PruneExpiredCooldowns(cooldowns, now));
        Assert.Equal("unbought-log:live", Assert.Single(cooldowns).Key);
    }

    // ── I1008: an empty bucket that never reported its reset is probed, not shut for good ──

    [Fact]
    public void AnEmptyBucketWithoutAResetHeaderIsProbedAfterAMinute()
    {
        DateTime now = new(2026, 10, 4, 10, 0, 0, DateTimeKind.Utc);
        var budget = new RateLimitBudget(() => now);
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
        budget.Observe("trades", response);

        Assert.False(budget.CanSpend("trades"));
        Assert.Equal(now + RateLimitBudget.UnknownResetProbe, budget.NextAvailableUtc("trades"));
        now += RateLimitBudget.UnknownResetProbe;
        Assert.True(budget.CanSpend("trades"));
    }

    // ── I1012: an inferred delivered sale accrues the listing's last stretch of exposure ──

    [Fact]
    public void ASaleSettledAsDeliveredAccruesExposureLikeTheOtherSalePaths()
    {
        DateTime now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var p = new PurchasedListing
        {
            CurrentStrategicStage = StrategicStages.WaitingForCSFloatResale,
            CSFloatResaleListingID = "relist-1",
            CSFloatResalePriceCents = 400,
            PurchaseCostPence = 250,
            RelistBaseDaysToSell = 2,
            RelistExposureUpdatedUtc = now.AddDays(-1),
        };
        RelistReconciliation.Apply(RelistVerdict.SoldAndDelivered, new RelistFacts("sold", 400, UnitInInventory: false), p, now, 0.75, 0.02);
        Assert.Equal(0.5, p.RelistTotalExposure, 6);
        Assert.Equal(now, p.ResaleSoldAtUtc);
    }
}
