using System.Net;
using System.Net.Sockets;
using Omnipotent.Services.OmniTrader.Api;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// GET /api/omnitrader/firm/quote?symbol=%00 answered HTTP 500 in the opaque ErrorId shape on
    /// upstream head 8135f269 (measured in-process 2026-12-30 11:16 UTC; table in
    /// work/firm_quote_symbol_500/pr_firm_quote_symbol_500_body.md):
    ///   GET /api/omnitrader/firm/quote?symbol=%00   -> 500 {"Error":"Unhandled exception while processing request.", "ErrorId":"<fresh>"}
    ///   GET /api/omnitrader/firm/quote?symbol=AAPL  -> 200 full quote   (control)
    ///   GET /api/omnitrader/firm/quote?symbol=abc   -> 200 with every field null (Yahoo chart 404 is
    ///                                                   already mapped to null by MarketDataProvider:162)
    /// FirmRoutes registers its routes through Get/Post (FirmRoutes.cs:1842-1846) with NO Guard, and
    /// the /firm/quote equity branch calls parent.MarketData.Yahoo.GetQuoteAsync directly (:387) --
    /// bypassing MarketDataRouter's per-source try/catch. YahooMarketDataProvider.GetChartByRangeAsync
    /// (:158-164) throws new HttpRequestException("Yahoo chart {code}") for any status >= 400 other
    /// than 404, with no StatusCode, so a NUL symbol reached Yahoo as %00, Yahoo answered 400, and the
    /// exception landed in KliveAPI's generic catch (KliveAPI.cs:3546-3553).
    ///
    /// These tests pin the pure internal classifier FirmRoutes.FirmQuoteSymbolStatus and the message
    /// helper FirmRoutes.FirmQuoteSymbolMessage, so they need no network and no database.
    /// </summary>
    public class FirmQuoteSymbolTests
    {
        /// <summary>The exact exception YahooMarketDataProvider.cs:163 throws (no StatusCode).</summary>
        private static HttpRequestException YahooChart(int status) => new HttpRequestException($"Yahoo chart {status}");

        [Fact]
        public void Yahoo_Chart_404_Is_A_404_Unknown_Symbol()
        {
            Assert.Equal(HttpStatusCode.NotFound, FirmRoutes.FirmQuoteSymbolStatus(YahooChart(404)));
            Assert.Equal("unknown symbol", FirmRoutes.FirmQuoteSymbolMessage(HttpStatusCode.NotFound));
        }

        [Fact]
        public void Yahoo_Chart_400_Is_A_400_Invalid_Symbol()
        {
            Assert.Equal(HttpStatusCode.BadRequest, FirmRoutes.FirmQuoteSymbolStatus(YahooChart(400)));
            Assert.Equal("invalid symbol", FirmRoutes.FirmQuoteSymbolMessage(HttpStatusCode.BadRequest));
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
            // An upstream outage, a rate limit or an auth failure says nothing about the symbol:
            // the route keeps answering the same 500 as before.
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(YahooChart(status)));
        }

        [Fact]
        public void A_Timeout_Or_Socket_Failure_Is_Not_Classified()
        {
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new TaskCanceledException("timed out")));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new TimeoutException()));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new HttpRequestException("No such host is known")));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new HttpRequestException("The SSL connection could not be established")));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new SocketException(10054)));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new System.Net.Http.HttpRequestException("Yahoo crumb unavailable")));
        }

        [Fact]
        public void A_Plain_ArgumentException_And_Other_Types_Are_Untouched()
        {
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new ArgumentException("Yahoo chart 400")));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new InvalidOperationException("Yahoo chart 404")));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new Exception("Yahoo chart 400")));
        }

        [Fact]
        public void The_Message_Match_Is_Exact_And_Ordinal()
        {
            // Only "Yahoo chart {code}" is classified: the one shape YahooMarketDataProvider.cs:163
            // formats. A decorated message is not a symbol refusal and must not be downgraded to a 4xx.
            // Note also the terminal family's shape ("Yahoo 404", YahooData.cs:176) is NOT matched here
            // and the "Yahoo chart" shape is NOT matched by TerminalRoutes.YahooSymbolStatusCode.
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new HttpRequestException("Yahoo chart 4000")));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new HttpRequestException("Yahoo chart 400: bad request")));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new HttpRequestException("yahoo chart 400")));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new HttpRequestException("Yahoo chart 400 ")));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new HttpRequestException("Yahoo 400")));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new HttpRequestException("Yahoo 404")));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new HttpRequestException("binance-spot 400", null, HttpStatusCode.BadRequest)));
        }

        [Fact]
        public void An_HttpRequestException_With_No_Message_Is_Not_Classified()
        {
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new HttpRequestException()));
            Assert.Null(FirmRoutes.FirmQuoteSymbolStatus(new HttpRequestException(null)));
        }

        [Fact]
        public void The_Message_Helper_Defaults_To_Invalid_Symbol_For_A_400()
        {
            Assert.Equal("invalid symbol", FirmRoutes.FirmQuoteSymbolMessage(HttpStatusCode.BadRequest));
            Assert.Equal("unknown symbol", FirmRoutes.FirmQuoteSymbolMessage(HttpStatusCode.NotFound));
        }
    }
}
