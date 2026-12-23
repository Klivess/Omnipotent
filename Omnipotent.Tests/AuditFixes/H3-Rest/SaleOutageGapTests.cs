using System.Net;
using Omnipotent.Services.CS2ArbitrageBot.Engine;
using Omnipotent.Tests.AuditFixes.F6Rest;
using Omnipotent.Tests.CS2ArbitrageBot;

namespace Omnipotent.Tests.AuditFixes.H3Rest;

/// <summary>Days a sale waited for something else are not part of an outage.</summary>
public class SaleOutageGapTests
{
    [Fact]
    public async Task SingleErrorsAroundDaysAway_AreNoOutage_AndARealOneAfterwardsIsReportedOnce()
    {
        DateTime t0 = SaleOutageTests.T0, now = t0;
        var host = new FakeExitHost(SaleOutageTests.CSFloat(), SaleOutageTests.Steam(60));
        var p = SaleOutageTests.Position();
        Task<string> SellAsync() => new ExitManager(host, () => now).RunSaleAsync(p, CancellationToken.None);
        var down = new HttpRequestException("CSFloat create-listing returned 502", null, HttpStatusCode.BadGateway);

        host.ListException = down;
        Assert.Equal("deferred", await SellAsync());

        host.ExitEnvironment = ExitEnvironment.Default with { CSFloatSellingPaused = true };
        for (now = t0 + ExitManager.PausedRetry; now <= t0.AddDays(4); now += ExitManager.PausedRetry)
            Assert.Equal("paused", await SellAsync());

        host.ExitEnvironment = ExitEnvironment.Default;
        DateTime second = now;
        Assert.Equal("deferred", await SellAsync());
        Assert.Empty(host.Alerts);
        Assert.Equal(second, p.SaleOutageSinceUtc);

        for (now += ExitManager.OutageRetry; now <= second + ExitManager.OutageAlertAfter + TimeSpan.FromDays(1); now += ExitManager.OutageRetry)
            Assert.Equal("deferred", await SellAsync());
        Assert.Contains(second.ToString("dd/MM HH:mm"), Assert.Single(host.Alerts));
        Assert.Equal(0, p.SaleAttempts);
    }
}
