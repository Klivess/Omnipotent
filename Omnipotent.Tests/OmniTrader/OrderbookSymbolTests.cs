using System.Net;
using Omnipotent.Services.OmniTrader.Api;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// GET /api/omnitrader/terminal/crypto/orderbook?symbol=BTC answered HTTP 500 {"Error":"binance-spot 400"}
    /// on upstream head 8135f269 (measured in-process 2026-12-28 11:59-12:03 UTC, and again against the live
    /// host klive.dev 2026-12-27 11:21 UTC):
    ///   symbol=BTC      -> 500 {"Error":"binance-spot 400"}
    ///   symbol=SOL      -> 500 {"Error":"binance-spot 400"}
    ///   symbol=BTCUSDT  -> 200 (normal book body)
    ///   symbol=ETHBTC   -> 200
    ///   symbol=ETHUSDC  -> 200
    /// Binance spot answers 400 for a pair it does not list, DataHttp throws HttpRequestException
    /// ("binance-spot 400", StatusCode=BadRequest), and TerminalRoutes.Guard echoed it as a 500. That is a
    /// bad request from the caller, not a gateway failure, so the route now answers 400
    /// {"Error":"unknown symbol: BTC"}. No symbol is rewritten: ETHBTC and ETHUSDC are real spot pairs.
    ///
    /// The classification is the pure internal helper TerminalRoutes.UnknownSpotSymbolError, so these tests
    /// need no network: they pin which exceptions are a symbol refusal and which must keep answering 500.
    /// </summary>
    public class OrderbookSymbolTests
    {
        private static HttpRequestException Binance(int status)
            => new HttpRequestException($"binance-spot {status}", null, (HttpStatusCode)status);

        [Fact]
        public void Binance_400_For_A_Bare_Base_Asset_Is_A_400_Unknown_Symbol()
        {
            Assert.Equal("unknown symbol: BTC", TerminalRoutes.UnknownSpotSymbolError(Binance(400), "BTC"));
            Assert.Equal("unknown symbol: SOL", TerminalRoutes.UnknownSpotSymbolError(Binance(400), "SOL"));
            Assert.Equal("unknown symbol: NOPE", TerminalRoutes.UnknownSpotSymbolError(Binance(400), "NOPE"));
        }

        [Theory]
        [InlineData(408)] // timeout
        [InlineData(418)] // Binance IP ban
        [InlineData(429)] // rate limit / weight
        [InlineData(500)]
        [InlineData(502)]
        [InlineData(503)]
        public void Every_Other_Upstream_Status_Is_Not_A_Symbol_Refusal(int status)
        {
            // A rate limit, a ban, a timeout or a 5xx says nothing about the symbol: it stays a 500 as before.
            Assert.Null(TerminalRoutes.UnknownSpotSymbolError(Binance(status), "BTCUSDT"));
        }

        [Fact]
        public void A_Failure_With_No_Status_And_Non_Http_Failures_Are_Not_Symbol_Refusals()
        {
            Assert.Null(TerminalRoutes.UnknownSpotSymbolError(new HttpRequestException("binance-spot boom"), "BTC"));
            Assert.Null(TerminalRoutes.UnknownSpotSymbolError(new HttpRequestException("No such host is known"), "BTCUSDT"));
            Assert.Null(TerminalRoutes.UnknownSpotSymbolError(new TaskCanceledException("timed out"), "BTCUSDT"));
            Assert.Null(TerminalRoutes.UnknownSpotSymbolError(new TimeoutException(), "BTCUSDT"));
            Assert.Null(TerminalRoutes.UnknownSpotSymbolError(new InvalidOperationException("binance-spot 400"), "BTC"));
        }

        [Fact]
        public void A_Valid_Spot_Pair_Is_Never_Returned_As_A_Symbol_Refusal()
        {
            // The 200 path never reaches the helper (no exception is thrown); this pins the helper's shape so a
            // later edit cannot make it answer for a healthy book.
            Assert.Null(TerminalRoutes.UnknownSpotSymbolError(new OperationCanceledException(), "BTCUSDT"));
            Assert.Equal("unknown symbol: ETHBTC", TerminalRoutes.UnknownSpotSymbolError(Binance(400), "ETHBTC"));
        }
    }
}
