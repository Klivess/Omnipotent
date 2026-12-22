using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.Persistence;

namespace Omnipotent.Services.OmniTrader.Sessions
{
    /// <summary>A fill increment the desk has stored, for the session to book into its own ledger.</summary>
    public sealed class LiveFill
    {
        public required FillEvent Fill { get; init; }
        public required OrderSide Side { get; init; }
    }

    /// <summary>A flatten that could not show the deployment flat with nothing resting at the venue.</summary>
    public sealed class LiveFlattenException : Exception
    {
        public LiveFlattenException(string message) : base(message) { }
    }

    /// <summary>What the desk has to look up at a venue beyond an order's own state.</summary>
    public interface ICloseLegLookup
    {
        /// <summary>The conditional close orders the venue opened for an executed entry.</summary>
        Task<IReadOnlyList<string>> FindCloseLegsAsync(string parentExchangeOrderId, DateTime placedUtc, CancellationToken ct);

        /// <summary>The exchange id of an order sent with this client id; null when the venue has none.
        /// Throws when the venue could not be asked.</summary>
        Task<string?> FindByClientIdAsync(string clientOrderId, CancellationToken ct);
    }

    /// <summary>
    /// Kraken opens an entry's attached close (close[ordertype]) as an order of its own once the entry
    /// executes, with its own txid and refid = the entry's txid.
    /// </summary>
    public sealed class KrakenCloseLegs : ICloseLegLookup
    {
        private readonly KrakenOrderRouter router;

        public KrakenCloseLegs(KrakenOrderRouter router) => this.router = router;

        public async Task<IReadOnlyList<string>> FindCloseLegsAsync(string parentExchangeOrderId, DateTime placedUtc, CancellationToken ct)
        {
            var open = await router.QueryPrivateAsync("/0/private/OpenOrders", null, ct);
            long since = new DateTimeOffset(placedUtc.AddMinutes(-5)).ToUnixTimeSeconds();
            var closed = await router.QueryPrivateAsync("/0/private/ClosedOrders",
                new Dictionary<string, string> { ["start"] = since.ToString(System.Globalization.CultureInfo.InvariantCulture) }, ct);
            return Parse(open, "open", parentExchangeOrderId).Concat(Parse(closed, "closed", parentExchangeOrderId)).Distinct().ToList();
        }

        public async Task<string?> FindByClientIdAsync(string clientOrderId, CancellationToken ct)
        {
            static string Bare(string? id) => (id ?? "").Replace("-", "").ToLowerInvariant();
            foreach (var (path, container) in new[] { ("/0/private/OpenOrders", "open"), ("/0/private/ClosedOrders", "closed") })
            {
                var response = await router.QueryPrivateAsync(path, new Dictionary<string, string> { ["cl_ord_id"] = clientOrderId }, ct);
                var id = Select(response, container, o => Bare((string?)o["cl_ord_id"]) == Bare(clientOrderId)).FirstOrDefault();
                if (id != null) return id;
            }
            return null;
        }

        /// <summary>Txids in an OpenOrders/ClosedOrders response whose refid is the parent. Pure, for tests.</summary>
        public static IReadOnlyList<string> Parse(JObject response, string container, string parentExchangeOrderId)
            => Select(response, container, o => string.Equals((string?)o["refid"], parentExchangeOrderId, StringComparison.Ordinal));

        private static IReadOnlyList<string> Select(JObject response, string container, Func<JObject, bool> matches)
        {
            if (response["error"] is JArray { Count: > 0 } errors) throw new InvalidOperationException("Kraken: " + string.Join(", ", errors));
            if (response["result"]?[container] is not JObject orders) return Array.Empty<string>();
            return orders.Properties().Where(p => p.Value is JObject o && matches(o)).Select(p => p.Name).ToList();
        }
    }

    /// <summary>
    /// Real-money order bookkeeping for one live deployment, shared by <see cref="LiveSession"/> and
    /// <see cref="MultiAssetSession"/>:
    /// <list type="bullet">
    /// <item>an order's row is written before it is sent, so a failed write can never leave an order at the
    /// venue that dedupe and cancel cannot see, and one that cannot be written is not sent;</item>
    /// <item>fills are polled by exchange id and stored, and each increment is handed to the session;</item>
    /// <item>an entry's attached close (one leg; Kraken holds one per entry, the stop when both are set) is
    /// found once the entry executes and tracked like any order, so a stop-out reaches the ledger;</item>
    /// <item>the other leg is the desk's: when a bar touches the take-profit the stop is cancelled first and
    /// the rest closed at market, retried until it goes through; when the position is closed or reduced another
    /// way the legs are cancelled or cut down to it, so exits can never sell more than is held;</item>
    /// <item>an order whose outcome the venue could not tell is looked up by its client id until it is found
    /// or shown absent, and is never sent again before that;</item>
    /// <item>while the desk's own closing order is going out or unsettled, or a market order's outcome is
    /// unknown, the strategy's orders on that side of the symbol are refused: the position it sees is stale.</item>
    /// </list>
    /// Every operation that walks the tracked orders runs under one gate; placing only takes the lock, so a
    /// strategy may place or cancel from its fill callback.
    /// </summary>
    public sealed class LiveOrderDesk
    {
        private sealed class Tracked
        {
            public required string InternalId { get; init; }
            public required string IntentId { get; init; }
            public required string Symbol { get; init; }
            public required OrderSide Side { get; init; }
            public OrderType Type { get; init; }
            public decimal SeenQty { get; set; }
            public decimal SeenFee { get; set; }
            public Bracket? Bracket { get; init; }
            public bool IsCloseLeg { get; init; }
        }

