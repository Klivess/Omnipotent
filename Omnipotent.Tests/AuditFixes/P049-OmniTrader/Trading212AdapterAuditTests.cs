using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Venues;
using Xunit;

namespace Omnipotent.Tests.OmniTrader.AuditFixes.P049
{
    public class Trading212AdapterAuditTests
    {
        private static VenueOrderSnapshot Single(params JObject[] rows)
        {
            var orders = new Dictionary<string, Trading212VenueAdapter.HistoryOrder>();
            Trading212VenueAdapter.ReadHistoryPage(new JObject { ["items"] = new JArray(rows) }, orders, DateTime.UtcNow);
            return Assert.Single(orders).Value.Resolve()!;
        }

        private static JObject Json(string text) => JObject.Parse(text.Replace('\'', '"'));

        [Fact]
        public void AFilledOrderIsReadFromTheCurrentHistoryShape()
        {
            // A filled order has left the pending book; history is where its fill is booked from.
            var page = Json(@"{ 'items': [ {
                'order': { 'id': 4242, 'ticker': 'AAPL_US_EQ', 'quantity': 3, 'filledQuantity': 3,
                           'side': 'BUY', 'status': 'FILLED', 'createdAt': '2026-12-01T10:00:00Z' },
                'fill': { 'id': 1, 'price': 190.5, 'quantity': 3, 'filledAt': '2026-12-01T10:00:01Z' } } ],
                'nextPagePath': '/api/v0/equity/history/orders?limit=50&cursor=99' }");

            var order = Single((JObject)page["items"]![0]!);

            Assert.Equal("4242", order.VenueOrderId);
            Assert.Equal("AAPL_US_EQ", order.VenueSymbol);
            Assert.Equal(OrderStatus.Filled, order.Status);
            Assert.Equal(OrderSide.Buy, order.Side);
            Assert.Equal(3m, order.FilledQuantity);
            Assert.Equal(190.5m, order.AverageFillPrice);
            Assert.Equal(new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), order.CreatedUtc);
            Assert.Equal("/equity/history/orders?limit=50&cursor=99", Trading212VenueAdapter.NextHistoryPath(page));
        }

        [Fact]
        public void TheOlderFlatHistoryShapeStillResolves()
        {
            var row = Json(@"{ 'id': 77, 'ticker': 'VUSAl_EQ', 'orderedQuantity': -2, 'filledQuantity': -2,
                               'fillPrice': 80.25, 'status': 'FILLED', 'dateCreated': '2026-12-01T10:00:00Z' }");

            var order = Single(row);

            Assert.Equal(OrderSide.Sell, order.Side);
            Assert.Equal(2m, order.Quantity);
            Assert.Equal(2m, order.FilledQuantity);
            Assert.Equal(80.25m, order.AverageFillPrice);
        }

        [Fact]
        public void AnUnknownSubmissionMatchesOnlyASingleOrderOfTheSameShapeAndTime()
        {
            var at = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
            var submission = new Trading212VenueAdapter.PendingSubmission("AAPL_US_EQ", OrderSide.Buy, 3m, at);
            VenueOrderSnapshot Order(string id, decimal qty, DateTime created, OrderSide side = OrderSide.Buy) => new()
            {
                Venue = VenueId.Trading212, VenueOrderId = id, VenueSymbol = "AAPL_US_EQ",
                Side = side, Quantity = qty, Status = OrderStatus.Filled, CreatedUtc = created
            };

            var placed = Order("1", 3m, at.AddSeconds(2));
            Assert.Same(placed, Trading212VenueAdapter.MatchSubmission(submission,
                new[] { placed, Order("2", 4m, at), Order("3", 3m, at.AddHours(-1)), Order("4", 3m, at, OrderSide.Sell) },
                _ => false));

            // Two candidates prove nothing: the order stays unknown for a person to settle.
            Assert.Null(Trading212VenueAdapter.MatchSubmission(submission,
                new[] { placed, Order("5", 3m, at.AddSeconds(5)) }, _ => false));

            // An order already known to be another platform order is never claimed twice.
            Assert.Null(Trading212VenueAdapter.MatchSubmission(submission, new[] { placed }, id => id == "1"));
        }

        [Fact]
        public void HistoryHasItsOwnPace()
        {
            var history = Trading212VenueAdapter.LimitFor("/equity/history/orders?limit=50&ticker=AAPL_US_EQ");
            var read = Trading212VenueAdapter.LimitFor("/equity/orders/987654321");

            Assert.NotNull(history);
            Assert.NotEqual(read!.Value.Bucket, history!.Value.Bucket);
            Assert.True(history.Value.MinInterval >= TimeSpan.FromSeconds(10));
        }

        [Fact]
        public async Task AReferenceTrading212NeverIssuedIsNotLookedUpById()
        {
            // An "OT…" client reference with no recorded submission (e.g. after a restart) cannot be
            // known to T212; asking for it would only spend a paced call on a certain 404.
            var adapter = new Trading212VenueAdapter("key", null, TradingEnvironment.Demo, null!);

            var found = await adapter.QueryOrdersAsync(new[] { "OT0123456789ABCDEF0123" });

            Assert.Empty(found);
        }
    }
}
