using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Venues;
using System.Net;
using System.Text;
using Xunit;

namespace Omnipotent.Tests.OmniTrader.AuditFixes.P049
{
    /// <summary>The adapter against a scripted Trading 212: a book, a paged history, and a clock that
    /// moves only when the adapter waits.</summary>
    public class Trading212OrderHistoryTests
    {
        private const int PageSize = 50;

        private sealed class FakeT212 : HttpMessageHandler
        {
            public DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            public TimeSpan Waited;
            public readonly Dictionary<string, JObject> Book = new();
            /// <summary>Newest first, one row per fill.</summary>
            public readonly List<JObject> History = new();
            public HttpStatusCode HistoryStatus = HttpStatusCode.OK;
            public HttpStatusCode SubmitStatus = HttpStatusCode.OK;
            public readonly List<string> HistoryCalls = new();
            public readonly Trading212VenueAdapter Adapter;

            public FakeT212() => Adapter = new Trading212VenueAdapter("key", "secret", TradingEnvironment.Demo, null!, this,
                () => Now, (wait, _) => { Now += wait; Waited += wait; return Task.CompletedTask; });

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Now += TimeSpan.FromMilliseconds(50);
                string path = request.RequestUri!.PathAndQuery.Replace("/api/v0", "");
                if (request.Method == HttpMethod.Post) return Reply(SubmitStatus, new JObject());
                if (path.StartsWith("/equity/history/orders"))
                {
                    HistoryCalls.Add(path);
                    if (HistoryStatus != HttpStatusCode.OK) return Reply(HistoryStatus, new JObject());
                    int at = path.IndexOf("cursor=");
                    int start = at < 0 ? 0 : int.Parse(path[(at + 7)..]);
                    var page = new JObject { ["items"] = new JArray(History.Skip(start).Take(PageSize)) };
                    if (start + PageSize < History.Count)
                        page["nextPagePath"] = $"/api/v0/equity/history/orders?limit=50&cursor={start + PageSize}";
                    return Reply(HttpStatusCode.OK, page);
                }
                if (path == "/equity/orders") return Reply(HttpStatusCode.OK, new JArray(Book.Values));
                if (path.StartsWith("/equity/orders/"))
                    return Book.TryGetValue(path["/equity/orders/".Length..], out var order)
                        ? Reply(HttpStatusCode.OK, order) : Reply(HttpStatusCode.NotFound, new JObject());
                return Reply(HttpStatusCode.OK, new JObject { ["currency"] = "GBP", ["id"] = "1" });
            }

            private static Task<HttpResponseMessage> Reply(HttpStatusCode status, JToken body)
                => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json") });

            /// <summary>One order, asked for on its own, the way reconciliation does it.</summary>
            public async Task<VenueOrderSnapshot?> Ask(string id) => (await Adapter.QueryOrdersAsync(new[] { id })).SingleOrDefault();
            public void NextPass() => Now += TimeSpan.FromMinutes(5);

            public void Fillers(int count, int firstId = 900_000)
            {
                for (int i = 0; i < count; i++) History.Add(Row((firstId + i).ToString(), 1m, 1m, 5m, Now.AddDays(-1).AddMinutes(-History.Count)));
            }
        }

        private static JObject Order(string id, decimal quantity, decimal? filled, string status, DateTime created) => new()
        {
            ["id"] = id, ["ticker"] = "AAPL_US_EQ", ["side"] = "BUY", ["quantity"] = quantity,
            ["filledQuantity"] = filled, ["status"] = status, ["createdAt"] = created.ToString("o")
        };

        private static JObject Row(string id, decimal quantity, decimal fillQuantity, decimal price, DateTime created, string fillId = "f", string status = "FILLED") => new()
        {
            ["order"] = Order(id, quantity, quantity, status, created),
            ["fill"] = new JObject { ["id"] = id + fillId, ["quantity"] = fillQuantity, ["price"] = price }
        };

        // ── a key without the history scope ───────────────────────────────────────