        private sealed class Bracket
        {
            public required string ParentId { get; init; }
            public required string ParentIntentId { get; init; }
            public required string Symbol { get; init; }
            public required OrderSide EntrySide { get; init; }
            /// <summary>The leg the venue holds: the stop when both were asked for.</summary>
            public required OrderType LegType { get; init; }
            public decimal? StopLoss { get; init; }
            public decimal? TakeProfit { get; init; }
            public required DateTime PlacedUtc { get; init; }
            /// <summary>When the entry went on: a market order when it was placed, any other when its first
            /// fill was seen. Prices printed before it say nothing about the take-profit.</summary>
            public DateTime? EnteredUtc { get; set; }
            public decimal FilledQty { get; set; }
            /// <summary>Closed by this bracket's own orders: venue legs, replaced stops, take-profit exits.</summary>
            public decimal LegFilledQty { get; set; }
            /// <summary>Closed by other orders (a strategy exit, a rebalance), so no longer this bracket's to close.</summary>
            public decimal ReducedBy { get; set; }
            /// <summary>The <see cref="ReducedBy"/> the resting legs were sized for.</summary>
            public decimal LegReducedBy { get; set; }
            public decimal Remaining => Math.Max(0m, FilledQty - LegFilledQty - ReducedBy);
            /// <summary>The take-profit was reached: the stop comes off and the rest is closed, however many passes it takes.</summary>
            public bool ExitPending { get; set; }
            public string? ExitId { get; set; }
            /// <summary>The exit is being carried out right now (stop coming off, market order going out).</summary>
            public bool ExitUnderWay { get; set; }
            /// <summary>The leg came off to be cut down and its smaller replacement has not been accepted yet.</summary>
            public bool StopPending { get; set; }
            /// <summary>Passes in a row whose replacement was refused; from the third on, retries are spaced out
            /// (a rest below the venue's minimum size is refused every time).</summary>
            public int Refusals { get; set; }
            public DateTime RetryUtc { get; set; }
            public bool ParentClosed { get; set; }
            public bool CheckedAfterClose { get; set; }
            public List<string> LegIds { get; } = new();
            public int Lookups { get; set; }
            public bool LegMissing { get; set; }
            public bool Done { get; set; }
            public OrderSide ExitSide => EntrySide == OrderSide.Buy ? OrderSide.Sell : OrderSide.Buy;
        }

        /// <summary>An order sent whose outcome is unknown: the venue gave neither a refusal nor an id.</summary>
        private sealed class Unresolved
        {
            public required OrderIntent Order { get; init; }
            public Bracket? Closes { get; init; }
            public int Misses { get; set; }
        }

        /// <summary>Kraken's QueryOrders takes at most 50 ids and refuses the whole call above that.</summary>
        private const int QueryBatch = 50;
        // Venue quantities have 8 decimals; anything smaller is arithmetic residue.
        private const decimal Dust = 1e-9m;

        private readonly string deploymentId;
        private readonly IOrderRouter exchange;
        private readonly OrderRepository orderRepo;
        private readonly FillRepository fillRepo;
        private readonly Action<string> log;
        private readonly Action<string, Exception?> err;
        private readonly ICloseLegLookup? legLookup;

        private readonly object sync = new();
        private readonly Dictionary<string, Tracked> tracked = new(StringComparer.Ordinal);
        private readonly List<Bracket> brackets = new();
        private readonly List<Unresolved> unresolved = new();
        // The strategy's market orders between the check that let them through and the venue's answer.
        private readonly List<OrderRequest> sending = new();
        private readonly HashSet<string> unanswered = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim gate = new(1, 1);

        public LiveOrderDesk(string deploymentId, IOrderRouter exchange, OrderRepository orderRepo, FillRepository fillRepo,
            Action<string> log, Action<string, Exception?> err, ICloseLegLookup? legLookup = null)
        {
            this.deploymentId = deploymentId;
            this.exchange = exchange;
            this.orderRepo = orderRepo;
            this.fillRepo = fillRepo;
            this.log = log;
            this.err = err;
            this.legLookup = legLookup ?? exchange as ICloseLegLookup ?? (exchange is KrakenOrderRouter kraken ? new KrakenCloseLegs(kraken) : null);
        }

        /// <summary>Orders or brackets still being followed at the venue.</summary>
        public bool HasWork { get { lock (sync) return tracked.Count > 0 || brackets.Count > 0 || unresolved.Count > 0; } }

        /// <summary>A market order is out whose fill has not been seen, or an order's outcome is unknown: worth
        /// asking about again within seconds.</summary>
        public bool HasUnsettledOrder { get { lock (sync) return unresolved.Count > 0 || tracked.Values.Any(t => t.Type == OrderType.Market); } }

