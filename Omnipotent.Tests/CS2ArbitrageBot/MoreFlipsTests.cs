using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs;
using Omnipotent.Services.CS2ArbitrageBot.CSFloat;
using Omnipotent.Services.CS2ArbitrageBot.Engine;
using System.Net;
using System.Web;
using static Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs.Scanalytics;
using Bot = Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBot;

namespace Omnipotent.Tests.CS2ArbitrageBot;

/// <summary>What kept the live bot from buying between 9 Oct and 30 Dec 2026 (one purchase in 82 days), one test per cause.</summary>
public class RelistRecordTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 16, 0, 0, DateTimeKind.Utc);

    private static PurchasedListing Relist(double exposure, bool sold, string state = "pending", StrategicStages stage = StrategicStages.LeftInventory) => new()
    {
        RelistTotalExposure = exposure,
        ResaleSoldAtUtc = sold ? Now : default,
        LastTradeState = sold ? "resale:verified" : state,
        CurrentStrategicStage = sold ? StrategicStages.StrategyCompleted : stage,
    };

    /// <summary>The live record: eleven relists, six sold; the delisted one alone "missed" 72 of the 82 expected sales.</summary>
    private static List<PurchasedListing> LiveRecord() => new()
    {
        Relist(0.09, true), Relist(0.09, true), Relist(0.75, true), Relist(0.18, true), Relist(2.46, true), Relist(3.40, true),
        Relist(1.44, false), Relist(0.66, false), Relist(0.19, false), Relist(0.72, false),
        Relist(72.12, false, "resale:delisted"),
    };

    [Fact]
    public void AListingCSFloatHadTakenDownSaysNothingAboutHowFastItemsSell()
    {
        var snapshot = ExitCalibration.Compute(LiveRecord(), Now);
        // Live it read 6.0 (the limit), which asked for a discount no liquid item ever has.
        Assert.InRange(snapshot.RelistTimeMultiplier, 1.40, 1.48);
        Assert.Equal(10, snapshot.RelistEpisodes);
        Assert.Equal(6, snapshot.RelistSales);
        Assert.Equal(1, snapshot.RelistsIgnored);
        Assert.Equal(9.98, snapshot.RelistExposure, 2);
    }

    [Fact]
    public void ARelistSeenLiveUntilNearTheEndStillCounts()
    {
        var gone = Relist(3, false, "resale:delisted");
        gone.RelistConfirmedExposure = 3;
        gone.RelistConfirmedLiveUtc = Now.AddDays(-1);
        var snapshot = ExitCalibration.Compute(new[] { gone }, Now);
        Assert.Equal(2.0, snapshot.RelistTimeMultiplier, 9); // (3 + 3) / 3
        Assert.Equal(0, snapshot.RelistsIgnored);
    }

    [Fact]
    public void ALiveRelistAfterADelistedOneIsNotIgnored()
    {
        // The unit went back to the scheduler and was listed again: the old state stays on it until the next trade.
        var again = Relist(2, false, "resale:delisted", StrategicStages.WaitingForCSFloatResale);
        Assert.Equal(1, ExitCalibration.Compute(new[] { again }, Now).RelistEpisodes);
    }

    [Fact]
    public void NoSingleRelistCanPushTheMultiplierToItsLimit()
    {
        var stuck = Relist(72, false, "resale:listed", StrategicStages.WaitingForCSFloatResale);
        Assert.Equal((3 + 4) / 3.0, ExitCalibration.Compute(new[] { stuck }, Now).RelistTimeMultiplier, 9);
        // A sale after the cap is the same evidence as no sale by the cap, never less.
        var late = Relist(72, true);
        Assert.Equal((3 + 4) / 3.0, ExitCalibration.Compute(new[] { late }, Now).RelistTimeMultiplier, 9);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1.6, 1.0)]
    public void TimeSinceTheListingWasLastSeenLiveIsTakenBackWhenItIsGone(double confirmed, double modelLeft)
    {
        var p = new PurchasedListing
        {
            CurrentStrategicStage = StrategicStages.WaitingForCSFloatResale, CSFloatResaleListingID = "relist-1",
            RelistTotalExposure = 5, RelistModelExposure = 4.4, RelistConfirmedExposure = confirmed,
        };
        RelistReconciliation.Apply(RelistVerdict.BackToSale, new RelistFacts("delisted", 380, true), p, Now, 0.75, 0.02);
        Assert.Equal(confirmed, p.RelistTotalExposure, 9);
        Assert.Equal(modelLeft, p.RelistModelExposure, 9);
        Assert.Equal(Now, p.RelistExposureUpdatedUtc);
    }
}