        [Fact]
        public async Task AKeyThatMayNotReadHistoryKeepsWorkingForEverythingElse()
        {
            var t212 = new FakeT212 { HistoryStatus = HttpStatusCode.Forbidden };
            Assert.True(await t212.Adapter.ConnectAsync());

            for (int id = 1; id <= 6; id++) Assert.Null(await t212.Ask(id.ToString()));

            Assert.False(t212.Adapter.Auth.IsOpen);
            Assert.Single(t212.HistoryCalls);
            Assert.True(t212.Adapter.Health.OrderPathHealthy);
            Assert.Contains("history:orders", t212.Adapter.Health.Channels.Single(c => c.Channel == "t212-history").LastError);

            // Even one refusal per cooldown, for hours, never adds up to a rejected credential.
            for (int i = 0; i < 6; i++) { t212.Now += TimeSpan.FromHours(2); Assert.Null(await t212.Ask("1")); }
            Assert.Equal(7, t212.HistoryCalls.Count);
            Assert.False(t212.Adapter.Auth.IsOpen);

            // Reconnecting, once the key has the scope, reads history straight away.
            t212.HistoryStatus = HttpStatusCode.OK;
            t212.History.Add(Row("1", 3m, 3m, 190.5m, t212.Now));
            await t212.Adapter.ConnectAsync();
            Assert.Equal(190.5m, (await t212.Ask("1"))!.AverageFillPrice);
        }

        [Fact]
        public async Task ARejectedKeyOnHistoryStillOpensTheBreaker()
        {
            var t212 = new FakeT212 { HistoryStatus = HttpStatusCode.Unauthorized };

            for (int i = 0; i < 3; i++)
                await Assert.ThrowsAsync<Trading212ApiException>(() => t212.Ask("1"));

            Assert.True(t212.Adapter.Auth.IsOpen);
        }

        [Fact]
        public async Task AnUnknownSubmissionIsStillFoundOnTheBookWhenHistoryIsRefused()
        {
            var t212 = new FakeT212 { HistoryStatus = HttpStatusCode.Forbidden, SubmitStatus = HttpStatusCode.BadGateway };
            Assert.Equal(SubmissionOutcome.Unknown, (await Submit(t212, "OTREF", 3m)).Outcome);
            t212.Book["55"] = Order("55", 3m, 0m, "NEW", t212.Now);

            var found = await t212.Ask("OTREF");

            Assert.Equal("55", found!.VenueOrderId);
            Assert.Equal(OrderStatus.Open, found.Status);
        }

        private static Task<VenueSubmissionResult> Submit(FakeT212 t212, string reference, decimal quantity)
            => t212.Adapter.SubmitOrderAsync(new OrderRequest
            {
                IntentId = reference, Side = OrderSide.Buy, Type = OrderType.Market, Symbol = "AAPL_US_EQ", Qty = quantity
            }, reference);

        // ── orders filled in several executions ───────────────────────────────────

        [Fact]
        public async Task AnOrderFilledInPartsIsPricedAtTheWeightedAverage()
        {
            var t212 = new FakeT212();
            t212.History.Add(Row("7", 100m, 40m, 10.50m, t212.Now, "b"));
            t212.History.Add(Row("7", 100m, 60m, 10.00m, t212.Now, "a"));

            var order = await t212.Ask("7");

            Assert.Equal(OrderStatus.Filled, order!.Status);
            Assert.Equal(100m, order.FilledQuantity);
            Assert.Equal(10.20m, order.AverageFillPrice);
        }

        [Fact]
        public async Task FillsSplitAcrossAPageBoundaryAreAllRead()
        {
            var t212 = new FakeT212();
            t212.Fillers(PageSize - 1);
            t212.History.Add(Row("7", 100m, 40m, 10.50m, t212.Now.AddDays(-2), "b"));
            t212.History.Add(Row("7", 100m, 60m, 10.00m, t212.Now.AddDays(-2), "a"));

            var order = await t212.Ask("7");

            Assert.Equal(100m, order!.FilledQuantity);
            Assert.Equal(10.20m, order.AverageFillPrice);
            Assert.Equal(2, t212.HistoryCalls.Count);
        }

        [Fact]
        public async Task AnOrderWithAFillStillMissingIsNotBookedAtAPartialPrice()
        {
            var t212 = new FakeT212();
            t212.History.Add(Row("7", 100m, 40m, 10.50m, t212.Now, "b"));
            Assert.Null(await t212.Ask("7"));

            t212.History.Insert(0, Row("7", 100m, 60m, 10.00m, t212.Now, "a"));
            t212.NextPass();
            Assert.Equal(10.20m, (await t212.Ask("7"))!.AverageFillPrice);
        }

