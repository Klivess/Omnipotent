using Omnipotent.Services.OmniTrader.Api;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// A blank query value is an absent one. NameValueCollection answers "" for a bare
    /// '?currency=' / '?universe=' and null when the parameter is absent, so the routes'
    /// `raw ?? "BTC"` fallback was only ever applied to a MISSING parameter: a blank currency
    /// reached Deribit and came back as an HTTP 400 -> HttpRequestException -> 500, and a blank
    /// universe resolved to an empty member list -> 200 body null. WithDefault makes the blank
    /// value take the same default, trimmed.
    /// </summary>
    public sealed class DefaultFallbackTests
    {
        [Fact]
        public void ABlankValue_TakesTheFallback_LikeAnAbsentOne()
        {
            Assert.Equal("BTC", TerminalRoutes.WithDefault(null, "BTC"));
            Assert.Equal("BTC", TerminalRoutes.WithDefault("", "BTC"));
            Assert.Equal("BTC", TerminalRoutes.WithDefault("   ", "BTC"));
            Assert.Equal("BTC", TerminalRoutes.WithDefault("\t", "BTC"));
        }

        [Fact]
        public void ARealValue_IsKept_AndTrimmed()
        {
            Assert.Equal("ETH", TerminalRoutes.WithDefault("eth", "BTC").ToUpperInvariant());
            Assert.Equal("eth", TerminalRoutes.WithDefault("  eth  ", "BTC"));
            Assert.Equal("sp500", TerminalRoutes.WithDefault("sp500", "sp500"));
            Assert.Equal("day_gainers", TerminalRoutes.WithDefault("day_gainers", "day_gainers"));
            Assert.Equal("US", TerminalRoutes.WithDefault("US", "US"));
            Assert.Equal("BTC", TerminalRoutes.WithDefault("BTC", "BTC"));
        }
    }
}