        /// <summary>How long after sending an order the venue does not know is taken as never placed.</summary>
        internal TimeSpan AbsentAfter { get; set; } = TimeSpan.FromMinutes(2);

        public int TrackedCount { get { lock (sync) return tracked.Count; } }

        // ── placing ──────────────────────────────────────────────────────────────

        /// <summary>Place a strategy's order. Refused while an order on that side of the symbol is unsettled in a
        /// way the strategy cannot see (see <see cref="UnsettledOnSide"/>); no row is written, so it may be sent again.</summary>
        public async Task<OrderIntent> PlaceAsync(OrderRequest req, CancellationToken ct)
        {
            string? unsettled;
            lock (sync)
            {
                unsettled = UnsettledOnSide(req);
                if (unsettled == null && req.Type == OrderType.Market) sending.Add(req);
            }
            if (unsettled != null)
            {
                err($"[{deploymentId}] order {req.IntentId} ({req.Side} {req.Qty} {req.Symbol}) not sent: {unsettled}", null);
                return new OrderIntent
                {
                    Id = Guid.NewGuid().ToString("N"), IntentId = req.IntentId, DeploymentId = deploymentId, Request = req,
                    Status = OrderStatus.Rejected, PlacedUtc = DateTime.UtcNow, Error = "Not sent: " + unsettled,
                };
            }
            try { return await PlaceAsync(req, null, ct); }
            finally { lock (sync) sending.Remove(req); }
        }

        // Why an order on this side would act on a position that is about to change; null when none would.
        // Call under the lock.
        private string? UnsettledOnSide(OrderRequest req)
        {
            bool Same(OrderSide side, string symbol) => side == req.Side && string.Equals(symbol, req.Symbol, StringComparison.OrdinalIgnoreCase);
            if (brackets.Any(b => b.ExitUnderWay && Same(b.ExitSide, b.Symbol))
                || tracked.Values.Any(t => t.IsCloseLeg && t.Type == OrderType.Market && Same(t.Side, t.Symbol)))
                return "the take-profit exit on this side has not settled yet";
            if (unresolved.Any(u => u.Order.Request.Type == OrderType.Market && Same(u.Order.Request.Side, u.Order.Request.Symbol)))
                return "the outcome of an earlier market order on this side is still unknown";
            return null;
        }

