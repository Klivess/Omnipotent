using Omnipotent.Services.CS2ArbitrageBot.CSFloat;
using Omnipotent.Services.CS2ArbitrageBot.Engine;
using Omnipotent.Services.CS2ArbitrageBot.Steam;
using System.Net;
using System.Web;
using static Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs.Scanalytics;

namespace Omnipotent.Tests.CS2ArbitrageBot;

/// <summary>Records what the exit manager does instead of trading.</summary>
internal sealed class FakeExitHost : IExitHost
{
    public FakeExitHost(FakeHttpHandler csfloat, FakeHttpHandler steam)
    {
        var client = new CSFloatWrapper(null, new HttpClient(csfloat));
        var market = new SteamMarketClient(() => null, _ => null, TimeSpan.FromMilliseconds(1), handler: steam);
        ExitSignals = new ExitSignalsProvider(client, market);
    }

    public ExitSignalsProvider ExitSignals { get; }
    public EngineSettings Settings { get; } = new();
    public double GbpPerUsd { get; set; } = 0.75;
    public double ConversionCoefficient { get; set; } = 0.66;
    public MarketDriftModel MarketModel { get; } = new();
    public ExitCalibrationSnapshot ExitCalibration { get; set; } = ExitCalibrationSnapshot.Neutral;
    public ExitEnvironment ExitEnvironment { get; set; } = ExitEnvironment.Default;
    public string? OwnSteamId { get; set; } = "76561190000000002";
    public bool SendsSales { get; set; }
    public Action? OnInspect { get; set; }
    public bool Tradable { get; set; } = true;
    public List<(string Action, int Price)> Actions { get; } = new();
    public List<string> Notifications { get; } = new();
    public List<string> Alerts { get; } = new();
    public int Saves { get; private set; }

    /// <summary>What the next Steam listing attempt returns (listed by default).</summary>
    public SteamSellResult SteamResult { get; set; } = SteamSellResult.Ok();

    /// <summary>When set, a Steam listing waits on it (plays Klives not having confirmed it in the Steam app yet).</summary>
    public TaskCompletionSource? SteamConfirmation { get; set; }

    public async Task<SteamSellResult> SellOnSteamAsync(PurchasedListing position, int pricePence)
    {
        Actions.Add(("steam", pricePence));
        if (SteamConfirmation != null) await SteamConfirmation.Task;
        if (SteamResult.Listed) position.CurrentStrategicStage = StrategicStages.WaitingForMarketSaleOnSteam;
        return SteamResult;
    }

    /// <summary>When set, listing on CSFloat throws it (a refusal, a rate limit, a lost answer).</summary>
    public Exception? ListException { get; set; }

    public Task<string?> ListOnCSFloatAsync(PurchasedListing position, int priceCents, CancellationToken ct)
    {
        if (ListException != null) return Task.FromException<string?>(ListException);
        if (!Tradable) return Task.FromResult<string?>(null);
        Actions.Add(("list", priceCents));
        return Task.FromResult<string?>("relist-1");
    }

    /// <summary>False plays CSFloat refusing the change (live: 422 "you can only modify listed contracts").</summary>
    public bool RepriceAccepted { get; set; } = true;

    public Task<bool> RepriceOnCSFloatAsync(PurchasedListing position, int priceCents, CancellationToken ct)
    {
        Actions.Add(("reprice", priceCents));
        return Task.FromResult(RepriceAccepted);
    }

    public Task DelistFromCSFloatAsync(PurchasedListing position, CancellationToken ct)
    {
        Actions.Add(("delist", 0));
        return Task.CompletedTask;
    }

    /// <summary>What CSFloat and the inventory say became of a relist (unknown by default: nothing settles).</summary>
    public RelistFacts Relist { get; set; } = RelistFacts.Unknown;
    public int Inspections { get; private set; }

    public Task<RelistFacts> InspectRelistAsync(PurchasedListing position, CancellationToken ct)
    {
        Inspections++;
        OnInspect?.Invoke();
        return Task.FromResult(Relist);
    }

    /// <summary>Sales handed to the background; the fakes above complete at once, so each has run by the time it returns.</summary>
    public List<Task> BackgroundSales { get; } = new();
    public bool SaleClaimFree { get; set; } = true;