public class ListingMemoryTests
{
    private static readonly DateTime T = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ARejectionHoldsUntilThePriceChangesOrTwoHoursPass()
    {
        var memory = new ListingMemory();
        Assert.False(memory.RejectedRecently("a", 500, T));
        memory.Rejected("a", 500, T);
        Assert.True(memory.RejectedRecently("a", 500, T.AddMinutes(119)));
        Assert.False(memory.RejectedRecently("a", 480, T.AddMinutes(1))); // cheaper now: look again
        Assert.False(memory.RejectedRecently("a", 500, T.AddMinutes(121)));
    }

    [Fact]
    public void EachThingCountsOncePerPrice()
    {
        var memory = new ListingMemory();
        Assert.True(memory.FirstTime("a", 500, "valued", T));
        Assert.False(memory.FirstTime("a", 500, "valued", T.AddHours(1)));
        Assert.True(memory.FirstTime("a", 500, "qualified", T.AddHours(1)));
        Assert.True(memory.FirstTime("a", 480, "valued", T.AddHours(2)));
        Assert.True(memory.FirstTime("a", 480, "valued", T.AddHours(27)));
    }

    [Fact]
    public void ItStaysBounded()
    {
        var memory = new ListingMemory(100);
        for (int i = 0; i < 1000; i++) memory.FirstTime("l" + i, 500, "valued", T.AddSeconds(i));
        Assert.InRange(memory.Count, 50, 100);
        Assert.False(memory.FirstTime("l999", 500, "valued", T.AddSeconds(1000))); // the newest are kept
    }
}

public class SweepPlanTests
{
    [Fact]
    public void TheLensesCoverThePriceRangeWithoutGapsOrOverlap()
    {
        var lenses = SweepPlan.Lenses(200, 1103, 40); // the live bounds: $2 to 40% of $27.58
        Assert.Equal(6, lenses.Count);
        var bands = lenses.Where(l => l.Name.EndsWith("prices")).ToList();
        Assert.Equal(200, bands[0].MinPriceCents);
        Assert.Equal(bands[0].MaxPriceCents + 1, bands[1].MinPriceCents);
        Assert.Equal(bands[1].MaxPriceCents + 1, bands[2].MinPriceCents);
        Assert.Equal(1103, bands[2].MaxPriceCents);
        Assert.Equal(300, lenses.Single(l => l.Name == "liquid").MinReferenceQuantity);
        Assert.Equal(lenses.Count, lenses.Select(l => l.Name).Distinct().Count());
    }

    [Fact]
    public void ANarrowRangeIsNotCutUpAndAnOpenOneStaysOpen()
    {
        Assert.DoesNotContain(SweepPlan.Lenses(200, 250, 40), l => l.Name.EndsWith("prices"));
        Assert.Null(SweepPlan.Lenses(200, null, 40).Last(l => l.Name.EndsWith("prices")).MaxPriceCents);
    }

    [Fact]
    public void TheFeedLeavesRoomForTheSweepsStillDue()
    {
        var now = new DateTime(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(60, SweepPlan.StillDue(now.AddHours(1), now, TimeSpan.FromMinutes(1)));
        Assert.Equal(10, SweepPlan.StillDue(now.AddMinutes(9.5), now, TimeSpan.FromMinutes(1)));
        Assert.Equal(0, SweepPlan.StillDue(now.AddMinutes(-1), now, TimeSpan.FromMinutes(1)));
        Assert.Equal(60, SweepPlan.StillDue(now.AddDays(3), now, TimeSpan.FromMinutes(1))); // a nonsense reset can't starve the feed

        // At the start of an hour with 200 searches the feed polls every ~31 s and all 60 sweeps still fit.
        var budget = new RateLimitBudget(() => now);
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.Add("x-ratelimit-limit", "200");
        response.Headers.Add("x-ratelimit-remaining", "200");
        response.Headers.Add("x-ratelimit-reset", new DateTimeOffset(now.AddHours(1)).ToUnixTimeSeconds().ToString());
        budget.Observe("listings", response);
        Assert.InRange(budget.SuggestedInterval("listings", 25 + 60, TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(5)).TotalSeconds, 30, 33);
    }
}

public class RepeatedListingTests
{
    private const string Name = "AK-47 | Redline (Field-Tested)";

    private static CSFloatListing L(int price) => CSFloatListing.FromJson(JToken.Parse(CS2Fixtures.Listing("1", Name, price, 1500, null, 500)));