        private async Task<OrderIntent> PlaceAsync(OrderRequest req, Bracket? closes, CancellationToken ct)
        {
            var row = new OrderIntent
            {
                Id = Guid.NewGuid().ToString("N"), IntentId = req.IntentId, DeploymentId = deploymentId,
                Request = req, Status = OrderStatus.Pending, PlacedUtc = DateTime.UtcNow,
            };
            try { await orderRepo.InsertAsync(row, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                err($"[{deploymentId}] order {req.IntentId} could not be recorded, so it was not sent", ex);
                return new OrderIntent
                {
                    Id = row.Id, IntentId = req.IntentId, DeploymentId = deploymentId, Request = req,
                    Status = OrderStatus.Rejected, PlacedUtc = row.PlacedUtc, Error = "Not sent: the order could not be recorded (" + ex.Message + ")",
                };
            }

            // Once the row exists the venue call is not cancelled by the caller: an abandoned request has an
            // unknown outcome, and a strategy's 10 s budget running out is no reason to create one.
            var placed = await exchange.PlaceOrderAsync(deploymentId, req, CancellationToken.None);
            // The firm gate may have sent only the part that closes, without its stop or target.
            req = placed.Request;
            var result = new OrderIntent
            {
                Id = row.Id, IntentId = req.IntentId, DeploymentId = deploymentId, Request = req,
                Status = placed.Status, PlacedUtc = row.PlacedUtc, ExchangeOrderId = placed.ExchangeOrderId, Error = placed.Error,
            };
            if (result.Status != OrderStatus.Rejected)
            {
                if (string.IsNullOrEmpty(result.ExchangeOrderId))
                {
                    lock (sync) unresolved.Add(new Unresolved { Order = result, Closes = closes });
                    err($"[{deploymentId}] the outcome of order {req.IntentId} ({req.Side} {req.Qty} {req.Symbol}) is unknown: {result.Error ?? "no exchange id"}; looking it up by its client id", null);
                }
                else Track(result, req, closes);
            }
            try { await orderRepo.UpdateStatusAsync(row.Id, result.Status, result.ExchangeOrderId, result.Error, CancellationToken.None, req.Qty); }
            catch (Exception ex) { err($"[{deploymentId}] order {req.IntentId} ({result.ExchangeOrderId}) was sent but its row could not be updated; the session still follows it", ex); }
            return result;
        }

        private void Track(OrderIntent placed, OrderRequest req, Bracket? closes)
        {
            Bracket? bracket = closes;
            if (closes == null && (req.StopLossPrice.HasValue || req.TakeProfitPrice.HasValue))
            {
                bracket = new Bracket
                {
                    ParentId = placed.ExchangeOrderId!, ParentIntentId = req.IntentId, Symbol = req.Symbol, EntrySide = req.Side,
                    LegType = req.StopLossPrice.HasValue ? OrderType.StopLoss : OrderType.TakeProfit,
                    StopLoss = req.StopLossPrice, TakeProfit = req.TakeProfitPrice, PlacedUtc = placed.PlacedUtc,
                    EnteredUtc = req.Type == OrderType.Market ? placed.PlacedUtc : null,
                };
            }
            lock (sync)
            {
                tracked[placed.ExchangeOrderId!] = new Tracked
                {
                    InternalId = placed.Id, IntentId = req.IntentId, Symbol = req.Symbol, Side = req.Side, Type = req.Type,
                    Bracket = bracket, IsCloseLeg = closes != null,
                };
                if (closes != null)
                {
                    closes.LegIds.Add(placed.ExchangeOrderId!);
                    if (req.Type == OrderType.Market) closes.ExitId = placed.ExchangeOrderId;
                }
                else if (bracket != null) brackets.Add(bracket);
            }
        }

        /// <summary>Cancel a strategy's own order by intent. False when the desk does not follow it.</summary>
        public async Task<bool> CancelByIntentAsync(string intentId)
        {
            string? id;
            lock (sync) id = tracked.FirstOrDefault(kv => kv.Value.IntentId == intentId && !kv.Value.IsCloseLeg).Key;
            if (id == null) return false;
            await CancelTrackedAsync(id);
            return true;
        }

        // ── reconciling ──────────────────────────────────────────────────────────

        public async Task ReconcileAsync(Func<LiveFill, Task> book, CancellationToken ct)
        {
            if (!HasWork) return;
            await gate.WaitAsync(ct);
            try
            {
                await ResolveUnknownAsync(ct);
                await ProcessFillsAsync(null, book, ct);
                if (await DiscoverLegsAsync(ct)) await ProcessFillsAsync(null, book, ct);
            }
            finally { gate.Release(); }
        }

        /// <summary>Look up orders whose outcome is unknown. One the venue holds is followed from here on; one it
        /// has repeatedly answered it does not have was never placed.</summary>
        private async Task ResolveUnknownAsync(CancellationToken ct)
        {
            if (legLookup == null) return;
            List<Unresolved> waiting;
            lock (sync) waiting = unresolved.ToList();
            foreach (var u in waiting)
            {
                string? id;
                try { id = await legLookup.FindByClientIdAsync(u.Order.IntentId, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { err($"[{deploymentId}] looking up order {u.Order.IntentId} failed; its outcome is still unknown", ex); continue; }

                if (id == null && (++u.Misses < 3 || DateTime.UtcNow - u.Order.PlacedUtc < AbsentAfter)) continue;
                u.Order.ExchangeOrderId = id;
                u.Order.Status = id == null ? OrderStatus.Rejected : OrderStatus.Open;
                if (id != null) Track(u.Order, u.Order.Request, u.Closes);
                lock (sync)
                {
                    // A replacement stop that never got there leaves the position bare: it is placed again.
                    if (id == null && u.Closes != null && u.Order.Request.Type != OrderType.Market) u.Closes.StopPending = true;
                    unresolved.Remove(u);
                }
                err($"[{deploymentId}] order {u.Order.IntentId} " + (id == null ? "is not at the venue: it was never placed" : $"was placed as {id}; following it"), null);
                try { await orderRepo.UpdateStatusAsync(u.Order.Id, u.Order.Status, id, id == null ? "Never reached the venue" : null, CancellationToken.None); }
                catch (Exception ex) { err($"[{deploymentId}] status of {u.Order.IntentId} could not be recorded", ex); }
            }
        }

        private async Task ProcessFillsAsync(IReadOnlyCollection<string>? only, Func<LiveFill, Task> book, CancellationToken ct)
        {
            List<string> ids;
            lock (sync) ids = (only ?? (IEnumerable<string>)tracked.Keys).Where(tracked.ContainsKey).ToList();
            if (ids.Count == 0) return;

            var fills = new List<ExchangeFill>();
            foreach (var batch in ids.Chunk(QueryBatch))
            {
                IReadOnlyList<ExchangeFill> answer;
                try { answer = await exchange.QueryFillsAsync(batch, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { err($"[{deploymentId}] fill reconciliation failed for {batch.Length} order(s)", ex); continue; }
                fills.AddRange(answer);

                // A refused query comes back as an empty list, so silence about an order is reported (once).
                var answered = answer.Select(a => a.ExchangeOrderId).ToHashSet(StringComparer.Ordinal);
                List<string> silent;
                lock (sync)
                {
                    unanswered.ExceptWith(answered);
                    silent = batch.Where(id => !answered.Contains(id) && unanswered.Add(id)).ToList();
                }
                if (silent.Count > 0)
                    err($"[{deploymentId}] the venue's reply left out {silent.Count} of the {batch.Length} order(s) asked about, so their fills are not known: {string.Join(", ", silent.Take(5))}{(silent.Count > 5 ? ", ..." : "")}", null);
            }

            foreach (var ef in fills)
            {
                Tracked? order;
                decimal incQty, incFee;
                lock (sync)
                {
                    if (!tracked.TryGetValue(ef.ExchangeOrderId, out order)) continue;
                    incQty = ef.CumulativeQty - order.SeenQty;
                    incFee = Math.Max(0m, ef.CumulativeFee - order.SeenFee);
                    if (incQty > 1e-12m)
                    {
                        order.SeenQty = ef.CumulativeQty;
                        order.SeenFee = ef.CumulativeFee;
                    }
                    if (order.Bracket is { } b)
                    {
                        if (order.IsCloseLeg) { if (incQty > 1e-12m) b.LegFilledQty += incQty; }
                        else
                        {
                            b.FilledQty = ef.CumulativeQty;
                            if (b.FilledQty > 0m) b.EnteredUtc ??= DateTime.UtcNow;
                            if (ef.Closed) b.ParentClosed = true;
                        }
                    }
                    if (ef.Closed) tracked.Remove(ef.ExchangeOrderId);
                }

                if (incQty > 1e-12m)
                {
                    var fill = new FillEvent
                    {
                        OrderId = order.InternalId, IntentId = order.IntentId, Qty = incQty, Price = ef.AvgPrice, Fee = incFee,
                        FeeCurrency = "USD", FilledUtc = DateTime.UtcNow, Symbol = order.Symbol,
                    };
                    try { await fillRepo.InsertAsync(fill, CancellationToken.None); }
                    catch (Exception ex) { err($"[{deploymentId}] fill for {order.IntentId} could not be recorded", ex); }
                    try { await book(new LiveFill { Fill = fill, Side = ef.Side }); }
                    catch (Exception ex) { err($"[{deploymentId}] booking the fill for {order.IntentId} failed", ex); }
                }
                if (incQty > 1e-12m || ef.Closed)
                {
                    var status = !ef.Closed ? OrderStatus.PartiallyFilled : ef.CumulativeQty > 0m ? OrderStatus.Filled : OrderStatus.Cancelled;
                    try { await orderRepo.UpdateStatusAsync(order.InternalId, status, ct: CancellationToken.None); }
                    catch (Exception ex) { err($"[{deploymentId}] status of {order.IntentId} could not be recorded", ex); }
                }
            }
        }

        /// <summary>Follow the close orders the venue opened for executed entries. True when one was found.</summary>
        private async Task<bool> DiscoverLegsAsync(CancellationToken ct)
        {
            if (legLookup == null) return false;
            List<Bracket> waiting;
            lock (sync)
            {
                waiting = brackets.Where(b => !b.Done && !b.LegMissing && b.FilledQty > 0m
                    && (b.LegIds.Count == 0 || !b.ParentClosed || !b.CheckedAfterClose)).ToList();
            }

            bool found = false;
            foreach (var b in waiting)
            {
                bool parentClosed;
                lock (sync) parentClosed = b.ParentClosed;
                IReadOnlyList<string> legs;
                try { legs = await legLookup.FindCloseLegsAsync(b.ParentId, b.PlacedUtc, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { err($"[{deploymentId}] looking up the close order for {b.ParentIntentId} failed", ex); continue; }

                List<string> fresh;
                lock (sync)
                {
                    b.Lookups++;
                    if (parentClosed) b.CheckedAfterClose = true;
                    fresh = legs.Where(l => !b.LegIds.Contains(l)).ToList();
                }
                foreach (var leg in fresh) { await AdoptLegAsync(b, leg); found = true; }

                bool missing, exposed;
                lock (sync)
                {
                    // Kraken opens the close as the entry executes; a few passes after the entry is done is enough.
                    missing = b.LegIds.Count == 0 && parentClosed && b.Lookups >= 3;
                    if (missing) b.LegMissing = true;
                    exposed = b.Remaining > Dust;
                }
                if (missing && exposed)
                {
                    string msg = $"No {(b.LegType == OrderType.StopLoss ? "stop-loss" : "take-profit")} close order was found at the venue for {b.ParentIntentId} ({b.Symbol}); the position has no venue-held exit.";
                    err($"[{deploymentId}] {msg}", null);
                    await LiveOrderGate.AlertAsync("Live position without its exit", $"{deploymentId}: {msg}", $"close-leg-missing:{b.ParentId}");
                }
            }
            return found;
        }

        private async Task AdoptLegAsync(Bracket b, string legId)
        {
            var req = new OrderRequest
            {
                IntentId = b.ParentIntentId + ":close", Side = b.ExitSide, Type = b.LegType, Symbol = b.Symbol, Qty = b.FilledQty,
                StopPrice = b.LegType == OrderType.StopLoss ? b.StopLoss : null,
                LimitPrice = b.LegType == OrderType.TakeProfit ? b.TakeProfit : null,
            };
            var row = new OrderIntent
            {
                Id = Guid.NewGuid().ToString("N"), IntentId = req.IntentId, DeploymentId = deploymentId, Request = req,
                Status = OrderStatus.Open, PlacedUtc = DateTime.UtcNow, ExchangeOrderId = legId,
            };
            try { await orderRepo.InsertAsync(row, CancellationToken.None); }
            catch (Exception ex) { err($"[{deploymentId}] close order {legId} for {b.ParentIntentId} could not be recorded; it is still followed", ex); }
            lock (sync)
            {
                b.LegIds.Add(legId);
                tracked[legId] = new Tracked
                {
                    InternalId = row.Id, IntentId = req.IntentId, Symbol = b.Symbol, Side = req.Side, Type = req.Type, Bracket = b, IsCloseLeg = true,
                };
            }
            log($"[{deploymentId}] following the venue's {req.Type} close order {legId} for {b.ParentIntentId}");
        }

        // ── the second leg ───────────────────────────────────────────────────────

        /// <summary>
        /// After reconciling: cut the exits down to what is still held (oldest entry first), and when a bar
        /// since the entry reached a bracket's take-profit while the venue holds its stop, cancel the stop and
        /// close the rest at market. A replacement only goes out once the old leg's cancel is confirmed, and one
        /// that is refused is tried again on the next pass. <paramref name="lastBar"/> returns null to leave
        /// take-profits alone on this pass.
        /// </summary>
        public async Task ManageBracketsAsync(Func<string, OHLCCandle?> lastBar, TimeInterval interval, Func<string, decimal> positionOf,
            Func<OrderRequest, OrderRequest> prepare, Func<LiveFill, Task> book, CancellationToken ct)
        {
            await gate.WaitAsync(ct);
            try
            {
                List<Bracket> active;
                lock (sync) { brackets.RemoveAll(b => b.Done); active = brackets.ToList(); }
                CutToPosition(active, positionOf);
                foreach (var b in active)
                {
                    try { await TendAsync(b, lastBar, interval, positionOf, prepare, book, ct); }
                    finally { lock (sync) b.ExitUnderWay = false; }
                }
            }
            finally { gate.Release(); }
        }

        /// <summary>What is held in the direction of an entry on that side.</summary>
        private static decimal Held(decimal position, OrderSide entrySide) => Math.Max(0m, entrySide == OrderSide.Buy ? position : -position);

        // Exits that together exceed the position would sell coins this deployment no longer holds, so
        // whatever other orders closed comes off the oldest entries first.
        private void CutToPosition(List<Bracket> active, Func<string, decimal> positionOf)
        {
            foreach (var group in active.GroupBy(b => (Symbol: b.Symbol.ToUpperInvariant(), b.EntrySide)))
            {
                decimal held = Held(positionOf(group.First().Symbol), group.Key.EntrySide);
                lock (sync)
                {
                    decimal excess = group.Sum(b => b.Remaining) - held;
                    foreach (var b in group.OrderBy(b => b.PlacedUtc))
                    {
                        if (excess <= Dust) break;
                        decimal cut = Math.Min(b.Remaining, excess);
                        b.ReducedBy += cut;
                        excess -= cut;
                    }
                }
            }
        }

        private async Task TendAsync(Bracket b, Func<string, OHLCCandle?> lastBar, TimeInterval interval, Func<string, decimal> positionOf,
            Func<OrderRequest, OrderRequest> prepare, Func<LiveFill, Task> book, CancellationToken ct)
        {
            List<string> openLegs;
            bool parentOpen, resize, exiting;
            lock (sync)
            {
                parentOpen = tracked.ContainsKey(b.ParentId);
                if (b.FilledQty <= 0m) { if (!parentOpen) b.Done = true; return; }   // the entry never executed
                if (unresolved.Any(u => u.Closes == b)) return;                       // its last exit may be live
                openLegs = b.LegIds.Where(tracked.ContainsKey).ToList();
                if (b.LegIds.Count == 0)
                {
                    // The venue's leg is not known yet, so it can be neither cancelled nor replaced.
                    if (b.LegMissing && !parentOpen && b.Remaining <= Dust) b.Done = true;
                    return;
                }
                if (b.Remaining <= Dust && openLegs.Count == 0) { if (!parentOpen) b.Done = true; return; }   // exited

                resize = b.ReducedBy > b.LegReducedBy;
                if (b.Remaining > Dust && TakeProfitReached(b, lastBar(b.Symbol), interval)) b.ExitPending = true;
                exiting = b.ExitPending && b.Remaining > Dust;
                if (!resize && b.Refusals > 2 && DateTime.UtcNow < b.RetryUtc) return;
                if (exiting && !resize && openLegs.Count > 0 && openLegs.All(id => id == b.ExitId)) return;   // on its way
                // The strategy's own closing market order is still settling: what is left to close is not known yet.
                if (exiting && StrategyClosing(b)) return;
                if (!exiting && !resize && !b.StopPending && (openLegs.Count > 0 || parentOpen)) return;      // protected
                b.ExitUnderWay = exiting;
            }

            if (!exiting && !resize && !b.StopPending)
            {
                Finish(b);
                await WarnAsync(b, "Live position left without its exit", "leg-gone",
                    $"The close order for {b.ParentIntentId} ({b.Symbol}) ended at the venue without closing the position, which has no venue-held exit now.");
                return;
            }

            if (openLegs.Count > 0)
            {
                bool cancelled = true;
                foreach (var leg in openLegs) cancelled &= await CancelTrackedAsync(leg);
                bool stillOpen = true;
                for (int attempt = 0; stillOpen && attempt < 3; attempt++)
                {
                    if (attempt > 0) await Task.Delay(500, ct);
                    await ProcessFillsAsync(openLegs, book, ct);
                    lock (sync) stillOpen = openLegs.Any(tracked.ContainsKey);
                    if (!cancelled) break;
                }
                if (!cancelled && stillOpen)
                {
                    err($"[{deploymentId}] the close order for {b.ParentIntentId} could not be cancelled; trying again next pass", null);
                    return;
                }
            }

            decimal qty;
            lock (sync)
            {
                b.LegReducedBy = b.ReducedBy;
                qty = Math.Min(b.Remaining, Held(positionOf(b.Symbol), b.EntrySide));
                if (qty <= Dust)
                {
                    b.StopPending = false;
                    if (!parentOpen) b.Done = true;
                }
                else if (!exiting) b.StopPending = true;
            }
            if (qty <= Dust) { log($"[{deploymentId}] {b.ParentIntentId} closed; its venue close order is cancelled"); return; }
            if (!exiting) { NoteAttempt(b, await PlaceStopAsync(b, qty, prepare)); return; }

            var placed = await PlaceAsync(prepare(new OrderRequest
            {
                // Sent as Kraken's cl_ord_id, which is a UUID or at most 18 characters: no prefix.
                IntentId = Guid.NewGuid().ToString("N"), Side = b.ExitSide, Type = OrderType.Market, Symbol = b.Symbol, Qty = qty,
            }), b, CancellationToken.None);
            NoteAttempt(b, placed.Status != OrderStatus.Rejected);
            if (placed.Status != OrderStatus.Rejected)
            {
                log($"[{deploymentId}] take-profit {b.TakeProfit} reached for {b.ParentIntentId}: stop cancelled, closing {qty} {b.Symbol}");
                return;
            }
            // Refused: the stop goes back until the next pass tries the exit again.
            bool protectedAgain = await PlaceStopAsync(b, qty, prepare);
            await WarnAsync(b, protectedAgain ? "Live take-profit exit refused" : "Live position left without a stop", "tp-exit-refused",
                $"The take-profit exit for {b.ParentIntentId} ({qty} {b.Symbol}) was refused: {placed.Error}. "
                + (protectedAgain ? "Its stop is back in place" : "The position is open with no stop") + "; the exit is tried again on the next pass.");
        }

        // A market order of the strategy's own that closes this bracket's position is on its way: going out,
        // waiting for its fill, or of unknown outcome. Call under the lock.
        private bool StrategyClosing(Bracket b)
        {
            bool Closes(OrderSide side, string symbol) => side == b.ExitSide && string.Equals(symbol, b.Symbol, StringComparison.OrdinalIgnoreCase);
            return tracked.Values.Any(t => !t.IsCloseLeg && t.Type == OrderType.Market && Closes(t.Side, t.Symbol))
                || sending.Any(r => Closes(r.Side, r.Symbol))
                || unresolved.Any(u => u.Closes == null && u.Order.Request.Type == OrderType.Market && Closes(u.Order.Request.Side, u.Order.Request.Symbol));
        }

        private void NoteAttempt(Bracket b, bool accepted)
        {
            lock (sync)
            {
                b.Refusals = accepted ? 0 : b.Refusals + 1;
                b.RetryUtc = DateTime.UtcNow.AddMinutes(Math.Min(60, Math.Pow(2, Math.Min(b.Refusals, 10) - 2)));
            }
        }

        /// <summary>Whether the bar shows the price at the take-profit after the entry went on.</summary>
        private static bool TakeProfitReached(Bracket b, OHLCCandle? lastBar, TimeInterval interval)
        {
            if (b.TakeProfit is not decimal tp || b.LegType != OrderType.StopLoss || lastBar is not { } bar || b.EnteredUtc is not DateTime entered) return false;
            if (MarketData.CandleClock.NextOpen(bar.Timestamp, interval) <= entered) return false;
            bool buy = b.EntrySide == OrderSide.Buy;
            // The high and low of a bar already under way may predate the entry; its close does not. The first
            // tenth is let through: an entry sent on the previous bar's close lands there.
            bool underWay = entered - bar.Timestamp > MarketData.CandleClock.Span(interval) / 10;
            decimal reached = underWay ? bar.Close : buy ? bar.High : bar.Low;
            return buy ? reached >= tp : reached <= tp;
        }

        /// <summary>Rest the bracket's leg again for <paramref name="qty"/>; true unless the venue refused it.</summary>
        private async Task<bool> PlaceStopAsync(Bracket b, decimal qty, Func<OrderRequest, OrderRequest> prepare)
        {
            var placed = await PlaceAsync(prepare(new OrderRequest
            {
                IntentId = Guid.NewGuid().ToString("N"), Side = b.ExitSide, Type = b.LegType, Symbol = b.Symbol, Qty = qty,
                StopPrice = b.LegType == OrderType.StopLoss ? b.StopLoss : null,
                LimitPrice = b.LegType == OrderType.TakeProfit ? b.TakeProfit : null,
            }), b, CancellationToken.None);
            bool accepted = placed.Status != OrderStatus.Rejected;
            lock (sync) b.StopPending = !accepted;
            if (accepted) log($"[{deploymentId}] the close order for {b.ParentIntentId} now covers {qty} {b.Symbol}");
            else await WarnAsync(b, "Live position left without its exit", "stop-refused",
                $"The {b.LegType} order for {b.ParentIntentId} ({qty} {b.Symbol}) was refused: {placed.Error}. The position has no venue-held exit; trying again on the next pass.");
            return accepted;
        }

        private async Task WarnAsync(Bracket b, string title, string kind, string message)
        {
            err($"[{deploymentId}] {message}", null);
            await LiveOrderGate.AlertAsync(title, $"{deploymentId}: {message}", $"{kind}:{b.ParentId}");
        }

        private void Finish(Bracket b) { lock (sync) b.Done = true; }

        private async Task<bool> CancelTrackedAsync(string exchangeOrderId)
        {
            Tracked? t;
            lock (sync) tracked.TryGetValue(exchangeOrderId, out t);
            if (t == null) return true;
            var stub = new OrderIntent
            {
                Id = t.InternalId, IntentId = t.IntentId, DeploymentId = deploymentId,
                Request = new OrderRequest { IntentId = t.IntentId, Side = t.Side, Type = OrderType.Market, Symbol = t.Symbol, Qty = 0m },
                Status = OrderStatus.Open, PlacedUtc = DateTime.UtcNow, ExchangeOrderId = exchangeOrderId,
            };
            try { await exchange.CancelOrderAsync(stub, CancellationToken.None); }
            catch (Exception ex) { stub.Error = ex.Message; }
            if (stub.Status is OrderStatus.Cancelled or OrderStatus.Filled) return true;
            err($"[{deploymentId}] cancel of {t.IntentId} ({exchangeOrderId}) was not confirmed: {stub.Error}", null);
            return false;
        }

        // ── flattening ───────────────────────────────────────────────────────────

        /// <summary>
        /// Leave the deployment with no position and nothing resting at the venue: book what has executed,
        /// cancel every open order (entries and close legs alike, or a resting stop sells again after the
        /// position is gone), book again, then close what is held at market. Throws
        /// <see cref="LiveFlattenException"/> naming everything that could not be shown done.
        /// </summary>
        public async Task FlattenAsync(Func<IReadOnlyDictionary<string, decimal>> positions, Func<OrderRequest, OrderRequest> prepare,
            Func<LiveFill, Task> book, CancellationToken ct)
        {
            await gate.WaitAsync(ct);
            try
            {
                await ResolveUnknownAsync(ct);
                await ProcessFillsAsync(null, book, ct);
                if (await DiscoverLegsAsync(ct)) await ProcessFillsAsync(null, book, ct);

                List<string> open;
                lock (sync) open = tracked.Keys.ToList();
                foreach (var id in open) await CancelTrackedAsync(id);
                await ProcessFillsAsync(null, book, ct);

                var problems = new List<string>();
                List<OrderRequest> unknown;
                lock (sync)
                {
                    unknown = unresolved.Select(u => u.Order.Request).ToList();
                    problems.AddRange(unknown.Select(r => $"the outcome of {r.IntentId} ({r.Side} {r.Qty} {r.Symbol}) is unknown and it may be working at the venue"));
                    problems.AddRange(tracked.Select(kv => $"{kv.Value.IntentId} ({kv.Key}) is still open at the venue"));
                    problems.AddRange(brackets.Where(b => !b.Done && !b.LegMissing && b.FilledQty > 0m && b.LegIds.Count == 0)
                        .Select(b => $"the close order for {b.ParentIntentId} was not found and may still rest at the venue"));
                    brackets.Clear();
                }

                foreach (var (symbol, qty) in positions())
                {
                    if (qty == 0m) continue;
                    var side = qty > 0m ? OrderSide.Sell : OrderSide.Buy;
                    if (unknown.Any(r => r.Side == side && string.Equals(r.Symbol, symbol, StringComparison.OrdinalIgnoreCase)))
                    {
                        problems.Add($"{Math.Abs(qty)} {symbol} was not closed, because an earlier closing order may already have executed");
                        continue;
                    }
                    var req = prepare(new OrderRequest
                    {
                        IntentId = Guid.NewGuid().ToString("N"), Side = side, Type = OrderType.Market, Symbol = symbol, Qty = Math.Abs(qty),
                    });
                    var placed = await PlaceAsync(req, null, CancellationToken.None);
                    if (placed.Status == OrderStatus.Rejected)
                        problems.Add($"closing {Math.Abs(qty)} {symbol} was refused: {placed.Error}");
                    else if (string.IsNullOrEmpty(placed.ExchangeOrderId))
                        problems.Add($"the outcome of closing {Math.Abs(qty)} {symbol} is unknown: {placed.Error}");
                }
                if (problems.Count > 0) throw new LiveFlattenException(string.Join("; ", problems));
            }
            finally { gate.Release(); }
        }
    }
}
