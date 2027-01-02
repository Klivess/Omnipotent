using System.Net;
using System.Net.Sockets;
using Omnipotent.Services.OmniTrader.Api;
using Omnipotent.Services.OmniTrader.MarketData;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// Follow-up to PR #56 (red-team review 2027-01-02, findings F1.1-F1.4), branch
    /// pr/firm-quote-symbol-500.
    ///
    /// F1.1: YahooMarketDataProvider.GetChartByRangeAsync (:162) maps HTTP 404 to null and
    /// GetQuoteAsync (:171) returns null for it, so the provider NEVER throws "Yahoo chart 404".
    /// The PR pinned a classifier arm for a message that cannot happen while an unlisted ticker
    /// still answered 200 with every field null. FirmRoutes.FirmQuoteRefusal(null, null) is that case now:
    /// 404 unknown symbol.
    /// F1.2: the second classifier is gone. TerminalRoutes.YahooSymbolStatusCode / YahooSymbolMessage
    /// (merged PR #55) is the ONE Yahoo classifier and now also reads the provider text
    /// "Yahoo chart 400" (YahooMarketDataProvider.cs:163) that the firm quote path throws.
    /// F1.3: the classifier is evaluated once per outcome, not twice.
    /// F1.4: what is pinned here is the pure decision the route calls, so the null-quote arm this
    /// PR previously missed is a tested fact; the route handler itself is still not exercised
    /// (no host, no HTTP in this pack).
    /// </summary>
    public class FirmQuoteSymbolTests
    {
        /// <summary>The exact exception YahooMarketDataProvider.cs:163 throws: message only, no StatusCode.</summary>
        private static HttpRequestException YahooChart(int status) => new HttpRequestException($"Yahoo chart {status}");

        private static readonly YahooQuote SomeQuote = new YahooQuote { Symbol = "AAPL" };

        [Fact]
        public void A_Null_Quote_From_The_Provider_Is_A_404_Unknown_Symbol()
        {
            // F1.1: Http 404 -> null in the provider, so this IS the unlisted-ticker case.
            Assert.Equal(HttpStatusCode.NotFound, FirmRoutes.FirmQuoteRefusal(null, null));
            Assert.Equal("unknown symbol", TerminalRoutes.YahooSymbolMessage(HttpStatusCode.NotFound));
        }

        [Fact]
        public void The_Success_Path_Decision_Is_Unchanged()
        {
            Assert.Null(FirmRoutes.FirmQuoteRefusal(SomeQuote, null));
        }

        [Fact]
        public void A_Provider_400_Refusal_Is_A_400_Invalid_Symbol_Through_The_Shared_Classifier()
        {
            // F1.2: ONE classifier (TerminalRoutes, merged PR #55), widened to read the provider's text.
            Assert.Equal(HttpStatusCode.BadRequest, FirmRoutes.FirmQuoteRefusal(null, YahooChart(400)));
            Assert.Equal(HttpStatusCode.BadRequest, TerminalRoutes.YahooSymbolStatusCode(YahooChart(400)));
            Assert.Equal("invalid symbol", TerminalRoutes.YahooSymbolMessage(HttpStatusCode.BadRequest));
        }

        [Theory]
        [InlineData(500)]
        [InlineData(502)]
        [InlineData(503)]
        [InlineData(504)]
        [InlineData(429)]
        [InlineData(408)]
        [InlineData(401)]
        [InlineData(403)]
        public void Every_Other_Upstream_Status_Is_Not_Classified_And_Stays_A_500(int status)
        {
            // An upstream outage says nothing about the symbol: the route keeps the old 500 path.
            Assert.Null(FirmRoutes.FirmQuoteRefusal(null, YahooChart(status)));
        }

        [Fact]
        public void A_Timeout_Or_Socket_Failure_Is_Not_Classified()
        {
            Assert.Null(FirmRoutes.FirmQuoteRefusal(null, new TaskCanceledException("timed out")));
            Assert.Null(FirmRoutes.FirmQuoteRefusal(null, new TimeoutException()));
            Assert.Null(FirmRoutes.FirmQuoteRefusal(null, new HttpRequestException("No such host is known")));
            Assert.Null(FirmRoutes.FirmQuoteRefusal(null, new SocketException(10054)));
            Assert.Null(FirmRoutes.FirmQuoteRefusal(null, new ArgumentException("Yahoo chart 400")));
        }

        [Fact]
        public void The_Message_Match_Is_Exact_And_Ordinal()
        {
            Assert.Null(FirmRoutes.FirmQuoteRefusal(null, new HttpRequestException("Yahoo chart 4000")));
            Assert.Null(FirmRoutes.FirmQuoteRefusal(null, new HttpRequestException("yahoo chart 400")));
            Assert.Null(FirmRoutes.FirmQuoteRefusal(null, new HttpRequestException("Yahoo chart 400 ")));
            Assert.Null(FirmRoutes.FirmQuoteRefusal(null, new HttpRequestException("Yahoo chart 400: bad request")));
            Assert.Null(FirmRoutes.FirmQuoteRefusal(null, new HttpRequestException("binance-spot 400", null, HttpStatusCode.BadRequest)));
        }

        [Fact]
        public void Terminal_Messages_Still_Classify_Exactly_As_Before()
        {
            // The mutual arm TerminalRoutes.YahooSymbolStatusCode already answered (PR #55) is untouched.
            Assert.Equal(HttpStatusCode.NotFound, TerminalRoutes.YahooSymbolStatusCode(new HttpRequestException("Yahoo 404")));
            Assert.Equal(HttpStatusCode.BadRequest, TerminalRoutes.YahooSymbolStatusCode(new HttpRequestException("Yahoo 400")));
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new HttpRequestException()));
        }
    }
}