    /// <summary>Sales evidence as in SnipeEngineTests; nobody bought one for <paramref name="daysSinceLastSale"/> days.</summary>
    private static FakeHttpHandler CSFloat(int daysSinceLastSale) => new((request, _) =>
    {
        string path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        if (path == $"/api/v1/history/{Name}/graph")
            return FakeHttpHandler.Json(CS2Fixtures.SalesGraph(DateTime.UtcNow, d => d >= daysSinceLastSale ? 4 : 0, 1450, days: 200));
        if (path == $"/api/v1/history/{Name}/sales")
            return FakeHttpHandler.Json(CS2Fixtures.RecentSales(DateTime.UtcNow, Enumerable.Range(0, 25).Select(i => (1430 + 10 * (i % 5), 1500, 20.0, daysSinceLastSale * 24 + i * 6.0))));
        if (path == "/api/v1/listings" && request.Method == HttpMethod.Get)
            return FakeHttpHandler.Json(CS2Fixtures.ListingPage(CS2Fixtures.Listing("1", Name, 1000, 1500, 1500), CS2Fixtures.Listing("r1", Name, 1470, 1500, 1500), CS2Fixtures.Listing("r2", Name, 1490, 1500, 1500)));
        if (path == "/api/v1/listings/buy") return FakeHttpHandler.Json("{\"message\":\"purchased\"}");
        return FakeHttpHandler.Json("{\"message\":\"unexpected\"}", HttpStatusCode.NotFound);
    });

    private static FakeHttpHandler Steam() => new((request, _) =>
        request.RequestUri!.AbsolutePath == "/market/orderbook" ? FakeHttpHandler.Json(CS2Fixtures.SteamBook(700, 750))
        : request.RequestUri.AbsolutePath == "/market/actions" ? FakeHttpHandler.Json(CS2Fixtures.SteamHistory(DateTime.UtcNow, _ => 7.5))
        : FakeHttpHandler.Json("{\"data\":{\"success\":false}}"));

    private const string Reference = "{\"AK-47 | Redline (Field-Tested)\":{\"last_24h\":9.0,\"last_7d\":9.0,\"last_30d\":9.0,\"last_90d\":9.0}}";

    [Fact]
    public async Task ARejectedListingIsNotCheckedOrCountedAgainOnEverySweep()
    {
        DateTime now = DateTime.UtcNow;
        var host = new FakeSnipeHost(CSFloat(daysSinceLastSale: 120), Steam(), Reference);
        var engine = new SnipeEngine(host, () => now);
        var cycle = new ScanCycleSummary();
        for (int sweep = 0; sweep < 6; sweep++)
        {
            await engine.ProcessListingsAsync(new[] { L(1000) }, "sweep:liquid", cycle, CancellationToken.None);
            now = now.AddMinutes(10);
        }
        Assert.Single(host.NotBought);
        Assert.Equal(5, cycle.AlreadyRejected);
        var funnel = host.Analytics.SnapshotAggregate();
        Assert.Equal((1L, 1L, 1L), (funnel.TotalEvaluated, funnel.QualifiedOpportunities, funnel.ModelChecked));

        // Klives lowers the bar: the same listing gets another look at once.
        host.Settings.Evaluation.MinimumRelistRoiPercent = 5;
        await engine.ProcessListingsAsync(new[] { L(1000) }, "sweep:liquid", cycle, CancellationToken.None);
        Assert.Equal(2, host.NotBought.Count);
        Assert.Equal(1, host.Analytics.SnapshotAggregate().ModelChecked);

        // The seller cuts the price: it is a new question.
        await engine.ProcessListingsAsync(new[] { L(900) }, "sweep:liquid", cycle, CancellationToken.None);
        Assert.Equal(3, host.NotBought.Count);
        Assert.Equal(2, host.Analytics.SnapshotAggregate().ModelChecked);
    }

    [Fact]
    public async Task ADealThatWasBlockedIsTriedAgainButCountedOnce()
    {
        var host = new FakeSnipeHost(CSFloat(daysSinceLastSale: 0), Steam(), Reference);
        host.Settings.PurchasingEnabled = false;
        var engine = new SnipeEngine(host);
        var cycle = new ScanCycleSummary();
        for (int sweep = 0; sweep < 3; sweep++)
            await engine.ProcessListingsAsync(new[] { L(1000) }, "sweep:liquid", cycle, CancellationToken.None);
        var funnel = host.Analytics.SnapshotAggregate();
        Assert.Equal((1L, 1L), (funnel.ModelConfirmed, funnel.Blocked));
        Assert.Empty(host.Purchased);

        host.Settings.PurchasingEnabled = true;
        await engine.ProcessListingsAsync(new[] { L(1000) }, "sweep:liquid", cycle, CancellationToken.None);
        Assert.Single(host.Purchased);
    }

