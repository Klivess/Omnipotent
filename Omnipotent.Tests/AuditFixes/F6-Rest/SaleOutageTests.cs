using Omnipotent.Services.CS2ArbitrageBot.Engine;
using Omnipotent.Services.CS2ArbitrageBot.Steam;
using Omnipotent.Tests.CS2ArbitrageBot;
using System.Net;
using static Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs.Scanalytics;

namespace Omnipotent.Tests.AuditFixes.F6Rest;

/// <summary>A CSFloat or Steam outage says nothing about the position, so it must not use up its sale attempts.</summary>
public class SaleOutageTests
{
    private const string Item = "Sticker | Test (Holo) | Cologne 2026";
    internal static readonly DateTime T0 = DateTime.UtcNow;

    internal static FakeHttpHandler CSFloat() => new((request, _) =>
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

    internal static FakeHttpHandler Steam(int bid) => new((request, _) => request.RequestUri!.AbsolutePath == "/market/orderbook"
        ? FakeHttpHandler.Json(CS2Fixtures.SteamBook(bid, bid + 30))
        : FakeHttpHandler.Json("{}", HttpStatusCode.NotFound));

    private static FakeHttpHandler Down() => new((_, _) => FakeHttpHandler.Json("{\"message\":\"down\"}", HttpStatusCode.BadGateway));

    internal static PurchasedListing Position() => new()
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
    public async Task ADayAndAHalfOfServerErrors_LeavesEveryAttempt_AndTheNextTryLists()
    {
        var host = new FakeExitHost(CSFloat(), Steam(60)) { ListException = new HttpRequestException("CSFloat create-listing returned 502", null, HttpStatusCode.BadGateway) };
        var p = Position();
        DateTime now = T0;
        for (int i = 0; i < 6; i++)
        {
            Assert.Equal("deferred", await new ExitManager(host, () => now).RunSaleAsync(p, CancellationToken.None));
            Assert.Equal(0, p.SaleAttempts);
            Assert.Equal(now + ExitManager.OutageRetry, p.SaleDeferredUntilUtc);
            now += ExitManager.OutageRetry;
        }
        host.ListException = null;
        Assert.Equal("relist", await new ExitManager(host, () => now).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(default, p.SaleOutageSinceUtc);
        Assert.Equal("", p.LastSaleFailure);
        Assert.Empty(host.Alerts);
    }

    [Fact]
    public async Task AnOutageOfDays_IsReportedOnce()
    {
        var host = new FakeExitHost(CSFloat(), Steam(60)) { ListException = new TaskCanceledException("timed out") };
        var p = Position();
        for (DateTime now = T0; now <= T0 + TimeSpan.FromDays(5); now += ExitManager.OutageRetry)
            Assert.Equal("deferred", await new ExitManager(host, () => now).RunSaleAsync(p, CancellationToken.None));
        Assert.Single(host.Alerts);
        Assert.Equal(0, p.SaleAttempts);
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity, "failed", 1)]
    [InlineData(HttpStatusCode.Conflict, "failed", 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "deferred", 0)]
    [InlineData(HttpStatusCode.RequestTimeout, "deferred", 0)]
    [InlineData(null, "deferred", 0)]
    public async Task OnlyARefusalCounts(HttpStatusCode? status, string outcome, int attempts)
    {
        var host = new FakeExitHost(CSFloat(), Steam(60)) { ListException = new HttpRequestException("answer", null, status) };
        var p = Position();
        Assert.Equal(outcome, await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(attempts, p.SaleAttempts);
    }

    [Fact]
    public async Task ASteamMarketOutage_DoesNotCount_ButARefusalDoes()
    {
        var host = new FakeExitHost(CSFloat(), Steam(900)) { SteamResult = new SteamSellResult(SteamSellOutcome.MarketUnavailable, "Steam's sellitem answered 502") };
        var p = Position();
        Assert.Equal("deferred", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(0, p.SaleAttempts);
        Assert.Contains("outcome unknown", p.LastSaleFailure);

        host.SteamResult = new SteamSellResult(SteamSellOutcome.Refused, "Steam's sellitem answered 400");
        Assert.Equal("failed", await new ExitManager(host, () => T0.AddHours(6)).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(1, p.SaleAttempts);
        Assert.Equal(default, p.SaleOutageSinceUtc);
    }

    [Fact]
    public async Task PricesThatCannotBeRead_DoNotCount()
    {
        var host = new FakeExitHost(Down(), Down());
        var p = Position();
        Assert.Equal("deferred", await new ExitManager(host, () => T0).RunSaleAsync(p, CancellationToken.None));
        Assert.Equal(0, p.SaleAttempts);
        Assert.Empty(host.Actions);
    }
}