        [Fact]
        public async Task AnUnknownSubmissionFilledInPartsIsPricedTheSameWay()
        {
            var t212 = new FakeT212 { SubmitStatus = HttpStatusCode.BadGateway };
            await Submit(t212, "OTREF", 100m);
            t212.History.Add(Row("7", 100m, 40m, 10.50m, t212.Now, "b"));
            t212.History.Add(Row("7", 100m, 60m, 10.00m, t212.Now, "a"));

            var order = await t212.Ask("OTREF");

            Assert.Equal("7", order!.VenueOrderId);
            Assert.Equal(100m, order.FilledQuantity);
            Assert.Equal(10.20m, order.AverageFillPrice);
        }

        // ── fills the book reports without a price ────────────────────────────────

        [Theory]
        [InlineData("PARTIALLY_FILLED", 4)]
        [InlineData("FILLED", 10)]
        public async Task AFillWithoutAPriceIsHeldBackUntilHistoryHasIt(string status, int filled)
        {
            var t212 = new FakeT212();
            t212.Book["8"] = Order("8", 10m, filled, status, t212.Now);
            Assert.Null(await t212.Ask("8"));

            var row = Row("8", 10m, filled, 21m, t212.Now, status: status);
            row["order"]!["filledQuantity"] = filled;
            t212.History.Add(row);
            t212.NextPass();
            var order = await t212.Ask("8");

            Assert.Equal((decimal)filled, order!.FilledQuantity);
            Assert.Equal(21m, order.AverageFillPrice);
        }

        [Fact]
        public async Task ARestingOrderNeedsNoHistory()
        {
            var t212 = new FakeT212();
            t212.Book["8"] = Order("8", 10m, 0m, "NEW", t212.Now);

            Assert.Equal(OrderStatus.Open, (await t212.Ask("8"))!.Status);
            Assert.Empty(t212.HistoryCalls);
        }

        // ── history that lags the book ────────────────────────────────────────────

        private static JObject Partial(string id, decimal quantity, decimal filled, decimal price, DateTime created, string fillId = "a")
        {
            var row = Row(id, quantity, filled, price, created, fillId, "PARTIALLY_FILLED");
            row["order"]!["filledQuantity"] = filled;
            return row;
        }

        /// <summary>History catches up: the order's old row now says filled, with the last fill above it.</summary>
        private static void Complete(FakeT212 t212, string id, decimal quantity, decimal lastFill, decimal price)
        {
            int at = t212.History.FindIndex(r => r["order"]!["id"]!.Value<string>() == id);
            var old = t212.History[at];
            var created = old["order"]!["createdAt"]!.Value<DateTime>();
            t212.History[at] = Row(id, quantity, old["fill"]!["quantity"]!.Value<decimal>(), old["fill"]!["price"]!.Value<decimal>(), created, "a");
            t212.History.Insert(at, Row(id, quantity, lastFill, price, created, "b"));
        }

        [Theory]
        [InlineData(0, 0)]    // on the newest page both times
        [InlineData(20, 40)]  // pushed off the newest page in between
        [InlineData(49, 1)]   // the last row of the newest page, pushed off by one
        [InlineData(120, 0)]  // on the third page
        [InlineData(99, 1)]   // the last row of the second page, pushed on to the third
        public async Task AnOrderOffTheBookIsReadAgainUntilHistoryHasItsLastFill(int rowsAbove, int newRows)
        {
            var t212 = new FakeT212();
            t212.Book["7"] = Order("7", 100m, 0m, "NEW", t212.Now);
            await t212.Ask("7");
            t212.Book.Remove("7");
            t212.Fillers(rowsAbove);
            t212.History.Add(Partial("7", 100m, 40m, 10.50m, t212.Now));
            t212.Fillers(100, firstId: 700_000);

            VenueOrderSnapshot? partial = null;
            for (int pass = 0; pass < 2 && partial == null; pass++) { partial = await t212.Ask("7"); t212.NextPass(); }
            Assert.Equal(40m, partial!.FilledQuantity);
            Assert.Equal(OrderStatus.PartiallyFilled, partial.Status);

            Complete(t212, "7", 100m, 60m, 10.00m);
            for (int i = 0; i < newRows; i++) t212.History.Insert(0, Row((600_000 + i).ToString(), 1m, 1m, 5m, t212.Now));
            int before = t212.HistoryCalls.Count;
            var order = await t212.Ask("7");

            Assert.Equal(OrderStatus.Filled, order!.Status);
            Assert.Equal(100m, order.FilledQuantity);
            Assert.Equal(10.20m, order.AverageFillPrice);
            Assert.InRange(t212.HistoryCalls.Count - before, 1, 3);
        }