    [Fact]
    public async Task ASweepAsksForItsOwnPartOfTheMarket()
    {
        var csfloat = new FakeHttpHandler((_, _) => FakeHttpHandler.Json("{\"data\":[]}"));
        var engine = new SnipeEngine(new FakeSnipeHost(csfloat, Steam()));
        await engine.RunSweepAsync(new SweepLens("middle prices", "highest_discount", 354, 625, 40), CancellationToken.None);
        var query = HttpUtility.ParseQueryString(new Uri(csfloat.Requests.Single().Url).Query);
        Assert.Equal(("highest_discount", "354", "625", "40"), (query["sort_by"], query["min_price"], query["max_price"], query["min_ref_qty"]));
    }
}

public class BuyingDiagnosisTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 16, 0, 0, DateTimeKind.Utc);

    /// <summary>The live state on 30 Dec: money, everything on, 274 listings checked that day and none good enough.</summary>
    private static readonly BuyingFacts Live = new()
    {
        BalanceCents = 2758, MinimumPriceCents = 200, Checked = 1900, Confirmed = 0, BestValue = -0.02, MinimumRoiPercent = 7,
        RelistTimeMultiplier = 6, LastPurchaseUtc = Now.AddDays(-8),
    };

    [Fact]
    public void ItSaysWhyNothingWasBoughtAndTellsKlivesOnce()
    {
        var diagnosis = BuyingDiagnosis.From(Live, Now);
        Assert.Equal(new[] { "nothing-good-enough", "slow-resales" }, diagnosis.Limits.Select(l => l.Key));
        Assert.True(diagnosis.Stalled);
        Assert.Equal(1103, diagnosis.MostPerItemCents);
        Assert.Contains("6.0×", diagnosis.Limits[1].Text);
        var alert = diagnosis.Alert(Live, Now);
        Assert.Equal("nothing-bought", alert!.Value.Key);
        Assert.Contains("22 Dec", alert.Value.Message);
    }

    [Fact]
    public void BuyingSwitchedOffWhileDealsGoByIsReported()
    {
        var facts = Live with { PurchasingOn = false, Confirmed = 26, Blocked = 26 };
        var diagnosis = BuyingDiagnosis.From(facts, Now);
        Assert.Equal("buying-off", diagnosis.Limits[0].Key);
        Assert.True(diagnosis.Limits[0].NeedsKlives);
        Assert.Equal("buying-off", diagnosis.Alert(facts, Now)!.Value.Key);
        // Off with nothing missed is a choice, not a problem.
        Assert.Null(BuyingDiagnosis.From(facts with { Blocked = 0 }, Now).Alert(facts with { Blocked = 0 }, Now));
    }

    [Fact]
    public void MoneyTiedUpInItemsIsNotAStall()
    {
        var facts = Live with { BalanceCents = 310, TiedUpGbp = 18.4, NextMoneyBackUtc = Now.AddDays(5), Confirmed = 4, RelistTimeMultiplier = 1.4 };
        var diagnosis = BuyingDiagnosis.From(facts, Now);
        var limit = Assert.Single(diagnosis.Limits);
        Assert.Equal("no-money", limit.Key);
        Assert.False(limit.NeedsKlives); // it comes back by itself
        Assert.Contains("4 Jan", limit.Text);
        Assert.False(diagnosis.Stalled);
        Assert.Null(diagnosis.Alert(facts, Now));
    }

    [Fact]
    public void ABotThatIsBuyingHasNothingToSay()
    {
        var facts = Live with { Confirmed = 5, RelistTimeMultiplier = 1.4, LastPurchaseUtc = Now.AddHours(-6) };
        Assert.Empty(BuyingDiagnosis.From(facts, Now).Limits);
        Assert.Null(BuyingDiagnosis.From(facts, Now).Alert(facts, Now));
    }
}