    public bool TryStartSale(PurchasedListing position, Func<Task> sale)
    {
        if (!SaleClaimFree) return false;
        BackgroundSales.Add(sale());
        return true;
    }

    public Task SaveAsync(PurchasedListing position) { Saves++; return Task.CompletedTask; }
    public Task NotifyAsync(PurchasedListing position, string title, string message) { Notifications.Add(title + ": " + message); return Task.CompletedTask; }
    public Task AlertAsync(string key, string title, string message) { Alerts.Add(title + ": " + message); return Task.CompletedTask; }
    public void Log(string message) { }
}

public class ExitManagerTests
{
    private const string Item = "Sticker | Test (Holo) | Cologne 2026";
    private static readonly DateTime T0 = DateTime.UtcNow;

    private static string QpName(HttpRequestMessage request) =>
        (string)Newtonsoft.Json.Linq.JArray.Parse(HttpUtility.ParseQueryString(request.RequestUri!.Query)["qp"]!)[1]!;

    /// <summary>A liquid sticker worth $4 on CSFloat: ~3 sales a day at 0.93–0.99 of value, rivals from $3.88.</summary>
    private static FakeHttpHandler CSFloat(bool historyAvailable = true) => new((request, _) =>
    {
        string path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        if (!historyAvailable && (path.StartsWith("/api/v1/history/") || path == "/api/v1/listings"))
            return FakeHttpHandler.Json("{\"message\":\"internal\"}", HttpStatusCode.InternalServerError);
        if (path == $"/api/v1/history/{Item}/graph") return FakeHttpHandler.Json(CS2Fixtures.SalesGraph(T0, _ => 3, 384));
        if (path == $"/api/v1/history/{Item}/sales")
            return FakeHttpHandler.Json(CS2Fixtures.RecentSales(T0, Enumerable.Range(0, 30).Select(i => (372 + 4 * (i % 7), 400, 14.0, i * 8.0))));
        if (path == "/api/v1/listings" && request.Method == HttpMethod.Get)
        {
            Assert.Equal(Item, HttpUtility.ParseQueryString(request.RequestUri.Query)["market_hash_name"]);
            return FakeHttpHandler.Json(CS2Fixtures.ListingPage(
                CS2Fixtures.Listing("r1", Item, 388, 400, 400, floatValue: null),
                CS2Fixtures.Listing("r2", Item, 396, 400, 400, floatValue: null),
                CS2Fixtures.Listing("r3", Item, 404, 400, 400, floatValue: null)));
        }
        return FakeHttpHandler.Json("{\"message\":\"unexpected\"}", HttpStatusCode.NotFound);
    });

