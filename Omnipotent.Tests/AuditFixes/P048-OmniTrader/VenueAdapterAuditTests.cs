using System.Net;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Tests.AuditFixes.P048_OmniTrader
{
    /// <summary>
    /// Venue adapter fixes: the paper venue keeps its book across restarts and rests non-market
    /// orders, IG refuses what it cannot place and reads its own refusals as definite, and Kraken
    /// keeps an ambiguous submission Unknown and a cancelled order final.
    /// </summary>
    public class VenueAdapterAuditTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "p048-" + Guid.NewGuid().ToString("N"));
        private decimal mark = 100m;

        public VenueAdapterAuditTests() => Directory.CreateDirectory(dir);

        public void Dispose()
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        private string StatePath => Path.Combine(dir, "paper-venue.json");

        private InternalPaperVenueAdapter Paper() => new(_ => Task.FromResult(mark), 10_000m, StatePath);

        private static OrderRequest Req(OrderSide side, OrderType type, decimal qty, decimal? limit = null, decimal? stop = null) => new()
        {
            IntentId = "OT" + Guid.NewGuid().ToString("N")[..10],
            Side = side,
            Type = type,
            Symbol = "BTCUSDT",
            Qty = qty,
            LimitPrice = limit,
            StopPrice = stop
        };

        // ── internal paper venue ──────────────────────────────────────────────

        [Fact]
        public async Task PaperLimitBuyBelowMarketRestsUntilTheMarkReachesIt()
        {
            var paper = Paper();
            var result = await paper.SubmitOrderAsync(Req(OrderSide.Buy, OrderType.Limit, 1m, limit: 90m), "ref1");
            Assert.Equal(SubmissionOutcome.Accepted, result.Outcome);

            var open = (await paper.QueryOrdersAsync(new[] { result.VenueOrderId! })).Single();
            Assert.Equal(OrderStatus.Open, open.Status);
            Assert.Equal(10_000m, paper.CashBalance);

            mark = 89m;
            var filled = (await paper.QueryOrdersAsync(new[] { result.VenueOrderId! })).Single();
            Assert.Equal(OrderStatus.Filled, filled.Status);
            Assert.True(filled.AverageFillPrice <= 90m);
        }

        [Fact]
        public async Task PaperStopBuyWaitsForThePriceToRise()
        {
            var paper = Paper();
            var result = await paper.SubmitOrderAsync(Req(OrderSide.Buy, OrderType.StopLoss, 1m, stop: 110m), "ref2");
            Assert.Equal(OrderStatus.Open, (await paper.QueryOrdersAsync(new[] { result.VenueOrderId! })).Single().Status);

            mark = 111m;
            var filled = (await paper.QueryOrdersAsync(new[] { result.VenueOrderId! })).Single();
            Assert.Equal(OrderStatus.Filled, filled.Status);
            Assert.True(filled.AverageFillPrice >= 111m);
        }

        [Fact]
        public async Task PaperMarketOrderStillFillsAtOnce()
        {
            var paper = Paper();
            var result = await paper.SubmitOrderAsync(Req(OrderSide.Buy, OrderType.Market, 2m), "ref3");
            var order = (await paper.QueryOrdersAsync(new[] { result.VenueOrderId! })).Single();
            Assert.Equal(OrderStatus.Filled, order.Status);
            Assert.Equal(2m, (await paper.GetAccountAsync()).Inventory["BTCUSDT"]);
        }

        [Fact]
        public async Task PaperBookSurvivesARestart()
        {
            var first = Paper();
            await first.SubmitOrderAsync(Req(OrderSide.Buy, OrderType.Market, 3m), "ref4");
            var resting = await first.SubmitOrderAsync(Req(OrderSide.Sell, OrderType.Limit, 1m, limit: 150m), "ref5");
            decimal cash = first.CashBalance;

            var second = Paper();
            Assert.Equal(cash, second.CashBalance);
            Assert.Equal(3m, (await second.GetAccountAsync()).Inventory["BTCUSDT"]);
            Assert.Equal(3m, (await second.GetPositionsAsync()).Single().Quantity);
            Assert.Equal(OrderStatus.Open, (await second.QueryOrdersAsync(new[] { resting.VenueOrderId! })).Single().Status);
            Assert.True(await second.CancelOrderAsync(resting.VenueOrderId!));
        }

        [Fact]
        public async Task UnreadablePaperBookIsNeverOverwritten()
        {
            File.WriteAllText(StatePath, "{ not json");
            var paper = Paper();
            await paper.SubmitOrderAsync(Req(OrderSide.Buy, OrderType.Market, 1m), "ref6");
            Assert.Equal("{ not json", File.ReadAllText(StatePath));
            Assert.NotNull(paper.Health.Channels.Single().LastError);
        }

        // ── IG ────────────────────────────────────────────────────────────────

        [Fact]
        public async Task IgRefusesStopEntriesInsteadOfSendingThemAtMarket()
        {
            var ig = new IGVenueAdapter(new IGRestClient("k", "u", "p", TradingEnvironment.Demo));
            Assert.False(ig.Capabilities.Supports(OrderType.StopLoss));
            Assert.False(ig.Capabilities.Supports(OrderType.TakeProfit));

            var result = await ig.SubmitOrderAsync(new OrderRequest
            {
                IntentId = "OTX", Side = OrderSide.Buy, Type = OrderType.StopLoss, Symbol = "IX.D.FTSE.DAILY.IP",
                Qty = 1m, StopPrice = 8000m
            }, "OTX");
            Assert.Equal(SubmissionOutcome.Rejected, result.Outcome);
        }

        [Fact]
        public void IgConfiguredFollowsTheSession()
        {
            var ig = new IGVenueAdapter(new IGRestClient("k", "u", "p", TradingEnvironment.Demo));
            Assert.False(ig.IsConfigured);
            Assert.False(ig.Health.OrderPathHealthy);
        }

        [Theory]
        [InlineData(HttpStatusCode.BadRequest, true)]
        [InlineData(HttpStatusCode.Forbidden, true)]
        [InlineData(HttpStatusCode.NotFound, true)]
        [InlineData(HttpStatusCode.Unauthorized, false)]
        [InlineData(HttpStatusCode.RequestTimeout, false)]
        [InlineData(HttpStatusCode.TooManyRequests, false)]
        [InlineData(HttpStatusCode.InternalServerError, false)]
        [InlineData(HttpStatusCode.BadGateway, false)]
        public void IgOnlyAClientRefusalProvesNoDealExists(HttpStatusCode status, bool definite)
            => Assert.Equal(definite, IGVenueAdapter.IsDefiniteRefusal(status));

        // ── Kraken ────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("EOrder:Insufficient funds", true)]
        [InlineData("EGeneral:Invalid arguments:cl_ord_id", true)]
        [InlineData("EAPI:Invalid nonce, EOrder:Rate limit exceeded", true)]
        [InlineData("EGeneral:Internal error", false)]
        [InlineData("EService:Timeout", false)]
        [InlineData("EService:Unavailable", false)]
        [InlineData("EService:Busy", false)]
        [InlineData("EDatabase:Internal error", false)]
        [InlineData("EOrder:Rate limit exceeded, EService:Busy", false)]
        [InlineData("Kraken /0/private/AddOrder Forbidden: x", true)]
        [InlineData("Kraken /0/private/AddOrder Forbidden: denied, try later", true)]
        [InlineData("Kraken /0/private/AddOrder TooManyRequests: x", true)]
        [InlineData("Kraken /0/private/AddOrder 430: x", true)]
        [InlineData("Kraken /0/private/AddOrder RequestTimeout: x", false)]
        [InlineData("Kraken /0/private/AddOrder BadGateway: <html>", false)]
        [InlineData("Kraken /0/private/AddOrder 520: x", false)]
        [InlineData("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void KrakenOnlyItsOwnRefusalIsARejection(string? error, bool definite)
            => Assert.Equal(definite, KrakenVenueAdapter.IsDefiniteRejection(error));

        [Fact]
        public void KrakenCancelledAfterAPartialFillIsFinal()
        {
            Assert.Equal(OrderStatus.Cancelled, KrakenVenueAdapter.MapStatus("canceled", 1m, 0.3m));
            Assert.Equal(OrderStatus.PartiallyFilled, KrakenVenueAdapter.MapStatus("open", 1m, 0.3m));
        }

        [Fact]
        public void KrakenOnlyStripsLegacyPrefixes()
        {
            Assert.Equal("BTC", KrakenVenueAdapter.NormalizeAsset("XXBT"));
            Assert.Equal("DOGE", KrakenVenueAdapter.NormalizeAsset("XXDG"));
            Assert.Equal("GBP", KrakenVenueAdapter.NormalizeAsset("ZGBP"));
            Assert.Equal("ZEUS", KrakenVenueAdapter.NormalizeAsset("ZEUS"));
            Assert.Equal("XCN", KrakenVenueAdapter.NormalizeAsset("XCN"));
            Assert.Equal("XTZ", KrakenVenueAdapter.NormalizeAsset("XTZ"));
        }
    }
}