        [Fact]
        public async Task AFilledRowWhoseLastFillIsMissingIsReadAgainOnItsOwnPage()
        {
            var t212 = new FakeT212();
            t212.Fillers(70);
            t212.History.Add(Row("7", 100m, 40m, 10.50m, t212.Now.AddDays(-2), "a"));
            t212.Fillers(60, firstId: 700_000);
            Assert.Null(await t212.Ask("7")); // reads to the end of history

            t212.NextPass();
            Complete(t212, "7", 100m, 60m, 10.00m);
            Assert.Equal(10.20m, (await t212.Ask("7"))!.AverageFillPrice);
        }

        [Theory]
        [InlineData(49)] // its newest fill ends the newest page
        [InlineData(99)] // its newest fill ends the second page
        public async Task FillsThatCrossOntoAPageAlreadyReadAreFound(int rowsAbove)
        {
            var t212 = new FakeT212();
            t212.Fillers(rowsAbove);
            t212.History.Add(Row("7", 100m, 40m, 10.50m, t212.Now.AddDays(-2), "a"));
            t212.Fillers(40, firstId: 700_000);
            Assert.Null(await t212.Ask("7")); // reads to the end of history

            t212.History.Insert(rowsAbove, Row("7", 100m, 30m, 10.00m, t212.Now.AddDays(-2), "b"));
            t212.History.Insert(rowsAbove, Row("7", 100m, 30m, 10.00m, t212.Now.AddDays(-2), "c"));
            VenueOrderSnapshot? order = null;
            for (int pass = 0; pass < 2 && order == null; pass++) { t212.NextPass(); order = await t212.Ask("7"); }

            Assert.Equal(100m, order!.FilledQuantity);
            Assert.Equal(10.20m, order.AverageFillPrice);
        }

        [Fact]
        public async Task HistoryShowingLessThanTheBookOnceDidIsHeldBack()
        {
            var t212 = new FakeT212();
            t212.Book["7"] = Order("7", 100m, 60m, "PARTIALLY_FILLED", t212.Now);
            t212.Book["7"]["filledValue"] = 600m;
            Assert.Equal(60m, (await t212.Ask("7"))!.FilledQuantity);

            t212.Book.Remove("7");
            t212.History.Add(Partial("7", 100m, 40m, 10.50m, t212.Now));
            for (int pass = 0; pass < 2; pass++) { Assert.Null(await t212.Ask("7")); t212.NextPass(); }

            Complete(t212, "7", 100m, 60m, 10.00m);
            Assert.Equal(100m, (await t212.Ask("7"))!.FilledQuantity);
        }

        [Fact]
        public async Task AnUnknownSubmissionFoundPartFilledIsFollowedToItsLastFill()
        {
            var t212 = new FakeT212 { SubmitStatus = HttpStatusCode.BadGateway };
            await Submit(t212, "OTREF", 100m);
            t212.History.Add(Partial("7", 100m, 40m, 10.50m, t212.Now));
            Assert.Equal(40m, (await t212.Ask("OTREF"))!.FilledQuantity);

            t212.NextPass();
            Assert.Equal(40m, (await t212.Ask("7"))!.FilledQuantity);
            Complete(t212, "7", 100m, 60m, 10.00m);
            t212.NextPass();
            Assert.Equal(100m, (await t212.Ask("7"))!.FilledQuantity);

            // A final, priced answer lasts.
            int calls = t212.HistoryCalls.Count;
            t212.NextPass();
            Assert.Equal(100m, (await t212.Ask("7"))!.FilledQuantity);
            Assert.Equal(calls, t212.HistoryCalls.Count);
        }

        [Fact]
        public async Task OrdersStuckPartFilledAndOrdersNotYetFoundDoNotStarveEachOther()
        {
            var t212 = new FakeT212();
            t212.Fillers(60);
            t212.History.Add(Partial("1", 100m, 40m, 10.50m, t212.Now.AddDays(-2)));
            t212.Fillers(60, firstId: 700_000);
            t212.History.Add(Partial("2", 100m, 40m, 10.50m, t212.Now.AddDays(-3)));
            t212.Fillers(400, firstId: 710_000);
            t212.History.Add(Row("3", 2m, 2m, 7m, t212.Now.AddDays(-30)));

            var answered = new Dictionary<string, int> { ["1"] = 0, ["2"] = 0, ["3"] = 0 };
            for (int pass = 0; pass < 14; pass++)
            {
                int before = t212.HistoryCalls.Count;
                foreach (var id in answered.Keys.ToList()) if (await t212.Ask(id) != null) answered[id]++;
                Assert.InRange(t212.HistoryCalls.Count - before, 0, 3);
                t212.NextPass();
            }

            Assert.True(answered.Values.All(n => n >= 3), string.Join(", ", answered));
        }