public class StartupRetryTests
{
    [Fact]
    public async Task AFailedStartIsTriedAgainWithGrowingPauses()
    {
        int attempts = 0;
        var waits = new List<double>();
        var failures = new List<int>();
        int failed = await StartupRetry.RunAsync(
            () => ++attempts <= 6 ? throw new IOException("disk busy") : Task.CompletedTask,
            (n, ex, _) => { Assert.Equal("disk busy", ex.Message); failures.Add(n); return Task.CompletedTask; },
            (delay, _) => { waits.Add(delay.TotalMinutes); return Task.CompletedTask; }, CancellationToken.None);
        Assert.Equal(6, failed);
        Assert.Equal(new double[] { 1, 2, 5, 10, 15, 15 }, waits);
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, failures);
    }

    [Fact]
    public async Task StoppingTheServiceEndsTheRetries()
    {
        using var stopped = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StartupRetry.RunAsync(
            () => { stopped.Cancel(); throw new IOException("the disk went away with it"); }, (_, _, _) => Task.CompletedTask, Task.Delay, stopped.Token));
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StartupRetry.RunAsync(
            () => throw new IOException("disk busy"), (_, _, _) => Task.CompletedTask,
            (_, ct) => { stop.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }, stop.Token));
    }
}

public class WaitingTradeReminderTests
{
    private static readonly DateTime Now = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AnOfferIsOnlyMentionedWhenNobodyAcceptedIt()
    {
        var p = new PurchasedListing { CSFloatListingID = "b1", ItemMarketHashName = "Item", CurrentStrategicStage = StrategicStages.WaitingForCSFloatTradeToBeAccepted, TimeOfSellerToSendTradeOffer = Now };
        Assert.Null(Bot.WaitingTradeReminder(p, null, Now.AddMinutes(9)));
        var reminder = Bot.WaitingTradeReminder(p, null, Now.AddMinutes(11));
        Assert.Equal("accept-offer:b1", reminder!.Value.Key);
        p.CurrentStrategicStage = StrategicStages.JustRetrieved; // the live account accepts within a minute
        Assert.Null(Bot.WaitingTradeReminder(p, null, Now.AddMinutes(11)));
    }

    [Fact]
    public void AnUnsentSaleIsBroughtUpBeforeTheDeadline()
    {
        var p = new PurchasedListing
        {
            CSFloatResaleListingID = "r1", ItemMarketHashName = "Item", CurrentStrategicStage = StrategicStages.WaitingForCSFloatResale,
            ResaleSoldAtUtc = Now, LastTradeState = "resale:pending", CSFloatResalePriceCents = 602,
        };
        var unsent = JObject.Parse("{\"state\":\"pending\",\"steam_offer\":{\"state\":0}}");
        Assert.Null(Bot.WaitingTradeReminder(p, unsent, Now.AddMinutes(60)));
        Assert.Contains("40 minutes", Bot.WaitingTradeReminder(p, unsent, Now.AddMinutes(80))!.Value.Message);
        Assert.Null(Bot.WaitingTradeReminder(p, unsent, Now.AddMinutes(121)));
        Assert.Null(Bot.WaitingTradeReminder(p, null, Now.AddMinutes(80))); // the trade was not read: say nothing
        var sent = JObject.Parse("{\"state\":\"pending\",\"steam_offer\":{\"state\":2,\"sent_at\":\"2026-12-30T12:20:00Z\"}}");
        Assert.Null(Bot.WaitingTradeReminder(p, sent, Now.AddMinutes(80)));
    }
}

public class BalanceCopyTests
{
    [Fact]
    public async Task TheSavedCopyIsUsedOnlyWhenItIsWhole()
    {
        string path = Path.Combine(Path.GetTempPath(), $"cs2-balance-{Guid.NewGuid():N}.json");
        try
        {
            Assert.Null(await Scanalytics.ReadBalanceCopyAsync(path));
            var days = Enumerable.Range(0, 3).Select(d => new CSFloatAndSteamBalance { CSFloatUsableBalanceInPounds = d, DateTimeOfBalanceRecord = new DateTime(2026, 12, 28 - d) }).ToList();
            await File.WriteAllTextAsync(path, JsonConvert.SerializeObject(days));
            var read = await Scanalytics.ReadBalanceCopyAsync(path);
            Assert.Equal(new double[] { 2, 1, 0 }, read!.Select(b => b.CSFloatUsableBalanceInPounds)); // oldest first
            await File.WriteAllTextAsync(path, "[{\"CSFloatUsable");
            Assert.Null(await Scanalytics.ReadBalanceCopyAsync(path));
            await File.WriteAllTextAsync(path, "[]");
            Assert.Null(await Scanalytics.ReadBalanceCopyAsync(path));
        }
        finally { File.Delete(path); }
    }
}
