using Newtonsoft.Json.Linq;
using Omnipotent.Services.CS2ArbitrageBot.CSFloat;
using Omnipotent.Services.CS2ArbitrageBot.Engine;
using Omnipotent.Services.CS2ArbitrageBot.Steam;
using Omnipotent.Tests.CS2ArbitrageBot;
using System.Net;
using static Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs.Scanalytics;

namespace Omnipotent.Tests.AuditFixes.P027_CS2ArbitrageBot;

public class CS2AuditFixTests
{
    private const string Item = "AK-47 | Redline (Field-Tested)";

    private static CSFloatListing L(string id, string name, int price, int? basePrice) =>
        CSFloatListing.FromJson(JToken.Parse(CS2Fixtures.Listing(id, name, price, basePrice)));

    private static SteamOrderBook OldBook(string name, int buy, int sell, TimeSpan age) =>
        SteamOrderBook.ParseOrderbookResponse(CS2Fixtures.SteamBook(buy, sell), name, (m, c) => SteamCurrency.ToGbpPence(m, c, null), DateTime.UtcNow - age)!;

    private static int Buys(FakeHttpHandler csfloat) => csfloat.Count(url => url.EndsWith("/listings/buy"));

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.True(condition());
    }

    // ── I0995: the pre-purchase re-check never falls back to an old book ──

    [Fact]
    public async Task ACriticalLookupNeverReturnsAnOldBook()
    {
        var steam = new FakeHttpHandler((_, _) => FakeHttpHandler.Json("{}", HttpStatusCode.BadGateway));
        var market = new SteamMarketClient(() => null, _ => null, TimeSpan.FromMilliseconds(1), handler: steam);
        market.Seed(new[] { OldBook("Good", 1200, 1250, TimeSpan.FromHours(20)) });

        Assert.Null(await market.GetOrderBookAsync("Good", TimeSpan.FromSeconds(90), RequestPriority.Critical));
        // Background work still gets the last known book, flagged by its age.
        Assert.NotNull(await market.GetOrderBookAsync("Good", TimeSpan.FromMinutes(15), RequestPriority.Low));
    }

    [Fact]
    public async Task AFailedRecheckDoesNotBuyOnTheOldSteamPrice()
    {
        var csfloat = new FakeHttpHandler((_, _) => FakeHttpHandler.Json("{\"message\":\"purchased\"}"));
        var steam = new FakeHttpHandler((_, _) => FakeHttpHandler.Json("{}", HttpStatusCode.BadGateway));
        var host = new FakeSnipeHost(csfloat, steam);
        var old = OldBook("Good", 1200, 1250, TimeSpan.FromHours(20));
        host.SteamMarket.Seed(new[] { old });
        var engine = new SnipeEngine(host);
        var listing = L("g", "Good", 1000, null);
        var evaluation = OpportunityEvaluator.Evaluate(listing, old, 0.9, 0.75, host.Settings.Evaluation, DateTime.UtcNow, "test");
        Assert.True(evaluation.ShouldBuy);

        Assert.False(await engine.TryBuyAsync(listing, evaluation, old, CancellationToken.None));
        Assert.Equal(0, Buys(csfloat));
        Assert.Empty(host.Purchased);
    }

    // ── I1001: a Steam pause does not hold valuation or purchases ──

    [Fact]
    public async Task WhileSteamIsPausedValuationDoesNotWaitOnIt()
    {
        var csfloat = new FakeHttpHandler((_, _) => FakeHttpHandler.Json("{\"message\":\"unexpected\"}", HttpStatusCode.NotFound));
        var steam = new FakeHttpHandler((_, _) => FakeHttpHandler.Json(CS2Fixtures.SteamBook(1200, 1250)));
        var host = new FakeSnipeHost(csfloat, steam);
        host.SteamMarket.Pacer.ReportThrottled(TimeSpan.FromMinutes(10));
        Assert.True(host.SteamMarket.Paused);
        var engine = new SnipeEngine(host);
        var cycle = new ScanCycleSummary();

        var run = engine.ProcessListingsAsync(new[] { L("g", "Good", 1000, null) }, "feed", cycle, CancellationToken.None);
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5))));
        await run;
        Assert.Empty(steam.Requests);
        Assert.Equal(1, cycle.Evaluated);
        Assert.Equal(0, Buys(csfloat));
    }

    // ── I0998: one caller's timeout does not cancel the shared fetch ──

    private sealed class GatedSteam : HttpMessageHandler
    {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public int Cancelled;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            try { await Release.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { Interlocked.Increment(ref Cancelled); throw; }
            return FakeHttpHandler.Json(CS2Fixtures.SteamBook(1200, 1250));
        }
    }

    [Fact]
    public async Task OneCallersTimeoutDoesNotCancelTheOthersSharedFetch()
    {
        var steam = new GatedSteam();
        var market = new SteamMarketClient(() => null, _ => null, TimeSpan.FromMilliseconds(1), handler: steam);
        using var review = new CancellationTokenSource();
        var first = market.GetOrderBookAsync("Good", TimeSpan.FromMinutes(1), RequestPriority.Low, review.Token);
        var second = market.GetOrderBookAsync("Good", TimeSpan.FromMinutes(1), RequestPriority.Low);
        await Eventually(() => Volatile.Read(ref steam.Calls) == 1);

        review.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        steam.Release.SetResult();
        Assert.NotNull(await second);
        Assert.Equal(1, steam.Calls);
        Assert.Equal(0, steam.Cancelled);
    }

    [Fact]
    public async Task ASharedFetchNobodyWaitsForIsCancelled()
    {
        var steam = new GatedSteam();
        var market = new SteamMarketClient(() => null, _ => null, TimeSpan.FromMilliseconds(1), handler: steam);
        using var a = new CancellationTokenSource();
        using var b = new CancellationTokenSource();
        var first = market.GetOrderBookAsync("Good", TimeSpan.FromMinutes(1), RequestPriority.Low, a.Token);
        var second = market.GetOrderBookAsync("Good", TimeSpan.FromMinutes(1), RequestPriority.Low, b.Token);
        await Eventually(() => Volatile.Read(ref steam.Calls) == 1);
        a.Cancel();
        b.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        await Eventually(() => Volatile.Read(ref steam.Cancelled) == 1);
    }

    // ── I0997: a purchase CSFloat never answered is settled from the trades ──

    private static FakeHttpHandler CSFloatWhoseBuyTimesOut(Func<string> trades, string listingState = "sold") => new((request, _) =>
    {
        string path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Post && path == "/api/v1/listings/buy") throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 25 seconds elapsing.");
        if (path == "/api/v1/me/trades") return FakeHttpHandler.Json(trades());
        if (path == "/api/v1/listings/1") return FakeHttpHandler.Json(CS2Fixtures.Listing("1", Item, 1000, 1500, state: listingState));
        return FakeHttpHandler.Json("{\"message\":\"unexpected\"}", HttpStatusCode.NotFound);
    });

    [Fact]
    public async Task AnUnansweredPurchaseThatWentThroughIsRecorded()
    {
        var csfloat = CSFloatWhoseBuyTimesOut(() => "{\"trades\":[{\"id\":\"t1\",\"contract_id\":\"1\",\"state\":\"queued\"}]}");
        var host = new FakeSnipeHost(csfloat, new FakeHttpHandler((_, _) => FakeHttpHandler.Json("{\"data\":{\"success\":false}}")));
        var engine = new SnipeEngine(host) { UnknownPurchaseChecks = new[] { TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10) } };
        var listing = L("1", Item, 1000, 1500);
        var evaluation = OpportunityEvaluator.Evaluate(listing, null, 0.9, 0.75, host.Settings.Evaluation, DateTime.UtcNow, "test");

        Assert.False(await engine.TryBuyAsync(listing, evaluation, null, CancellationToken.None));
        await Eventually(() => host.Purchased.Count == 1);
        Assert.Equal(99_000, host.BalanceCents);
        Assert.Contains(host.Errors, e => e.Contains("no clear answer"));
        Assert.Equal(1, Buys(csfloat));
    }

    [Fact]
    public async Task AnUnansweredPurchaseIsNotRetriedUntilSettledAndAListingStillUpMeansNotBought()
    {
        var csfloat = CSFloatWhoseBuyTimesOut(() => "{\"trades\":[]}", listingState: "listed");
        var host = new FakeSnipeHost(csfloat, new FakeHttpHandler((_, _) => FakeHttpHandler.Json("{\"data\":{\"success\":false}}")));
        var engine = new SnipeEngine(host) { UnknownPurchaseChecks = new[] { TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(10) } };
        var listing = L("1", Item, 1000, 1500);
        var evaluation = OpportunityEvaluator.Evaluate(listing, null, 0.9, 0.75, host.Settings.Evaluation, DateTime.UtcNow, "test");

        Assert.False(await engine.TryBuyAsync(listing, evaluation, null, CancellationToken.None));
        Assert.False(await engine.TryBuyAsync(listing, evaluation, null, CancellationToken.None)); // still unsettled
        Assert.Equal(1, Buys(csfloat));
        await Eventually(() => host.NotBought.Any(n => n.Why.Contains("unanswered")));
        Assert.Empty(host.Purchased);
        Assert.Equal(100_000, host.BalanceCents);
    }

    [Fact]
    public void GatewayErrorsAndTimeoutsAreUnknownOutcomes()
    {
        Assert.True(SnipeEngine.IsOutcomeUnknown(HttpStatusCode.GatewayTimeout));
        Assert.True(SnipeEngine.IsOutcomeUnknown(HttpStatusCode.BadGateway));
        Assert.True(SnipeEngine.IsOutcomeUnknown(HttpStatusCode.RequestTimeout));
        Assert.False(SnipeEngine.IsOutcomeUnknown(HttpStatusCode.BadRequest));
        Assert.False(SnipeEngine.IsOutcomeUnknown(HttpStatusCode.OK));
    }

    // ── I1007: a verified resale waits for an exchange rate ──

    [Fact]
    public void AVerifiedResaleIsNotClosedAsATotalLossWithoutARate()
    {
        var p = new PurchasedListing
        {
            CSFloatListingID = "c1",
            ItemMarketHashName = Item,
            CurrentStrategicStage = StrategicStages.WaitingForCSFloatResale,
            PurchaseCostPence = 500,
            CSFloatResalePriceCents = 900,
        };
        var verified = JObject.Parse("{\"state\":\"verified\",\"contract\":{\"price\":900}}");
        var now = DateTime.UtcNow;

        Assert.Equal(TradeTransition.None, TradeProgress.ApplyResaleTrade(p, verified, now, 0));
        Assert.Equal(StrategicStages.WaitingForCSFloatResale, p.CurrentStrategicStage);
        Assert.Equal(0f, p.ActualAbsoluteProfitInPounds);

        Assert.Equal(TradeTransition.ResaleCompleted, TradeProgress.ApplyResaleTrade(p, verified, now, 0.75));
        Assert.Equal(StrategicStages.StrategyCompleted, p.CurrentStrategicStage);
        Assert.Equal(1.615f, p.ActualAbsoluteProfitInPounds, 3);
    }

    // ── I0999: the Steam sale lists the bot's own unit ──

    private static SteamAPIProfileWrapper.InventoryAsset A(string id, bool marketable = true) => new(id, Item, marketable);
    private static readonly HashSet<string> NoExclusions = new();

    [Fact]
    public void ASkinIsListedOnlyAsTheUnitWithThePositionsFloat()
    {
        var units = new[] { A("klives-low-float"), A("bot") };
        var (asset, problem) = SteamAPIProfileWrapper.PickUnit(units, new HashSet<string> { "bot" }, NoExclusions, _ => false);
        Assert.Equal("bot", asset);
        Assert.Null(problem);

        // The bot's unit still held: wait, never list another copy instead.
        (asset, problem) = SteamAPIProfileWrapper.PickUnit(new[] { A("klives-low-float"), A("bot", marketable: false) }, new HashSet<string> { "bot" }, NoExclusions, _ => false);
        Assert.Null(asset);
        Assert.Equal(SteamSellOutcome.NotMarketableYet, problem!.Value.Outcome);

        // No unit with the position's float: nothing is listed.
        (asset, problem) = SteamAPIProfileWrapper.PickUnit(units, new HashSet<string>(), NoExclusions, _ => false);
        Assert.Null(asset);
        Assert.Equal(SteamSellOutcome.NotInInventory, problem!.Value.Outcome);
    }

    [Fact]
    public void UnitsRelistedOnCSFloatOrClaimedByAnotherSaleAreLeftOut()
    {
        var units = new[] { A("relisted"), A("claimed"), A("free") };
        var (asset, _) = SteamAPIProfileWrapper.PickUnit(units, null, new HashSet<string> { "relisted" }, id => id == "claimed");
        Assert.Equal("free", asset);

        var (none, problem) = SteamAPIProfileWrapper.PickUnit(new[] { A("relisted") }, null, new HashSet<string> { "relisted" }, _ => false);
        Assert.Null(none);
        Assert.False(problem!.Value.CountsAsFailedAttempt);
    }

    // ── I1011: Steam tokens are sealed at rest ──

    [Fact]
    public void SteamTokensAreSealedAndOldPlainValuesStillRead()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string token = "eyJhbGciOiJFZERTQSJ9.refresh.token";
        string? sealedToken = SteamAPIProfileWrapper.Seal(token);
        Assert.NotNull(sealedToken);
        Assert.StartsWith(SteamAPIProfileWrapper.SealedPrefix, sealedToken);
        Assert.DoesNotContain(token, sealedToken);
        Assert.Equal(token, SteamAPIProfileWrapper.Unseal(sealedToken));
        Assert.Equal(sealedToken, SteamAPIProfileWrapper.Seal(sealedToken)); // never sealed twice
        Assert.Equal(token, SteamAPIProfileWrapper.Unseal(token));            // a value saved before sealing
        Assert.Null(SteamAPIProfileWrapper.Unseal(SteamAPIProfileWrapper.SealedPrefix + "bm90LWRwYXBp"));
        Assert.Null(SteamAPIProfileWrapper.Seal(null));
    }
}