        // ── one shared walk ───────────────────────────────────────────────────────

        [Fact]
        public async Task ManyStuckOrdersShareOneWalkThatContinuesDeeperEachPass()
        {
            var t212 = new FakeT212();
            t212.Fillers(400);
            var stuck = Enumerable.Range(1, 10).Select(i => i.ToString()).ToList();
            // Nine of them sit on the ninth page; the tenth is not in history at all.
            foreach (var id in stuck.Take(9)) t212.History.Add(Row(id, 2m, 2m, 7m, t212.Now.AddDays(-30)));

            var open = stuck.ToList();
            for (int pass = 0; pass < 6; pass++)
            {
                int callsBefore = t212.HistoryCalls.Count;
                var waitedBefore = t212.Waited;
                // The five-minute loop asks for every open order twice over.
                foreach (var id in open.Concat(open).ToList())
                    if (await t212.Ask(id) is { } order) { Assert.Equal(7m, order.AverageFillPrice); open.Remove(id); }

                Assert.InRange(t212.HistoryCalls.Count - callsBefore, 1, 3);
                Assert.True(t212.Waited - waitedBefore < TimeSpan.FromSeconds(45), $"pass {pass} waited {t212.Waited - waitedBefore}");
                t212.NextPass();
            }

            Assert.Equal(new[] { "10" }, open);
            var older = t212.HistoryCalls.Where(c => c.Contains("cursor=")).ToList();
            Assert.Equal(8, older.Count);
            Assert.Equal(older.Count, older.Distinct().Count());

            // The end is reached: the missing order now costs one read of the newest page per pass.
            int before = t212.HistoryCalls.Count;
            Assert.Null(await t212.Ask("10"));
            Assert.Null(await t212.Ask("10"));
            Assert.Equal(before + 1, t212.HistoryCalls.Count);
        }

        [Fact]
        public async Task PagesReadWhileAnOrderWasStillOnTheBookProveNothingAboutIt()
        {
            var t212 = new FakeT212();
            t212.Fillers(120);
            t212.Book["8"] = Order("8", 10m, 0m, "NEW", t212.Now);
            Assert.NotNull(await t212.Ask("8"));
            Assert.Null(await t212.Ask("1")); // walks all three pages to the end

            // It fills, and history lists it by its creation time: on a page already read.
            t212.Book.Remove("8");
            t212.History.Insert(70, Row("8", 10m, 10m, 21m, t212.Now.AddDays(-1)));
            VenueOrderSnapshot? found = null;
            for (int pass = 0; pass < 2 && found == null; pass++) { t212.NextPass(); found = await t212.Ask("8"); }

            Assert.Equal(21m, found!.AverageFillPrice);
        }

        [Fact]
        public async Task MoreNewOrdersThanOnePageHoldsLeavesNoGap()
        {
            var t212 = new FakeT212();
            t212.Fillers(60);
            Assert.Null(await t212.Ask("1")); // reads to the end

            var known = t212.History.ToList();
            t212.History.Clear();
            t212.Fillers(80, firstId: 800_000);
            t212.History.Add(Row("2", 2m, 2m, 7m, t212.Now));
            t212.History.AddRange(known);
            t212.NextPass();

            Assert.Equal(7m, (await t212.Ask("2"))!.AverageFillPrice);
        }

        [Fact]
        public async Task AFreshOrderNotYetInHistoryDoesNotHoldTheCallerForOlderPages()
        {
            var t212 = new FakeT212();
            t212.Fillers(200);
            t212.Book["8"] = Order("8", 10m, 0m, "NEW", t212.Now);
            await t212.Ask("8");
            t212.Book.Remove("8");

            Assert.Null(await t212.Ask("8"));
            Assert.Single(t212.HistoryCalls);

            t212.History.Insert(0, Row("8", 10m, 10m, 21m, t212.Now));
            t212.NextPass();
            Assert.Equal(21m, (await t212.Ask("8"))!.AverageFillPrice);
        }
    }
}
