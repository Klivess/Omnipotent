using System.Net;
using Omnipotent.Services.OmniTrader.Api;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// The Yahoo-backed OmniTrader equities terminal routes answered HTTP 500 with the raw upstream
    /// text for an unknown or malformed ?symbol= on upstream head 8135f269 (measured in-process
    /// 2026-12-30 04:09-04:19 UTC, table in work/yahoo_symbol_500_measurements.md):
    ///   GET /api/omnitrader/terminal/company?symbol=ZZZZZZZZ   -> 500 {"Error":"Yahoo 404"}
    ///   GET /api/omnitrader/terminal/company?symbol=%00        -> 500 {"Error":"Yahoo 400"}
    ///   GET /api/omnitrader/terminal/company?symbol=AAPL%00    -> 500 {"Error":"Yahoo 400"}
    ///   GET /api/omnitrader/terminal/company?symbol=AAPL%01    -> 500 {"Error":"Yahoo 400"}
    ///   GET /api/omnitrader/terminal/financials?symbol=%00     -> 500 {"Error":"Yahoo 400"}
    ///   GET /api/omnitrader/terminal/options?symbol=%00        -> 500 {"Error":"Yahoo 400"}
    ///   GET /api/omnitrader/terminal/options/term?symbol=%00   -> 500 {"Error":"Yahoo 400"}
    ///   GET /api/omnitrader/terminal/quotes?symbols=%00        -> 500 {"Error":"Yahoo 400"}
    ///   controls: company?symbol=AAPL -> 200, financials?symbol=AAPL -> 200,
    ///             /terminal/options?symbol=ZZZZZZZZ -> 404 {"Error":"Not found"} (already right).
    /// YahooData.GetAsync (Data/Equities/YahooData.cs:176) throws
    /// <c>new HttpRequestException("Yahoo {code}")</c> with no StatusCode, and TerminalRoutes.Guard
    /// echoed it as a 500. A 400 is a symbol Yahoo cannot parse, a 404 is a ticker Yahoo does not
    /// list; both are the caller's bad input, so the routes now answer 400 {"Error":"invalid symbol"}
    /// and 404 {"Error":"unknown symbol"} (the same shape JsonOrNotFound already gives an unknown
    /// ticker). No symbol is rewritten: AAPL still answers 200, and Yahoo 5xx / timeouts / socket
    /// errors are not classified and keep answering 500.
    ///
    /// These tests pin the pure internal classifier TerminalRoutes.YahooSymbolStatusCode, so they
    /// need no network and no database.
    /// </summary>
    public class YahooSymbolErrorTests
    {
        /// <summary>The exact exception YahooData.cs:176 throws, which carries no StatusCode.</summary>
        private static HttpRequestException Yahoo(int status) => new HttpRequestException($"Yahoo {status}");

        [Fact]
        public void Yahoo_404_Is_A_404_Unknown_Symbol()
        {
            Assert.Equal(HttpStatusCode.NotFound, TerminalRoutes.YahooSymbolStatusCode(Yahoo(404)));
            Assert.Equal("unknown symbol", TerminalRoutes.YahooSymbolMessage(HttpStatusCode.NotFound));
        }

        [Fact]
        public void Yahoo_400_Is_A_400_Invalid_Symbol()
        {
            Assert.Equal(HttpStatusCode.BadRequest, TerminalRoutes.YahooSymbolStatusCode(Yahoo(400)));
            Assert.Equal("invalid symbol", TerminalRoutes.YahooSymbolMessage(HttpStatusCode.BadRequest));
        }

        [Theory]
        [InlineData(500)]
        [InlineData(502)]
        [InlineData(503)]
        [InlineData(429)]
        [InlineData(408)]
        [InlineData(401)]
        [InlineData(403)]
        public void Every_Other_Upstream_Status_Is_Not_Classified_And_Stays_A_500(int status)
        {
            // An upstream outage, a rate limit or an auth failure says nothing about the symbol:
            // the route keeps answering 500 {"Error": ex.Message} exactly as before.
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(Yahoo(status)));
        }

        [Fact]
        public void A_Timeout_Or_Socket_Failure_Is_Not_Classified()
        {
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new TaskCanceledException("timed out")));
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new TimeoutException()));
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new HttpRequestException("No such host is known")));
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new HttpRequestException("The SSL connection could not be established")));
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new System.Net.Sockets.SocketException(10054)));
        }

        [Fact]
        public void A_Plain_ArgumentException_And_Other_Types_Are_Untouched()
        {
            // Guard already turns these into its own 400 before the new catch is reached.
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new ArgumentException("Yahoo 400")));
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new InvalidOperationException("Yahoo 404")));
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new Exception("Yahoo 400")));
        }

        [Fact]
        public void The_Message_Match_Is_Exact_And_Ordinal()
        {
            // Only "Yahoo {code}" is classified: the one shape YahooData.cs:176 formats. A wrapped or
            // decorated message is not a symbol refusal and must not be downgraded to a 4xx.
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new HttpRequestException("Yahoo 4000")));
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new HttpRequestException("yahoo 400")));
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new HttpRequestException("Yahoo 400 ")));
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new HttpRequestException("Yahoo 4000: bad request")));
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new HttpRequestException("binance-spot 400", null, HttpStatusCode.BadRequest)));
        }

        [Fact]
        public void An_HttpRequestException_With_No_Message_Is_Not_Classified()
        {
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new HttpRequestException()));
            Assert.Null(TerminalRoutes.YahooSymbolStatusCode(new HttpRequestException(null)));
        }
    }
}