    /// <summary>Steam pays far less for it: £2.60 buy order (≈£1.49 back on CSFloat at k = 0.66).</summary>
    private static FakeHttpHandler Steam(int bid = 260) => new((request, _) =>
    {
        if (request.RequestUri!.AbsolutePath == "/market/orderbook") return FakeHttpHandler.Json(CS2Fixtures.SteamBook(bid, bid + 30));
        if (request.RequestUri.AbsolutePath == "/market/actions") return FakeHttpHandler.Json(CS2Fixtures.SteamHistory(T0, _ => 2.9));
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

    [Fact]
    public async Task MissingCSFloatEvidencePostponesTheSaleInsteadOfDumpingItOnSteam()
    {
        var host = new FakeExitHost(CSFloat(historyAvailable: false), Steam());
        var manager = new ExitManager(host, () => T0);
        var p = Position();

        Assert.Equal("deferred", await manager.RunSaleAsync(p, CancellationToken.None));
        Assert.Empty(host.Actions);
        Assert.Equal(1, p.SaleDeferrals);
        Assert.True(p.SaleDeferredUntilUtc > T0);
        Assert.Equal(0, p.SaleAttempts);

        // After a day of failed attempts it decides with what it has rather than never.
        p.SaleDeferrals = ExitManager.MaxSaleDeferrals;
        string outcome = await manager.RunSaleAsync(p, CancellationToken.None);
        Assert.NotEqual("deferred", outcome);
        Assert.Single(host.Actions);
    }

    [Fact]
    public async Task ItRelistsAtTheModelsPriceAndOpensAnEvidenceWindow()
    {
        var host = new FakeExitHost(CSFloat(), Steam());
        var manager = new ExitManager(host, () => T0);
        var p = Position();

        Assert.Equal("relist", await manager.RunSaleAsync(p, CancellationToken.None));
        var (action, price) = Assert.Single(host.Actions);
        Assert.Equal("list", action);
        Assert.InRange(price, 360, 412);
        Assert.Equal(StrategicStages.WaitingForCSFloatResale, p.CurrentStrategicStage);
        Assert.Equal("relist-1", p.CSFloatResaleListingID);
        Assert.Equal(price, p.CSFloatResalePriceCents);
        Assert.True(p.RelistBaseDaysToSell > 0);
        Assert.Equal(T0, p.ListedOnCSFloatAtUtc);
        Assert.InRange(p.NextExitReviewUtc, T0.AddHours(2), T0.AddHours(12));
        var decision = Assert.Single(p.ExitHistory);
        Assert.Equal("sale", decision.Stage);
        Assert.Equal("relist", decision.Action);
        Assert.Equal(400, decision.ObservedAnchorCents);
        Assert.True(decision.SalesPerDay > 2);
        Assert.Contains("listed at", host.Notifications.Single());
    }

    [Fact]
    public async Task AnItemStillTradeLockedIsRetriedSoonWithoutBurningASaleAttempt()
    {
        var host = new FakeExitHost(CSFloat(), Steam()) { Tradable = false };
        var p = Position(); // protection lifted an hour ago, but CSFloat's inventory still says not tradable
        Assert.Equal("not tradable", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(StrategicStages.JustRetrieved, p.CurrentStrategicStage);
        Assert.Empty(p.ExitHistory);
        Assert.Equal(0, p.SaleAttempts);
        Assert.Equal(T0 + ExitManager.NotTradableRetry, p.SaleDeferredUntilUtc);
        Assert.Empty(host.Alerts);

        // Two days after it should have unlocked something else is locking it: a person should look.
        Assert.Equal("not tradable", await new ExitManager(host, () => T0.AddDays(2)).RunSaleAsync(p, CancellationToken.None));
        Assert.Contains(host.Alerts, a => a.Contains("still trade-locked"));
        Assert.Equal(0, p.SaleAttempts);
    }

    [Fact]
    public async Task WhileAwayTheSaleWaitsForTheBetterRelistAndReviewsNeitherActNorCountTime()
    {
        var host = new FakeExitHost(CSFloat(), Steam()) { ExitEnvironment = ExitEnvironment.Default with { CSFloatSellingPaused = true } };
        var p = Position();
        // Relisting is the better exit but cannot sell while away: wait instead of dumping on Steam.
        Assert.Equal("paused", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Empty(host.Actions);
        Assert.Equal(T0 + ExitManager.PausedRetry, p.SaleDeferredUntilUtc);

        host.ExitEnvironment = ExitEnvironment.Default;
        Assert.Equal("relist", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));

        host.ExitEnvironment = ExitEnvironment.Default with { CSFloatSellingPaused = true };
        Assert.Equal("paused", await new ExitManager(host, () => T0.AddDays(10)).ReviewListingAsync(p, CancellationToken.None));
        Assert.Single(host.Actions);                // only the listing itself
        Assert.Equal(0, p.RelistTotalExposure);     // ten hidden days are no evidence against the price
        Assert.Equal(T0.AddDays(10), p.RelistExposureUpdatedUtc);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("the login needs approving")]
    public async Task WithTheSteamExitOffTheItemIsRelistedEvenWhenSteamPaysMore(string? steamProblem)
    {
        var host = new FakeExitHost(CSFloat(), Steam(bid: 600)) { ExitEnvironment = ExitEnvironment.Default with { SteamUnavailableReason = steamProblem } };
        host.Settings.Evaluation.AllowSteamExit = false;
        var p = Position();
        Assert.Equal("relist", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal("list", Assert.Single(host.Actions).Action);

        // Nor does a review withdraw the relist to sell it on Steam.
        Assert.NotEqual("steam", await new ExitManager(host, () => T0.AddDays(1)).ReviewListingAsync(p, CancellationToken.None));
        Assert.DoesNotContain(host.Actions, a => a.Action is "steam" or "delist");
    }

    [Fact]
    public async Task WithBothExitsOffTheItemIsHeldWithoutCountingAFailedSale()
    {
        var host = new FakeExitHost(CSFloat(), Steam());
        host.Settings.Evaluation.AllowSteamExit = false;
        host.Settings.Evaluation.AllowRelistExit = false;
        var p = Position();
        Assert.Equal("paused", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Empty(host.Actions);
        Assert.Equal(0, p.SaleAttempts);
        Assert.Equal(T0 + ExitManager.DeferralDelay, p.SaleDeferredUntilUtc);
    }

    [Fact]
    public async Task ALapsedSteamLoginParksTheSaleWithoutCountingItThenTakesTheRelist()
    {
        // Steam pays well here (£6 buy order), so it is the better exit — but the bot's Steam login needs approving.
        var host = new FakeExitHost(CSFloat(), Steam(bid: 600)) { ExitEnvironment = ExitEnvironment.Default with { SteamUnavailableReason = "the login needs approving" } };
        var p = Position();

        Assert.Equal("waiting for steam login", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Empty(host.Actions);
        Assert.Equal(0, p.SaleAttempts);
        Assert.Equal(T0, p.WaitingForSteamLoginSinceUtc);
        Assert.Equal(T0 + ExitManager.SteamLoginRetry, p.SaleDeferredUntilUtc);

        // Still down a day later: keep waiting, still nothing counted.
        Assert.Equal("waiting for steam login", await new ExitManager(host, () => T0.AddDays(1)).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(T0, p.WaitingForSteamLoginSinceUtc);
        Assert.Equal(0, p.SaleAttempts);

        // After two days holding costs more than the gap: the relist is taken.
        Assert.Equal("relist", await new ExitManager(host, () => T0 + ExitManager.SteamOutageRelistAfter).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal("list", host.Actions.Single().Action);
        Assert.Equal(default, p.WaitingForSteamLoginSinceUtc);
    }

    [Fact]
    public async Task OutagesWhileListingOnSteamAreGivenBackAndRealFailuresAreCountedWithTheirReason()
    {
        var host = new FakeExitHost(CSFloat(), Steam(bid: 600)) { SteamResult = new SteamSellResult(SteamSellOutcome.LoginUnavailable, "Steam rejected the saved login") };
        var p = Position();

        Assert.Equal("waiting for steam login", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(0, p.SaleAttempts);
        Assert.Equal(default, p.LastSaleAttemptUtc);
        Assert.Equal(T0, p.WaitingForSteamLoginSinceUtc);

        host.SteamResult = new SteamSellResult(SteamSellOutcome.InventoryUnavailable, "Steam's inventory answered 500");
        Assert.Equal("steam unavailable", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(0, p.SaleAttempts);
        Assert.Equal(T0 + ExitManager.SteamInventoryRetry, p.SaleDeferredUntilUtc);

        host.SteamResult = new SteamSellResult(SteamSellOutcome.NotInInventory, "not in the Steam inventory");
        Assert.Equal("failed", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(1, p.SaleAttempts);
        Assert.Equal(T0, p.LastSaleAttemptUtc);
        Assert.Equal("not in the Steam inventory", p.LastSaleFailure);

        host.SteamResult = SteamSellResult.Ok();
        Assert.Equal("steam", await new ExitManager(host, () => T0.AddHours(6)).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal("", p.LastSaleFailure);
        Assert.Equal(default, p.WaitingForSteamLoginSinceUtc);
        Assert.All(host.Actions, a => Assert.Equal("steam", a.Action));
        Assert.Empty(host.Alerts);
    }

    [Fact]
    public async Task AFreshListingIsKeptAndAStaleOneIsActedOn()
    {
        var host = new FakeExitHost(CSFloat(), Steam());
        var p = Position();
        await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None);
        int listed = p.CSFloatResalePriceCents;

        Assert.Equal("keep", await new ExitManager(host, () => T0.AddHours(3)).ReviewListingAsync(p, CancellationToken.None));
        Assert.Single(host.Actions); // only the original listing

        // Ten days without a sale on an item that sells several times a day.
        string outcome = await new ExitManager(host, () => T0.AddDays(10)).ReviewListingAsync(p, CancellationToken.None);
        Assert.Contains(outcome, new[] { "reprice", "steam" });
        Assert.True(p.RelistTotalExposure > 5);
        if (outcome == "reprice")
        {
            Assert.True(p.CSFloatResalePriceCents < listed);
            Assert.Equal(("reprice", p.CSFloatResalePriceCents), host.Actions[^1]);
            Assert.True(p.RelistModelExposure < p.RelistTotalExposure); // only the evidence that bears on the new price carries over
        }
        else
        {
            Assert.Equal(("delist", 0), host.Actions[^2]);
            Assert.Equal("steam", host.Actions[^1].Action);
        }
    }

    [Fact]
    public async Task ARefusedRepriceBacksOffInsteadOfRetryingEveryReview()
    {
        // Steam pays so little that re-pricing the relist is the only sensible move.
        var host = new FakeExitHost(CSFloat(), Steam(bid: 60));
        var p = Position();
        await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None);
        int listed = p.CSFloatResalePriceCents;
        host.RepriceAccepted = false;

        DateTime review = T0.AddDays(10);
        Assert.Equal("failed", await new ExitManager(host, () => review).ReviewListingAsync(p, CancellationToken.None));
        Assert.Equal(listed, p.CSFloatResalePriceCents);
        Assert.Equal(0, p.RelistRepriceCount);
        // Live, a refused change was retried by the 10-minute review loop 107 times a day.
        Assert.Equal(review + ExitManager.FailedChangeRetry, p.NextExitReviewUtc);
    }

    [Fact]
    public async Task InAdviceOnlyModeAStaleListingRaisesAnAlertButIsNotTouched()
    {
        var host = new FakeExitHost(CSFloat(), Steam());
        var p = Position();
        await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None);
        host.Settings.AutoManageRelists = false;

        Assert.Equal("keep", await new ExitManager(host, () => T0.AddDays(10)).ReviewListingAsync(p, CancellationToken.None));
        Assert.Single(host.Actions);
        Assert.Contains(host.Alerts, a => a.Contains("relist advice"));
        // Ten days on an item that sells several times a day: someone should check the listing itself.
        Assert.Contains(host.Alerts, a => a.Contains("relist overdue"));
    }

    [Fact]
    public async Task AReviewWithoutCSFloatEvidenceNeverTouchesTheListing()
    {
        var p = Position();
        await new ExitManager(new FakeExitHost(CSFloat(), Steam()), () => T0).RunSaleAsync(p, CancellationToken.None);

        // Ten days later the CSFloat history is unavailable: the pessimistic proxies must not trigger a delist.
        var blind = new FakeExitHost(CSFloat(historyAvailable: false), Steam(bid: 380));
        Assert.Equal("deferred", await new ExitManager(blind, () => T0.AddDays(10)).ReviewListingAsync(p, CancellationToken.None));
        Assert.Empty(blind.Actions);
        Assert.Equal(StrategicStages.WaitingForCSFloatResale, p.CurrentStrategicStage);
        Assert.Equal(T0.AddDays(10).AddHours(1), p.NextExitReviewUtc);
    }

    [Fact]
    public async Task AListingABuyerHasAlreadyBoughtIsLeftAlone()
    {
        var host = new FakeExitHost(CSFloat(), Steam());
        var p = Position();
        await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None);
        p.LastTradeState = "resale:pending";
        Assert.Equal("skip", await new ExitManager(host, () => T0.AddDays(10)).ReviewListingAsync(p, CancellationToken.None));
        Assert.Single(host.Actions);
    }

    [Fact]
    public async Task AListingIsLeftAlone_WhileTheLastBuyersOfferMayStillBeOpen()
    {
        var host = new FakeExitHost(CSFloat(), Steam());
        var p = Position();
        await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None);
        p.LastTradeState = "resale:cancelled";
        (p.DeliveryTradeId, p.DeliveryOfferId, p.DeliveryConfirmedUtc) = ("9001", "7001", T0);
        Assert.Equal("skip", await new ExitManager(host, () => T0.AddDays(10)).ReviewListingAsync(p, CancellationToken.None));
        Assert.Single(host.Actions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // its trade shows up while CSFloat is being asked
    public async Task ASaleThatIsBeingDelivered_IsNotSettledByAnyoneElse(bool meanwhile)
    {
        var (host, p) = await RelistedPosition();
        host.Relist = new RelistFacts("sold", 380, UnitInInventory: false);
        if (meanwhile) host.OnInspect = () => p.LastTradeState = "resale:pending";
        else p.LastTradeState = "resale:pending";
        Assert.Null(await new ExitManager(host, () => T0.AddHours(1)).SettleRelistAsync(p, T0.AddHours(1), CancellationToken.None));
        Assert.Equal((StrategicStages.WaitingForCSFloatResale, "resale:pending"), (p.CurrentStrategicStage, p.LastTradeState));
        Assert.Empty(host.Alerts);
    }

    [Fact]
    public async Task ASaleWithoutATradeYet_IsLeftToTheBotFirst_AndIsKlivesAtTheNextLook()
    {
        var (host, p) = await RelistedPosition();
        host.SendsSales = true;
        host.Relist = new RelistFacts("sold", 380, UnitInInventory: true);
        DateTime first = T0.AddHours(1);
        Assert.Equal("sold", await new ExitManager(host, () => first).SettleRelistAsync(p, first, CancellationToken.None));
        Assert.Empty(host.Alerts);
        Assert.Equal(first + ExitManager.TradeShowsUpWithin, p.NextExitReviewUtc);
        for (int i = 0; i < 2; i++)
        {
            DateTime next = p.NextExitReviewUtc;
            Assert.Equal("sold", await new ExitManager(host, () => next).ReviewListingAsync(p, CancellationToken.None));
            Assert.Contains("send the trade", Assert.Single(host.Alerts));
        }
    }

    [Theory]
    [InlineData("delisted", "relist-gone")]
    [InlineData("listed", null)]
    public async Task AfterACancelledSale_CSFloatIsAskedOnceWhetherTheListingIsUp(string state, string? outcome)
    {
        var (host, p) = await RelistedPosition();
        (p.LastTradeState, p.ResaleTradeId) = ("resale:cancelled", "9001");
        host.Relist = new RelistFacts(state, 380, UnitInInventory: true);
        host.Settings.AutoManageRelists = false;
        string result = await new ExitManager(host, () => T0.AddHours(1)).ReviewListingAsync(p, CancellationToken.None);
        if (outcome != null) { Assert.Equal(outcome, result); return; }
        Assert.Equal(1, host.Inspections);
        await new ExitManager(host, () => T0.AddHours(2)).ReviewListingAsync(p, CancellationToken.None);
        Assert.Equal(1, host.Inspections);
    }

    [Fact]
    public async Task ANewListing_LeavesTheLastSalesDeliveryBehind()
    {
        var host = new FakeExitHost(CSFloat(), Steam());
        var p = Position(); // sold and delivered, then the trade was reversed and the item came back
        (p.ResaleTradeId, p.DeliveryTradeId, p.DeliveryOfferId, p.DeliveryAcceptedUtc, p.DeliveryProblem) = ("9001", "9001", "7001", T0.AddDays(-1), "x");
        Assert.Equal("relist", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(("", "", "", default, ""), (p.ResaleTradeId, p.DeliveryTradeId, p.DeliveryOfferId, p.DeliveryAcceptedUtc, p.DeliveryProblem));
    }

    // ── Relists the bot can no longer follow (live 2026-11-13: one sat 25 days, re-price refused 14 times in 13.7 h) ──

    /// <summary>Relists the unit at T0 and returns it with Steam paying so little that the review wants a re-price.</summary>
    private static async Task<(FakeExitHost Host, PurchasedListing P)> RelistedPosition()
    {
        var host = new FakeExitHost(CSFloat(), Steam(bid: 60));
        var p = Position();
        await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None);
        Assert.Equal(StrategicStages.WaitingForCSFloatResale, p.CurrentStrategicStage);
        host.Actions.Clear();
        host.Notifications.Clear();
        return (host, p);
    }

    [Fact]
    public async Task ARefusedRepriceOfADelistedRelistHandsTheUnitBackToTheSaleScheduler()
    {
        var (host, p) = await RelistedPosition();
        host.RepriceAccepted = false;
        host.Relist = new RelistFacts("delisted", 380, UnitInInventory: true);

        DateTime review = T0.AddDays(10);
        Assert.Equal("relist-gone", await new ExitManager(host, () => review).ReviewListingAsync(p, CancellationToken.None));
        Assert.Equal(StrategicStages.JustRetrieved, p.CurrentStrategicStage);
        Assert.Equal("", p.CSFloatResaleListingID);
        Assert.Equal(review, p.PredictedTimeToBeResoldOnSteam); // due for the sale scheduler at once
        Assert.Contains("relist-1", p.Notes);                     // the old listing id is kept in the notes
        Assert.Contains(host.Notifications, n => n.Contains("no longer up"));
    }

    [Fact]
    public async Task AnOverdueRelistCSFloatShowsSoldAndGoneClosesWithTheInferredProfit()
    {
        var (host, p) = await RelistedPosition();
        p.RelistTotalExposure = 54; // the live position: "should have sold ~54 times by now"
        host.Relist = new RelistFacts("sold", 294, UnitInInventory: false);

        Assert.Equal("completed", await new ExitManager(host, () => T0.AddDays(25)).ReviewListingAsync(p, CancellationToken.None));
        Assert.Equal(StrategicStages.StrategyCompleted, p.CurrentStrategicStage);
        Assert.Equal(RelistReconciliation.InferredDeliveredState, p.LastTradeState);
        Assert.Equal(294, p.CSFloatResalePriceCents);
        // $2.94 less the 2% fee at £0.75/$ = £2.16, bought for £2.50.
        Assert.InRange(p.ActualAbsoluteProfitInPounds, -0.35f, -0.33f);
        Assert.Empty(host.Actions);                                     // nothing re-priced
        Assert.DoesNotContain(host.Alerts, a => a.Contains("relist overdue")); // settled, so no "check the listing" alert
    }

    [Fact]
    public async Task AnOverdueRelistCSFloatStillShowsAsListedIsStillAlerted()
    {
        var (host, p) = await RelistedPosition();
        p.RelistTotalExposure = 20;
        host.Relist = new RelistFacts("listed", 380, UnitInInventory: null);

        await new ExitManager(host, () => T0.AddDays(10)).ReviewListingAsync(p, CancellationToken.None);
        Assert.Equal(StrategicStages.WaitingForCSFloatResale, p.CurrentStrategicStage);
        Assert.Contains(host.Alerts, a => a.Contains("relist overdue"));
    }

    [Fact]
    public async Task CSFloatIsAskedEarlyWhetherTheListingIsStillLive()
    {
        var (host, p) = await RelistedPosition();
        host.Relist = new RelistFacts("listed", 380, UnitInInventory: null);
        host.Settings.AutoManageRelists = false;

        // Well before it is overdue (8 expected sales), after about two of them.
        DateTime first = T0.AddDays(2 * p.RelistBaseDaysToSell);
        await new ExitManager(host, () => first).ReviewListingAsync(p, CancellationToken.None);
        Assert.Equal(1, host.Inspections);
        Assert.Equal(first, p.RelistConfirmedLiveUtc);
        Assert.Equal(p.RelistTotalExposure, p.RelistConfirmedExposure);
        Assert.DoesNotContain(host.Alerts, a => a.Contains("relist overdue"));
        double seenLive = p.RelistTotalExposure;

        // Nothing new to ask a moment later; gone by the next check: the time nobody could have bought it is taken back.
        await new ExitManager(host, () => first.AddMinutes(5)).ReviewListingAsync(p, CancellationToken.None);
        Assert.Equal(1, host.Inspections);
        host.Relist = new RelistFacts("delisted", 380, UnitInInventory: true);
        Assert.Equal("relist-gone", await new ExitManager(host, () => first.AddDays(10)).ReviewListingAsync(p, CancellationToken.None));
        Assert.Equal(seenLive, p.RelistTotalExposure, 9);
    }

    [Fact]
    public async Task UnreadableFactsNeverSettleAPosition()
    {
        var (host, p) = await RelistedPosition();
        host.RepriceAccepted = false; // facts stay Unknown
        DateTime review = T0.AddDays(10);
        Assert.Equal("failed", await new ExitManager(host, () => review).ReviewListingAsync(p, CancellationToken.None));
        Assert.Equal(StrategicStages.WaitingForCSFloatResale, p.CurrentStrategicStage);
        Assert.Equal("relist-1", p.CSFloatResaleListingID);
        Assert.Equal(review + ExitManager.FailedChangeRetry, p.NextExitReviewUtc);
        Assert.Equal(1, host.Inspections);
    }

    [Fact]
    public async Task ASaleWhoseTradeIsNeverSeenIsCheckedUntilTheUnitLeavesOrTheSaleLapses()
    {
        var (host, p) = await RelistedPosition();
        host.RepriceAccepted = false;
        host.Relist = new RelistFacts("sold", 380, UnitInInventory: true);

        DateTime first = T0.AddDays(10);
        Assert.Equal("sold", await new ExitManager(host, () => first).ReviewListingAsync(p, CancellationToken.None));
        Assert.Equal(RelistReconciliation.InferredSoldState, p.LastTradeState);
        Assert.Equal(first, p.ResaleSoldAtUtc);
        Assert.Contains(host.Alerts, a => a.Contains("send the trade"));
        Assert.Equal(first + RelistReconciliation.SoldRecheck, p.NextExitReviewUtc);

        // Six hours on, still in the inventory: the trade may still be pending; nothing changes and nothing is re-priced.
        host.Actions.Clear();
        Assert.Equal("sold", await new ExitManager(host, () => first.AddHours(6)).ReviewListingAsync(p, CancellationToken.None));
        Assert.Equal(StrategicStages.WaitingForCSFloatResale, p.CurrentStrategicStage);
        Assert.Empty(host.Actions);

        // Two days on and the unit never left: the buyer's purchase fell through, so the unit is sold again.
        Assert.Equal("relist-gone", await new ExitManager(host, () => first.AddDays(2)).ReviewListingAsync(p, CancellationToken.None));
        Assert.Equal(StrategicStages.JustRetrieved, p.CurrentStrategicStage);
        Assert.Equal(default, p.ResaleSoldAtUtc);
    }

    [Fact]
    public async Task AnInferredSaleThatLeavesTheInventoryCompletes()
    {
        var (host, p) = await RelistedPosition();
        host.RepriceAccepted = false;
        host.Relist = new RelistFacts("sold", 380, UnitInInventory: true);
        await new ExitManager(host, () => T0.AddDays(10)).ReviewListingAsync(p, CancellationToken.None);

        host.Relist = new RelistFacts("sold", 380, UnitInInventory: false);
        Assert.Equal("completed", await new ExitManager(host, () => T0.AddDays(10).AddHours(6)).ReviewListingAsync(p, CancellationToken.None));
        Assert.Equal(StrategicStages.StrategyCompleted, p.CurrentStrategicStage);
        Assert.True(p.ActualAbsoluteProfitInPounds > 0);
    }

    [Theory]
    [InlineData(null, null, RelistVerdict.Unknown)]
    [InlineData("listed", null, RelistVerdict.StillListed)]
    [InlineData("LISTED", true, RelistVerdict.StillListed)]
    [InlineData("sold", null, RelistVerdict.SoldAwaitingTrade)]
    [InlineData("sold", true, RelistVerdict.SoldAwaitingTrade)]
    [InlineData("sold", false, RelistVerdict.SoldAndDelivered)]
    [InlineData("delisted", true, RelistVerdict.BackToSale)]
    [InlineData("refunded", true, RelistVerdict.BackToSale)]
    [InlineData("missing", false, RelistVerdict.LeftInventory)]
    [InlineData("delisted", null, RelistVerdict.Unknown)] // never settle on half the facts
    public void TheVerdictNeedsBothTheListingAndTheInventory(string? state, bool? inInventory, RelistVerdict expected)
    {
        var p = Position();
        Assert.Equal(expected, RelistReconciliation.Decide(new RelistFacts(state, null, inInventory), p, T0));
    }
}
