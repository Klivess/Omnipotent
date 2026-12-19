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

    /// <summary>Finds the conditional close orders a venue opened for an executed entry.</summary>
    public interface ICloseLegLookup
    {
        Task<IReadOnlyList<string>> FindCloseLegsAsync(string parentExchangeOrderId, DateTime placedUtc, CancellationToken ct);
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

        /// <summary>Txids in an OpenOrders/ClosedOrders response whose refid is the parent. Pure, for tests.</summary>
        public static IReadOnlyList<string> Parse(JObject response, string container, string parentExchangeOrderId)
        {
            if (response["error"] is JArray { Count: > 0 } errors) throw new InvalidOperationException("Kraken: " + string.Join(", ", errors));
            if (response["result"]?[container] is not JObject orders) return Array.Empty<string>();
            return orders.Properties()
                .Where(p => p.Value is JObject o && string.Equals((string?)o["refid"], parentExchangeOrderId, StringComparison.Ordinal))
                .Select(p => p.Name)
                .ToList();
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
    /// the rest closed at market, and when the position is closed another way the legs are cancelled, so two
    /// exits can never both execute.</item>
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
            public decimal FilledQty { get; set; }
            public decimal LegFilledQty { get; set; }
            public bool ParentClosed { get; set; }
            public bool CheckedAfterClose { get; set; }
            public List<string> LegIds { get; } = new();
            public int Lookups { get; set; }
            public bool LegMissing { get; set; }
            public bool Done { get; set; }
            public OrderSide ExitSide => EntrySide == OrderSide.Buy ? OrderSide.Sell : OrderSide.Buy;
        }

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
        public bool HasWork { get { lock (sync) return tracked.Count > 0 || brackets.Count > 0; } }

        public int TrackedCount { get { lock (sync) return tracked.Count; } }

        // ── placing ──────────────────────────────────────────────────────────────

        public async Task<OrderIntent> PlaceAsync(OrderRequest req, CancellationToken ct)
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
            var result = new OrderIntent
            {
                Id = row.Id, IntentId = req.IntentId, DeploymentId = deploymentId, Request = req,
                Status = placed.Status, PlacedUtc = row.PlacedUtc, ExchangeOrderId = placed.ExchangeOrderId, Error = placed.Error,
            };
            if (result.Status != OrderStatus.Rejected)
            {
                if (string.IsNullOrEmpty(result.ExchangeOrderId))
                    err($"[{deploymentId}] order {req.IntentId} was accepted without an exchange id; its fills cannot be followed", null);
                else Track(result, req);
            }
            try { await orderRepo.UpdateStatusAsync(row.Id, result.Status, result.ExchangeOrderId, result.Error, CancellationToken.None); }
            catch (Exception ex) { err($"[{deploymentId}] order {req.IntentId} ({result.ExchangeOrderId}) was sent but its row could not be updated; the session still follows it", ex); }
            return result;
        }

        private void Track(OrderIntent placed, OrderRequest req)
        {
            Bracket? bracket = null;
            if (req.StopLossPrice.HasValue || req.TakeProfitPrice.HasValue)
            {
                bracket = new Bracket
                {
                    ParentId = placed.ExchangeOrderId!, ParentIntentId = req.IntentId, Symbol = req.Symbol, EntrySide = req.Side,
                    LegType = req.StopLossPrice.HasValue ? OrderType.StopLoss : OrderType.TakeProfit,
                    StopLoss = req.StopLossPrice, TakeProfit = req.TakeProfitPrice, PlacedUtc = placed.PlacedUtc,
                };
            }
            lock (sync)
            {
                tracked[placed.ExchangeOrderId!] = new Tracked
                {
                    InternalId = placed.Id, IntentId = req.IntentId, Symbol = req.Symbol, Side = req.Side, Bracket = bracket,
                };
                if (bracket != null) brackets.Add(bracket);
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
                await ProcessFillsAsync(null, book, ct);
                if (await DiscoverLegsAsync(ct)) await ProcessFillsAsync(null, book, ct);
            }
            finally { gate.Release(); }
        }

        private async Task ProcessFillsAsync(IReadOnlyCollection<string>? only, Func<LiveFill, Task> book, CancellationToken ct)
        {
            List<string> ids;
            lock (sync) ids = (only ?? (IEnumerable<string>)tracked.Keys).Where(tracked.ContainsKey).ToList();
            if (ids.Count == 0) return;

            IReadOnlyList<ExchangeFill> fills;
            try { fills = await exchange.QueryFillsAsync(ids, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { err($"[{deploymentId}] fill reconciliation failed", ex); return; }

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
                        else { b.FilledQty = ef.CumulativeQty; if (ef.Closed) b.ParentClosed = true; }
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

                bool missing;
                lock (sync)
                {
                    // Kraken opens the close as the entry executes; a few passes after the entry is done is enough.
                    missing = b.LegIds.Count == 0 && parentClosed && b.Lookups >= 3;
                    if (missing) b.LegMissing = true;
                }
                if (missing)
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
                    InternalId = row.Id, IntentId = req.IntentId, Symbol = b.Symbol, Side = req.Side, Bracket = b, IsCloseLeg = true,
                };
            }
            log($"[{deploymentId}] following the venue's {req.Type} close order {legId} for {b.ParentIntentId}");
        }

        // ── the second leg ───────────────────────────────────────────────────────

        /// <summary>
        /// Once per bar, after reconciling: cancel the legs of a position that was closed another way, and
        /// when the bar reached a bracket's take-profit while the venue holds its stop, cancel the stop and
        /// close the rest at market. The exit only goes out once the stop's cancel is confirmed.
        /// </summary>
        public async Task ManageBracketsAsync(Func<string, OHLCCandle?> lastBar, Func<string, decimal> positionOf,
            Func<OrderRequest, OrderRequest> prepare, Func<LiveFill, Task> book, CancellationToken ct)
        {
            await gate.WaitAsync(ct);
            try
            {
                List<Bracket> active;
                lock (sync) { brackets.RemoveAll(b => b.Done); active = brackets.ToList(); }
                foreach (var b in active)
                {
                    List<string> openLegs;
                    bool parentOpen;
                    decimal filled;
                    lock (sync)
                    {
                        openLegs = b.LegIds.Where(tracked.ContainsKey).ToList();
                        parentOpen = tracked.ContainsKey(b.ParentId);
                        filled = b.FilledQty;
                    }
                    if (filled <= 0m) { if (!parentOpen) Finish(b); continue; }          // the entry never executed
                    if (openLegs.Count == 0) { if (b.LegIds.Count > 0 && !parentOpen) Finish(b); continue; } // exited, or not found yet

                    decimal pos = positionOf(b.Symbol);
                    bool held = b.EntrySide == OrderSide.Buy ? pos > 0m : pos < 0m;
                    bool takeProfit = held && b.TakeProfit is decimal tp && b.LegType == OrderType.StopLoss
                        && lastBar(b.Symbol) is { } bar && (b.EntrySide == OrderSide.Buy ? bar.High >= tp : bar.Low <= tp);
                    if (held && !takeProfit) continue;

                    bool cancelled = true;
                    foreach (var leg in openLegs) cancelled &= await CancelTrackedAsync(leg);
                    await ProcessFillsAsync(openLegs, book, ct);
                    bool stillOpen;
                    lock (sync) stillOpen = openLegs.Any(tracked.ContainsKey);
                    if (!cancelled && stillOpen)
                    {
                        err($"[{deploymentId}] the close order for {b.ParentIntentId} could not be cancelled; trying again next bar", null);
                        continue;
                    }
                    Finish(b);
                    if (!takeProfit) { log($"[{deploymentId}] {b.ParentIntentId} closed; its venue close order is cancelled"); continue; }

                    decimal legFilled;
                    lock (sync) legFilled = b.LegFilledQty;
                    decimal remaining = Math.Min(filled - legFilled, Math.Abs(positionOf(b.Symbol)));
                    if (remaining <= 0m) continue;
                    var exit = prepare(new OrderRequest
                    {
                        IntentId = "tp-" + Guid.NewGuid().ToString("N"), Side = b.ExitSide, Type = OrderType.Market, Symbol = b.Symbol, Qty = remaining,
                    });
                    var placed = await PlaceAsync(exit, CancellationToken.None);
                    if (placed.Status == OrderStatus.Rejected)
                    {
                        string msg = $"The take-profit exit for {b.ParentIntentId} ({remaining} {b.Symbol}) was refused after its stop was cancelled: {placed.Error}. The position is open with no stop.";
                        err($"[{deploymentId}] {msg}", null);
                        await LiveOrderGate.AlertAsync("Live position left without a stop", $"{deploymentId}: {msg}", $"tp-exit-refused:{b.ParentId}");
                    }
                    else log($"[{deploymentId}] take-profit {b.TakeProfit} reached for {b.ParentIntentId}: stop cancelled, closing {remaining} {b.Symbol}");
                }
            }
            finally { gate.Release(); }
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
            if (stub.Status == OrderStatus.Cancelled) return true;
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
                await ProcessFillsAsync(null, book, ct);
                if (await DiscoverLegsAsync(ct)) await ProcessFillsAsync(null, book, ct);

                List<string> open;
                lock (sync) open = tracked.Keys.ToList();
                foreach (var id in open) await CancelTrackedAsync(id);
                await ProcessFillsAsync(null, book, ct);

                var problems = new List<string>();
                lock (sync)
                {
                    problems.AddRange(tracked.Select(kv => $"{kv.Value.IntentId} ({kv.Key}) is still open at the venue"));
                    problems.AddRange(brackets.Where(b => !b.Done && !b.LegMissing && b.FilledQty > 0m && b.LegIds.Count == 0)
                        .Select(b => $"the close order for {b.ParentIntentId} was not found and may still rest at the venue"));
                    brackets.Clear();
                }

                foreach (var (symbol, qty) in positions())
                {
                    if (qty == 0m) continue;
                    var req = prepare(new OrderRequest
                    {
                        IntentId = "flatten-" + Guid.NewGuid().ToString("N"), Side = qty > 0m ? OrderSide.Sell : OrderSide.Buy,
                        Type = OrderType.Market, Symbol = symbol, Qty = Math.Abs(qty),
                    });
                    var placed = await PlaceAsync(req, CancellationToken.None);
                    if (placed.Status == OrderStatus.Rejected)
                        problems.Add($"closing {Math.Abs(qty)} {symbol} was refused: {placed.Error}");
                }
                if (problems.Count > 0) throw new LiveFlattenException(string.Join("; ", problems));
            }
            finally { gate.Release(); }
        }
    }
}
