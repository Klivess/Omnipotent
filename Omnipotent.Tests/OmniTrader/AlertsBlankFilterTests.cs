using Omnipotent.Services.OmniTrader.Screening;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// A blank filter is no filter, on the two market-alert reads that passed the raw query value
    /// into DocumentQuery.K1. NameValueCollection answers "" for a bare '?symbol=' / '?alertId='
    /// and null when the parameter is absent; C#'s "".ToUpperInvariant() is still "", and
    /// DocumentStore emits "k1 = $k1" for any non-null K1 - so a blank filter filtered on the
    /// empty string (which no stored row carries) and answered [] where the absent filter
    /// answers every row. MarketAlertService.NotBlank takes the blank back to null at the
    /// service boundary, which also covers the agent tool that passes "".
    /// </summary>
    public sealed class AlertsBlankFilterTests
    {
        [Fact]
        public void ABlankAlertFilter_IsNoFilter_ForBothReads()
        {
            // What the route hands over for a bare '?symbol=' (Screener.cs:146 upper-cases first).
            Assert.Equal("", "".ToUpperInvariant());
            Assert.Null(MarketAlertService.NotBlank("".ToUpperInvariant()));
            Assert.Null(MarketAlertService.NotBlank(""));
            Assert.Null(MarketAlertService.NotBlank("   "));
            Assert.Null(MarketAlertService.NotBlank("\t"));
            Assert.Null(MarketAlertService.NotBlank(null));

            // A real filter survives, trimmed, and a lower-case symbol is still matched the same
            // way it was before (the route upper-cases, the service does not change case).
            Assert.Equal("AAPL", MarketAlertService.NotBlank(" AAPL "));
            Assert.Equal("AAPL", MarketAlertService.NotBlank("AAPL"));
            Assert.Equal("alert-1", MarketAlertService.NotBlank("alert-1"));

            // The alert id read takes the same path.
            Assert.Null(MarketAlertService.NotBlank("".Trim()));
            Assert.Equal("abc123", MarketAlertService.NotBlank(" abc123 "));
        }
    }
}
