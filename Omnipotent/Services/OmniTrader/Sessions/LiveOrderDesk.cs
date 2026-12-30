using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.Persistence;
using Bracket = Omnipotent.Services.OmniTrader.Sessions.LiveBracketState;

namespace Omnipotent.Services.OmniTrader.Sessions
{
    /// <summary>A fill increment the desk has stored, for the session to book into its own ledger.</summary>
    public sealed class LiveFill
    {
        public required FillEvent Fill { get; init; }
        public required OrderSide Side { get; init; }
        /// <summary>Tells the desk the ledger holds this fill. Called in the same <see cref="LiveOrderDesk.BookLock"/>
        /// section that applies it, so a saved book never shows one without the other.</summary>
        internal Action Booked { get; init; } = () => { };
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

    /// <summary>What the venue account itself holds.</summary>
    public interface IVenueHoldings
    {
        /// <summary>Reads the account once and returns the signed quantity held by symbol: the balance of the
        /// symbol's base asset, or for a margin deployment its open margin positions. Throws when the venue
        /// could not be asked.</summary>
        Task<Func<string, decimal>> ReadHoldingsAsync(bool margin, CancellationToken ct);
    }

    /// <summary>
    /// Kraken opens an entry's attached close (close[ordertype]) as an order of its own once the entry
    /// executes, with its own txid and refid = the entry's txid.
    /// </summary>
    public sealed class KrakenCloseLegs : ICloseLegLookup, IVenueHoldings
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

        public async Task<Func<string, decimal>> ReadHoldingsAsync(bool margin, CancellationToken ct)
            => margin
                ? ParseMarginPositions(await router.QueryPrivateAsync("/0/private/OpenPositions", null, ct))
                : ParseBalances(await router.QueryPrivateAsync("/0/private/Balance", null, ct));

        private static string BaseOf(string symbol)
        {
            string asset = Instruments.InstrumentMaster.SplitEnginePair(symbol).BaseAsset;
            return Venues.KrakenVenueAdapter.NormalizeAsset(asset.Length > 0 ? asset : symbol);
        }

        private static decimal Number(JToken? t)
            => decimal.TryParse((string?)t, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0m;

        private static void ThrowOnError(JObject response)
        {
            if (response["error"] is JArray { Count: > 0 } errors) throw new InvalidOperationException("Kraken: " + string.Join(", ", errors));
            if (response["result"] is not JObject) throw new InvalidOperationException("Kraken: the answer has no result");
        }

        /// <summary>A Balance response as quantity by symbol. Pure, for tests.</summary>
        public static Func<string, decimal> ParseBalances(JObject response)
        {
            ThrowOnError(response);
            var held = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in ((JObject)response["result"]!).Properties())
            {
                // "XBT.F" is the same coin earning rewards, and can be sold like the rest.
                string name = p.Name.EndsWith(".F", StringComparison.OrdinalIgnoreCase) ? p.Name[..^2] : p.Name;
                string asset = Venues.KrakenVenueAdapter.NormalizeAsset(name);
                held[asset] = held.GetValueOrDefault(asset) + Number(p.Value);
            }
            return symbol => held.GetValueOrDefault(BaseOf(symbol));
        }

        private static readonly string[] PairQuotes = { "USDT", "USDC", "USD", "ZUSD", "EUR", "ZEUR", "GBP", "ZGBP", "XBT", "XXBT", "BTC" };

        /// <summary>An OpenPositions response as signed quantity by symbol. Pure, for tests.</summary>
        public static Func<string, decimal> ParseMarginPositions(JObject response)
        {
            ThrowOnError(response);
            var open = ((JObject)response["result"]!).Properties().Select(p => p.Value).OfType<JObject>().Select(o => (
                Pair: ((string?)o["pair"] ?? "").ToUpperInvariant(),
                Qty: (Number(o["vol"]) - Number(o["vol_closed"])) * ((string?)o["type"] == "sell" ? -1m : 1m))).ToList();
            return symbol =>
            {
                string asset = BaseOf(symbol);
                bool Matches(string pair) => PairQuotes.Any(q => pair.EndsWith(q, StringComparison.Ordinal)
                    && Venues.KrakenVenueAdapter.NormalizeAsset(pair[..^q.Length]) == asset);
                return open.Where(o => Matches(o.Pair)).Sum(o => o.Qty);
            };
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
            public required string ExchangeOrderId { get; init; }
            public required string InternalId { get; init; }
            public required OrderRequest Request { get; init; }
            public required DateTime PlacedUtc { get; init; }
            public string IntentId => Request.IntentId;
            public string Symbol => Request.Symbol;
            public OrderSide Side => Request.Side;
            public OrderType Type => Request.Type;
            public decimal SeenQty { get; set; }
            public decimal SeenFee { get; set; }
            /// <summary>What the session's ledger has of <see cref="SeenQty"/>: behind it only while a fill is being booked.</summary>
            public decimal BookedQty { get; set; }
            public decimal BookedFee { get; set; }
            /// <summary>The venue confirmed the cancel; its last fills may still have to be read.</summary>
            public bool Cancelled { get; set; }
            public bool Closed { get; set; }
            /// <summary>The latest query about it was answered, and showed it still open.</summary>
            public bool ShownOpen { get; set; }
            /// <summary>Restored from a saved book: its next fill may already be in the fills table.</summary>
            public bool Restored { get; set; }
            public Bracket? Bracket { get; init; }
            public bool IsCloseLeg { get; init; }
            /// <summary>What may still change the ledger.</summary>
            public decimal Working => Math.Max(0m, (Closed ? SeenQty : Request.Qty) - BookedQty);
        }

        /// <summary>An order sent whose outcome is unknown: the venue gave neither a refusal nor an id.</summary>
        private sealed class Unresolved
        {
            public required OrderIntent Order { get; set; }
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
        private readonly IVenueHoldings? holdings;

        private readonly object sync = new();
        private readonly Dictionary<string, Tracked> tracked = new(StringComparer.Ordinal);
        private readonly List<Bracket> brackets = new();
        private readonly List<Unresolved> unresolved = new();
        // Orders between the check that let them through and the venue's answer.
        private readonly List<Unresolved> outgoing = new();
        // Closed orders whose last fill is on its way into the ledger.
        private readonly List<Tracked> inBooking = new();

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
            this.legLookup = legLookup ?? LookupFor(exchange);
            holdings = HoldingsFor(exchange);
        }

        /// <summary>Set by the session: saves its live book. Called after every change to what is followed.</summary>
        internal Func<Task>? Persist { get; set; }

        /// <summary>Set by the session with <see cref="Persist"/>: stores a new order's row and the live book in one
        /// commit, or throws with neither stored. Null: they are written one after the other.</summary>
        internal Func<Func<SqliteConnection, SqliteTransaction, Task>, CancellationToken, Task>? PersistWithRow { get; set; }

        /// <summary>Held while the session applies a fill to its ledger or takes a picture of both. Always taken before the desk's own lock.</summary>
        internal object BookLock { get; } = new();

        private Task SaveAsync() => Persist?.Invoke() ?? Task.CompletedTask;

        // Live sessions reach Kraken through the firm's gate, which only guards placing.
        private static IOrderRouter Unwrap(IOrderRouter router) => router is FirmGatedOrderRouter gated ? Unwrap(gated.Inner) : router;

        private static ICloseLegLookup? LookupFor(IOrderRouter router)
            => Unwrap(router) switch { ICloseLegLookup own => own, KrakenOrderRouter kraken => new KrakenCloseLegs(kraken), _ => null };

        /// <summary>How to read what the account behind a router holds; null when it cannot say.</summary>
        internal static IVenueHoldings? HoldingsFor(IOrderRouter router)
            => Unwrap(router) switch { IVenueHoldings own => own, KrakenOrderRouter kraken => new KrakenCloseLegs(kraken), _ => null };

        /// <summary>Orders or brackets still being followed at the venue, or an order on its way there.</summary>
        public bool HasWork { get { lock (sync) return tracked.Count > 0 || brackets.Count > 0 || unresolved.Count > 0 || outgoing.Count > 0; } }

        /// <summary>A market order is out whose fill has not been seen, or an order's outcome is unknown: worth
        /// asking about again within seconds.</summary>
        public bool HasUnsettledOrder { get { lock (sync) return unresolved.Count > 0 || tracked.Values.Any(t => t.Type == OrderType.Market); } }

        /// <summary>How long after sending an order the venue does not know is taken as never placed.</summary>
        internal TimeSpan AbsentAfter { get; set; } = TimeSpan.FromMinutes(2);

        public int TrackedCount { get { lock (sync) return tracked.Count; } }

        /// <summary>Orders whose outcome is not known yet: on their way out, or the venue could not tell.</summary>
        public int UnknownCount { get { lock (sync) return unresolved.Count + outgoing.Count; } }

        /// <summary>
        /// What the deployment has working, as the backtester reports it: market orders not filled yet and
        /// orders of unknown outcome as Pending, resting limits and stops (the venue-held leg of a bracket
        /// included) as Open or PartiallyFilled.
        /// </summary>
        public IReadOnlyList<OrderIntent> WorkingOrders()
        {
            lock (sync)
            {
                var list = new List<OrderIntent>();
                OrderIntent View(string id, OrderRequest req, DateTime placed, OrderStatus status, string? exchangeId) => new()
                {
                    Id = id, IntentId = req.IntentId, DeploymentId = deploymentId, Request = req, Status = status, PlacedUtc = placed, ExchangeOrderId = exchangeId,
                };
                foreach (var u in outgoing.Concat(unresolved))
                    list.Add(View(u.Order.Id, u.Order.Request, u.Order.PlacedUtc, OrderStatus.Pending, null));
                foreach (var t in tracked.Values.Where(t => !t.Cancelled).OrderBy(t => t.PlacedUtc))
                    list.Add(View(t.InternalId, t.Request, t.PlacedUtc,
                        t.Type == OrderType.Market ? OrderStatus.Pending : t.SeenQty > 0m ? OrderStatus.PartiallyFilled : OrderStatus.Open, t.ExchangeOrderId));
                return list;
            }
        }

        // The position an order is judged against. The ledger moves only when fills are booked, which is after
        // the strategy has acted, so orders already sent count: market orders as executed, and resting orders
        // on the same side when this one would add to the position. Call under both locks.
        private decimal Exposure(OrderRequest req, decimal held)
        {
            bool Same(string symbol) => string.Equals(symbol, req.Symbol, StringComparison.OrdinalIgnoreCase);
            static decimal Signed(OrderSide side, decimal qty) => side == OrderSide.Buy ? qty : -qty;
            var sent = outgoing.Concat(unresolved).Select(u => (u.Order.Request, u.Closes)).Where(o => Same(o.Request.Symbol) && o.Request.Side == req.Side).ToList();
            decimal resting = 0m;
            foreach (var t in tracked.Values.Concat(inBooking).Where(t => !t.Cancelled && Same(t.Symbol)))
            {
                if (t.Type == OrderType.Market || t.Closed) held += Signed(t.Side, t.Working);
                else if (t.Side == req.Side && !t.IsCloseLeg) resting += Signed(t.Side, t.Working);
            }
            held += sent.Where(o => o.Request.Type == OrderType.Market).Sum(o => Signed(o.Request.Side, o.Request.Qty));
            resting += sent.Where(o => o.Request.Type != OrderType.Market && o.Closes == null).Sum(o => Signed(o.Request.Side, o.Request.Qty));
            bool reduces = Math.Sign(held) * Math.Sign(Signed(req.Side, req.Qty)) < 0 && req.Qty <= Math.Abs(held);
            return reduces ? held : held + resting;
        }

        // ── saving and restoring ─────────────────────────────────────────────────

        /// <summary>What is followed, as of what the ledger has booked. Call under <see cref="BookLock"/>.</summary>
        public LiveDeskState Capture()
        {
            lock (sync)
            {
                var all = tracked.Values.Concat(inBooking).ToList();
                var state = new LiveDeskState { Closing = closing };
                foreach (var t in all)
                    state.Orders.Add(new LiveOrderState
                    {
                        Id = t.InternalId, ExchangeOrderId = t.ExchangeOrderId, PlacedUtc = t.PlacedUtc, Request = t.Request,
                        BookedQty = t.BookedQty, BookedFee = t.BookedFee, Cancelled = t.Cancelled, Closes = t.IsCloseLeg ? t.Bracket?.ParentId : null,
                    });
                foreach (var u in outgoing.Concat(unresolved))
                    state.Unknown.Add(new LiveOrderState
                    {
                        Id = u.Order.Id, PlacedUtc = u.Order.PlacedUtc, Request = u.Order.Request, Closes = u.Closes?.ParentId, OnItsWay = outgoing.Contains(u),
                    });
                foreach (var b in brackets.Where(b => !b.Done))
                {
                    var copy = b.Clone();
                    // A fill seen but not booked is read again after a restart, so it is not counted here either.
                    copy.LegFilledQty -= all.Where(t => t.IsCloseLeg && t.Bracket == b).Sum(t => t.SeenQty - t.BookedQty);
                    copy.FilledQty -= all.Where(t => !t.IsCloseLeg && t.Bracket == b).Sum(t => t.SeenQty - t.BookedQty);
                    state.Brackets.Add(copy);
                }
                return state;
            }
        }

        /// <summary>Follow what a saved book had working. Only on a new desk, before the session runs.</summary>
        internal void Restore(LiveDeskState state)
        {
            lock (sync)
            {
                closing = state.Closing;
                foreach (var b in state.Brackets ?? new()) brackets.Add(b.Clone());

                Bracket? Of(string? parent) => parent == null ? null : brackets.FirstOrDefault(b => b.ParentId == parent);
                foreach (var o in state.Orders ?? new())
                {
                    if (string.IsNullOrEmpty(o.ExchangeOrderId)) continue;
                    tracked[o.ExchangeOrderId] = new Tracked
                    {
                        ExchangeOrderId = o.ExchangeOrderId, InternalId = o.Id, Request = o.Request, PlacedUtc = o.PlacedUtc,
                        SeenQty = o.BookedQty, SeenFee = o.BookedFee, BookedQty = o.BookedQty, BookedFee = o.BookedFee, Cancelled = o.Cancelled,
                        Restored = true, IsCloseLeg = o.Closes != null, Bracket = Of(o.Closes ?? o.ExchangeOrderId),
                    };
                }
                foreach (var o in state.Unknown ?? new())
                    unresolved.Add(new Unresolved { Order = RowFor(o.Id, o.Request, o.PlacedUtc, OrderStatus.Pending), Closes = Of(o.Closes) });
            }
        }

        /// <summary>
        /// Follow orders the table shows as sent after the book was last saved (it could not be saved again before
        /// the restart). An older one the book does not have is settled: every save holds all that is
        /// followed. A venue close leg is left to the usual lookup, which ties it to its bracket. Returns how many
        /// were taken on.
        /// </summary>
        internal int AdoptUnknownRows(IEnumerable<OrderRecord> rows, DateTime savedUtc)
        {
            int adopted = 0;
            lock (sync)
            {
                var known = tracked.Values.Select(t => t.InternalId).Concat(unresolved.Select(u => u.Order.Id)).ToHashSet(StringComparer.Ordinal);
                foreach (var row in rows)
                {
                    bool sent = row.Status is not (nameof(OrderStatus.Rejected) or nameof(OrderStatus.Cancelled));
                    if (!sent || row.PlacedUtc <= savedUtc || known.Contains(row.Id) || row.IntentId.EndsWith(":close", StringComparison.Ordinal)) continue;
                    var req = new OrderRequest
                    {
                        IntentId = row.IntentId, Side = row.Side == "buy" ? OrderSide.Buy : OrderSide.Sell,
                        Type = Enum.TryParse<OrderType>(row.Type, out var type) ? type : OrderType.Market,
                        Symbol = row.Symbol, Qty = row.Qty, LimitPrice = row.LimitPrice, StopPrice = row.StopPrice,
                    };
                    if (string.IsNullOrEmpty(row.ExchangeOrderId)) unresolved.Add(new Unresolved { Order = RowFor(row.Id, req, row.PlacedUtc, OrderStatus.Pending) });
                    else tracked[row.ExchangeOrderId] = new Tracked { ExchangeOrderId = row.ExchangeOrderId, InternalId = row.Id, Request = req, PlacedUtc = row.PlacedUtc, Restored = true };
                    adopted++;
                }
            }
            return adopted;
        }

        private OrderIntent RowFor(string id, OrderRequest req, DateTime placedUtc, OrderStatus status, string? error = null) => new()
        {
            Id = id, IntentId = req.IntentId, DeploymentId = deploymentId, Request = req, Status = status, PlacedUtc = placedUtc, Error = error,
        };

        private OrderIntent NewRow(OrderRequest req, OrderStatus status = OrderStatus.Pending, string? error = null)
            => RowFor(Guid.NewGuid().ToString("N"), req, DateTime.UtcNow, status, error);

        // ── placing ──────────────────────────────────────────────────────────────

        /// <summary>
        /// Place a strategy's order. Refused while an order on that side of the symbol is unsettled in a way the
        /// strategy cannot see (see <see cref="UnsettledOnSide"/>), and once <paramref name="armed"/> says no: a
        /// flatten that follows a disarm finds every order that got through. No row is written, so it may be sent again.
        /// <paramref name="admit"/> is the risk check: given the position this order would act on
        /// (<paramref name="held"/> plus what is already on its way) it returns why not, or null.
        /// </summary>
        public async Task<OrderIntent> PlaceAsync(OrderRequest req, CancellationToken ct, Func<decimal>? held = null, Func<decimal, string?>? admit = null,
            Func<bool>? armed = null)
        {
            Unresolved going;
            string? unsettled, refused = null;
            lock (BookLock)
                lock (sync)
                {
                    going = new Unresolved { Order = NewRow(req) };   // stamped under the lock: a saved book has every order placed before it
                    unsettled = armed?.Invoke() == false ? "the deployment was disarmed" : UnsettledOnSide(req);
                    if (unsettled == null && admit != null) refused = admit(Exposure(req, held?.Invoke() ?? 0m));
                    if (unsettled == null && refused == null) outgoing.Add(going);
                }
            if (unsettled != null)
            {
                err($"[{deploymentId}] order {req.IntentId} ({req.Side} {req.Qty} {req.Symbol}) not sent: {unsettled}", null);
                return NewRow(req, OrderStatus.Rejected, "Not sent: " + unsettled);
            }
            if (refused != null)
            {
                var row = NewRow(req, OrderStatus.Rejected, "Blocked by RiskGate: " + refused);
                try { await orderRepo.InsertAsync(row, ct); } catch { }
                return row;
            }
            return await SendAsync(going, ct);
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

        // One of the desk's own orders.
        private Task<OrderIntent> PlaceAsync(OrderRequest req, Bracket? closes, CancellationToken ct)
        {
            Unresolved going;
            lock (sync) outgoing.Add(going = new Unresolved { Order = NewRow(req), Closes = closes });
            return SendAsync(going, ct);
        }

        /// <summary>
        /// The row and the book in one commit. It only saves time: when it fails, what is not stored is left to the two
        /// separate writes, which decide whether the order may go out.
        /// </summary>
        private async Task<(bool Row, bool Book)> TryRecordTogetherAsync(OrderIntent row, CancellationToken ct)
        {
            if (PersistWithRow == null) return (false, false);
            try
            {
                await PersistWithRow((conn, tx) => OrderRepository.InsertAsync(conn, tx, row, ct), ct);
                return (true, true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                log($"[{deploymentId}] order {row.IntentId} and the live book could not be stored together ({ex.Message}); storing them one after the other");
                // A commit that reports a failure may have gone through, and the same row cannot be written twice.
                try { return (await orderRepo.IsStoredAsync(row), false); }
                catch (Exception) { return (false, false); }
            }
            finally { OrderRepository.NoteWritten(); }
        }

        private async Task<OrderIntent> SendAsync(Unresolved going, CancellationToken ct)
        {
            var row = going.Order;
            var req = row.Request;
            try
            {
                var (rowStored, bookStored) = await TryRecordTogetherAsync(row, ct);
                try { if (!rowStored) await orderRepo.InsertAsync(row, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    err($"[{deploymentId}] order {req.IntentId} could not be recorded, so it was not sent", ex);
                    return RowFor(row.Id, req, row.PlacedUtc, OrderStatus.Rejected, "Not sent: the order could not be recorded (" + ex.Message + ")");
                }
                // Saved before it is sent, with its stop and target: a restart in between looks it up at the venue.
                if (!bookStored) await SaveAsync();

                // Once the row exists the venue call is not cancelled by the caller: an abandoned request has an
                // unknown outcome, and a strategy's 10 s budget running out is no reason to create one.
                OrderIntent placed;
                try { placed = await exchange.PlaceOrderAsync(deploymentId, req, CancellationToken.None); }
                catch (Exception ex) { placed = RowFor(row.Id, req, row.PlacedUtc, OrderStatus.Pending, ex.Message); }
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
                        lock (sync) { outgoing.Remove(going); going.Order = result; unresolved.Add(going); }
                        err($"[{deploymentId}] the outcome of order {req.IntentId} ({req.Side} {req.Qty} {req.Symbol}) is unknown: {result.Error ?? "no exchange id"}; looking it up by its client id", null);
                    }
                    else Track(result, req, going.Closes);
                }
                try { await orderRepo.UpdateStatusAsync(row.Id, result.Status, result.ExchangeOrderId, result.Error, CancellationToken.None, req.Qty); }
                catch (Exception ex) { err($"[{deploymentId}] order {req.IntentId} ({result.ExchangeOrderId}) was sent but its row could not be updated; the session still follows it", ex); }
                return result;
            }
            finally
            {
                lock (sync) outgoing.Remove(going);
                await SaveAsync();
            }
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
                outgoing.RemoveAll(o => o.Order.Id == placed.Id);
                tracked[placed.ExchangeOrderId!] = new Tracked
                {
                    ExchangeOrderId = placed.ExchangeOrderId!, InternalId = placed.Id, Request = req, PlacedUtc = placed.PlacedUtc,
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
            await SaveAsync();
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
            finally { gate.Release(); await SaveAsync(); }
        }

        /// <summary>Reconcile, and again for a few seconds while an order is unsettled: a market order's fill can take a moment to show.</summary>
        public async Task SettleAsync(Func<LiveFill, Task> book, CancellationToken ct)
        {
            await ReconcileAsync(book, ct);
            for (int i = 0; i < 3 && HasUnsettledOrder; i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                await ReconcileAsync(book, ct);
            }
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
                else (exchange as FirmGatedOrderRouter)?.NeverPlaced(u.Order.IntentId);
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
            lock (sync)
            {
                ids = (only ?? (IEnumerable<string>)tracked.Keys).Where(tracked.ContainsKey).ToList();
                foreach (var id in ids) tracked[id].ShownOpen = false;
            }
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
                    order.ShownOpen = !ef.Closed;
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
                    if (ef.Closed)
                    {
                        order.Closed = true;
                        tracked.Remove(ef.ExchangeOrderId);
                        if (incQty > 1e-12m) inBooking.Add(order);
                    }
                }

                if (incQty > 1e-12m)
                {
                    var fill = new FillEvent
                    {
                        OrderId = order.InternalId, IntentId = order.IntentId, Qty = incQty, Price = ef.AvgPrice, Fee = incFee,
                        FeeCurrency = "USD", FilledUtc = DateTime.UtcNow, Symbol = order.Symbol,
                    };
                    void Booked()
                    {
                        lock (sync)
                        {
                            order.BookedQty = order.SeenQty;
                            order.BookedFee = order.SeenFee;
                            inBooking.Remove(order);
                        }
                    }
                    if (!await AlreadyRecordedAsync(order))
                    {
                        try { await fillRepo.InsertAsync(fill, CancellationToken.None); }
                        catch (Exception ex) { err($"[{deploymentId}] fill for {order.IntentId} could not be recorded", ex); }
                    }
                    try { await book(new LiveFill { Fill = fill, Side = ef.Side, Booked = Booked }); }
                    catch (Exception ex) { err($"[{deploymentId}] booking the fill for {order.IntentId} failed", ex); }
                    Booked();
                }
                if (incQty > 1e-12m || ef.Closed)
                {
                    var status = !ef.Closed ? OrderStatus.PartiallyFilled : ef.CumulativeQty > 0m ? OrderStatus.Filled : OrderStatus.Cancelled;
                    try { await orderRepo.UpdateStatusAsync(order.InternalId, status, ct: CancellationToken.None); }
                    catch (Exception ex) { err($"[{deploymentId}] status of {order.IntentId} could not be recorded", ex); }
                }
            }
        }

        // A restart between writing a fill's row and saving the book brings the same fill here again: the ledger
        // needs it, the fills table already has it.
        private async Task<bool> AlreadyRecordedAsync(Tracked order)
        {
            if (!order.Restored) return false;
            order.Restored = false;
            try { return (await fillRepo.ListByOrderAsync(order.InternalId)).Sum(f => f.Qty) >= order.SeenQty * 0.999999m; }
            catch (Exception ex) { err($"[{deploymentId}] fills of {order.IntentId} could not be read", ex); return false; }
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
                tracked[legId] = new Tracked { ExchangeOrderId = legId, InternalId = row.Id, Request = req, PlacedUtc = row.PlacedUtc, Bracket = b, IsCloseLeg = true };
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
            finally { gate.Release(); await SaveAsync(); }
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
                if (!exiting && b.StopPending && openLegs.Count == 0 && StrategyClosing(b)) return;           // a flatten took the stop off to close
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
                IntentId = Guid.NewGuid().ToString("N"), Side = b.ExitSide, Type = OrderType.Market, Symbol = b.Symbol, Qty = qty, ReduceOnly = true,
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

        // A market order that closes this bracket's position, the strategy's own or a flatten's, is on its way: going out,
        // waiting for its fill, or of unknown outcome. Call under the lock.
        private bool StrategyClosing(Bracket b)
        {
            bool Closes(OrderSide side, string symbol) => side == b.ExitSide && string.Equals(symbol, b.Symbol, StringComparison.OrdinalIgnoreCase);
            return tracked.Values.Any(t => !t.IsCloseLeg && t.Type == OrderType.Market && Closes(t.Side, t.Symbol))
                || outgoing.Any(o => o.Closes == null && o.Order.Request.Type == OrderType.Market && Closes(o.Order.Request.Side, o.Order.Request.Symbol))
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
            if (stub.Status == OrderStatus.Cancelled) lock (sync) t.Cancelled = true;
            if (stub.Status is OrderStatus.Cancelled or OrderStatus.Filled) return true;
            err($"[{deploymentId}] cancel of {t.IntentId} ({exchangeOrderId}) was not confirmed: {stub.Error}", null);
            return false;
        }

        // ── flattening ───────────────────────────────────────────────────────────

        /// <summary>
        /// Leave the deployment with no position and nothing resting at the venue: wait for orders on their way
        /// out, book what has executed, cancel every open order (entries and close legs alike, or a resting stop
        /// sells again after the position is gone), book again, close what is held at market and wait briefly for
        /// the fills. Throws <see cref="LiveFlattenException"/> naming everything that could not be shown done. A closing
        /// order that is only slow to fill is not a failure: <see cref="WatchClosingAsync"/> follows it from there.
        /// What the account no longer has (it was closed by hand) and a rest too small for the venue to trade are
        /// reported to <paramref name="writeOff"/>. While a position stays open its stop is put back.
        /// </summary>
        public async Task FlattenAsync(Func<IReadOnlyDictionary<string, decimal>> positions, Func<OrderRequest, OrderRequest> prepare,
            Func<LiveFill, Task> book, CancellationToken ct, Action<string, decimal>? writeOff = null)
        {
            var closes = new HashSet<string>(StringComparer.Ordinal);                         // intents sent here
            var notClosed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // why, by symbol
            LeftBehind = null;
            await gate.WaitAsync(ct);
            try
            {
                lock (sync) closing = false;
                await OutgoingAnsweredAsync(ct);
                await ResolveUnknownAsync(ct);
                await ProcessFillsAsync(null, book, ct);
                if (await DiscoverLegsAsync(ct)) await ProcessFillsAsync(null, book, ct);
                await CancelAllAsync(closes, book, ct);
                // Before the close is sent and the gate opens: a restart, or a bar's pass while the fills are waited
                // for, would take a stop that came off here for one that failed at the venue.
                lock (sync) BareBrackets();
                foreach (var (symbol, qty) in positions())
                    if (qty != 0m && await CloseAsync(symbol, qty, prepare, closes, writeOff, ct) is { } why) notClosed[symbol] = why;
            }
            finally { gate.Release(); await SaveAsync(); }

            await SettleAsync(book, ct);

            var problems = new List<string>();
            await gate.WaitAsync(ct);
            try
            {
                await CancelAllAsync(closes, book, ct);   // a close leg the venue has only shown by now
                var held = new Dictionary<string, decimal>(positions(), StringComparer.OrdinalIgnoreCase);
                decimal PositionOf(string symbol) => held.GetValueOrDefault(symbol);
                List<Bracket> bare;
                lock (sync)
                {
                    CutToPosition(brackets.Where(b => !b.Done).ToList(), PositionOf);
                    brackets.RemoveAll(IsOver);
                    problems.AddRange(outgoing.Concat(unresolved).Select(u => u.Order.Request)
                        .Select(r => $"the outcome of {r.IntentId} ({r.Side} {r.Qty} {r.Symbol}) is unknown and it may be working at the venue"));
                    problems.AddRange(tracked.Values.Where(t => !closes.Contains(t.IntentId)).Select(t => $"{t.IntentId} ({t.ExchangeOrderId}) is still open at the venue"));
                    problems.AddRange(brackets.Where(b => !b.LegMissing && b.FilledQty > 0m && b.LegIds.Count == 0)
                        .Select(b => $"the close order for {b.ParentIntentId} was not found and may still rest at the venue"));
                    bool working = false;
                    foreach (var (symbol, qty) in held.Where(h => h.Value != 0m))
                    {
                        if (notClosed.TryGetValue(symbol, out var why)) problems.Add(why);
                        else if (MarketOrderOut(symbol, ExitSideOf(qty))) working = true;
                        else problems.Add($"{qty} {symbol} is still held and no order is closing it");
                    }
                    closing = working && problems.Count == 0;

                    // The stops came off for the close. Where nothing is closing the position after all, they go back.
                    bare = BareBrackets();
                    bare.RemoveAll(StrategyClosing);
                }
                foreach (var b in bare)
                {
                    decimal qty = Math.Min(b.Remaining, Held(PositionOf(b.Symbol), b.EntrySide));
                    lock (sync) b.LegReducedBy = b.ReducedBy;
                    if (qty > Dust) NoteAttempt(b, await PlaceStopAsync(b, qty, prepare));
                }
            }
            finally { gate.Release(); await SaveAsync(); }
            if (problems.Count > 0) throw new LiveFlattenException(string.Join("; ", problems));
        }

        // Brackets with something left to close whose stop was taken off are marked to have it placed again;
        // returned are those where that can be done now. Call under the lock.
        private List<Bracket> BareBrackets()
        {
            var off = brackets.Where(b => !b.Done && b.LegIds.Count > 0 && b.Remaining > Dust && !unresolved.Any(u => u.Closes == b)
                && !b.LegIds.Any(id => tracked.TryGetValue(id, out var leg) && !leg.Cancelled)).ToList();
            foreach (var b in off) b.StopPending = true;
            return off.Where(b => !b.LegIds.Any(tracked.ContainsKey)).ToList();
        }

        /// <summary>How long a flatten waits for the venue's answer to orders already going out.</summary>
        internal TimeSpan AnswerWait { get; set; } = TimeSpan.FromSeconds(15);

        // An order between the check that let it through and the venue's answer is in neither the followed orders
        // nor the position. Called under the gate, where only the strategy's own orders can be going out.
        private async Task OutgoingAnsweredAsync(CancellationToken ct)
        {
            for (var until = DateTime.UtcNow + AnswerWait; ;)
            {
                lock (sync) if (outgoing.Count == 0) return;
                if (DateTime.UtcNow >= until) return;
                await Task.Delay(50, ct);
            }
        }

        // Cancel what is followed, except the orders in keep, and read its last fills; a few tries, since the
        // venue may be refusing calls for a moment.
        private async Task CancelAllAsync(IReadOnlySet<string> keep, Func<LiveFill, Task> book, CancellationToken ct)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                List<Tracked> open;
                lock (sync) open = tracked.Values.Where(t => !keep.Contains(t.IntentId)).ToList();
                if (open.Count == 0) return;
                if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(1), ct);
                foreach (var t in open) if (!t.Cancelled) await CancelTrackedAsync(t.ExchangeOrderId);
                await ProcessFillsAsync(null, book, ct);
            }
        }

        // Close one holding at market. Returns why no closing order is out for it, or null: one is, its outcome
        // is unknown (and it is followed as such), or nothing is left to close.
        private async Task<string?> CloseAsync(string symbol, decimal qty, Func<OrderRequest, OrderRequest> prepare, HashSet<string> closes,
            Action<string, decimal>? writeOff, CancellationToken ct)
        {
            var side = ExitSideOf(qty);
            decimal amount = Math.Abs(qty);
            lock (sync)
                if (ExitUnsettled(symbol, side)) return $"{amount} {symbol} was not closed, because an earlier closing order may already have executed";

            // Reduce-only: Kraken takes a margin order for more than is open and opens a position the other way with the rest.
            OrderRequest Close() => prepare(new OrderRequest
            {
                IntentId = Guid.NewGuid().ToString("N"), Side = side, Type = OrderType.Market, Symbol = symbol, Qty = amount, ReduceOnly = true,
            });
            Task<OrderIntent> SendCloseAsync()
            {
                var req = Close();
                closes.Add(req.IntentId);
                return PlaceAsync(req, null, CancellationToken.None);
            }
            bool margin = Close().Leverage > 1m;
            // Cuts the amount to what the account holds; the rest was closed elsewhere and comes off the ledger.
            async Task<bool> CutToAccountAsync()
            {
                if (writeOff == null || await AtVenueAsync(symbol, Math.Sign(qty) * amount, margin, ct) is not { } there) return false;
                if (there <= Dust) there = 0m;
                await ReportAsync("Live holding was not at the venue", $"written-off:{deploymentId}:{symbol}",
                    $"The account holds {there} {symbol} of the {amount} this deployment had, so the rest was closed elsewhere and is written off.");
                writeOff(symbol, Math.Sign(qty) * (amount - there));
                amount = there;
                return true;
            }

            if (margin) await CutToAccountAsync();
            if (amount == 0m) return null;
            var placed = await SendCloseAsync();
            if (placed.Status == OrderStatus.Rejected && !BelowMinimum(placed.Error) && await CutToAccountAsync())
            {
                if (amount == 0m) return null;
                placed = await SendCloseAsync();
            }
            if (placed.Status != OrderStatus.Rejected) return null;
            if (writeOff == null || !BelowMinimum(placed.Error)) return $"closing {amount} {symbol} was refused: {placed.Error}";

            // No order can ever close this, so it must not keep the deployment from being paused or stopped.
            string rest = $"{amount} {symbol}";
            LeftBehind = LeftBehind == null ? rest : $"{LeftBehind}, {rest}";
            await ReportAsync("Live rest too small to close", $"below-minimum:{deploymentId}:{symbol}",
                $"{rest} is below Kraken's minimum order size, so it cannot be closed ({placed.Error}). It is left on Kraken and taken off this deployment's book.");
            writeOff(symbol, Math.Sign(qty) * amount);
            return null;
        }

        /// <summary>What the last flatten had to leave at the venue as too small to trade; null when nothing.</summary>
        public string? LeftBehind { get; private set; }

        // "EOrder:Order minimum not met", "EOrder:Cost minimum not met", "EGeneral:Invalid arguments:volume minimum not met".
        private static bool BelowMinimum(string? error) => error?.Contains("minimum not met", StringComparison.OrdinalIgnoreCase) == true;

        private async Task ReportAsync(string title, string dedupeKey, string message)
        {
            err($"[{deploymentId}] {message}", null);
            await LiveOrderGate.AlertAsync(title, $"{deploymentId}: {message}", dedupeKey);
        }

        private static OrderSide ExitSideOf(decimal position) => position > 0m ? OrderSide.Sell : OrderSide.Buy;

        private static bool Is(OrderRequest r, string symbol, OrderSide side) => r.Side == side && string.Equals(r.Symbol, symbol, StringComparison.OrdinalIgnoreCase);

        // An order on this side may have executed without the ledger knowing, so the position it shows is not to
        // be closed again. A stop the venue has just shown open has not. Call under the lock.
        private bool ExitUnsettled(string symbol, OrderSide side)
            => outgoing.Concat(unresolved).Any(u => Is(u.Order.Request, symbol, side))
                || tracked.Values.Any(t => Is(t.Request, symbol, side) && (t.Type == OrderType.Market || t.Cancelled || !t.ShownOpen));

        // A market order on this side is on its way, waiting for its fill or of unknown outcome. Call under the lock.
        private bool MarketOrderOut(string symbol, OrderSide side)
            => tracked.Values.Select(t => t.Request).Concat(outgoing.Concat(unresolved).Select(u => u.Order.Request))
                .Any(r => r.Type == OrderType.Market && Is(r, symbol, side));

        // Nothing of the bracket is left to close, and nothing of it can still be at the venue. Call under the lock.
        private bool IsOver(Bracket b)
            => b.Done || b.Remaining <= Dust && !tracked.ContainsKey(b.ParentId) && !b.LegIds.Any(tracked.ContainsKey) && !unresolved.Any(u => u.Closes == b)
                && (b.FilledQty <= 0m || b.LegIds.Count > 0 || b.LegMissing);

        // The last flatten's closing orders were accepted, but had not closed everything when it returned.
        private bool closing;

        /// <summary>The deployment is trading again, so an earlier flatten is no longer followed.</summary>
        internal void ForgetClosing() { lock (sync) closing = false; }

        /// <summary>A flatten's closing order is still working.</summary>
        internal bool StillClosing(IReadOnlyDictionary<string, decimal> held)
        {
            lock (sync) return closing && held.Any(h => MarketOrderOut(h.Key, ExitSideOf(h.Value)));
        }

        /// <summary>
        /// Follow up a flatten that returned while its closing order was still working: once that order has ended
        /// with something still held, the deployment is marked errored and an alert goes out, because it reads as
        /// paused with a position open. Called on each pass, after reconciling.
        /// </summary>
        internal async Task WatchClosingAsync(IReadOnlyDictionary<string, decimal> held, DeploymentRepository deployments)
        {
            string left;
            lock (sync)
            {
                if (!closing) return;
                var open = held.Where(h => !MarketOrderOut(h.Key, ExitSideOf(h.Value))).Select(h => $"{h.Value:0.########} {h.Key}").ToList();
                if (held.Count > 0 && open.Count == 0) return;
                closing = false;
                if (held.Count == 0) return;
                left = string.Join(", ", open);
            }
            string message = $"The closing order ended with {left} still held, so the position is open on Kraken. Pause or stop the deployment again to close it.";
            await ReportAsync("Live position was not closed", $"flatten-failed:{deploymentId}", message);
            try { await deployments.UpdateStatusAsync(deploymentId, DeploymentStatus.Errored, message, CancellationToken.None); }
            catch (Exception ex) { err($"[{deploymentId}] could not record that the position is still open", ex); }
        }

        // How much of a holding the account really has when that is less than the holding; null when it is all there or
        // the account could not be read. Asked twice, since a fill of a moment ago may not show there yet.
        private async Task<decimal?> AtVenueAsync(string symbol, decimal qty, bool margin, CancellationToken ct)
        {
            if (holdings == null) return null;
            try
            {
                for (int i = 0; ; i++)
                {
                    decimal there = Math.Max(0m, (await holdings.ReadHoldingsAsync(margin, ct))(symbol) * Math.Sign(qty));
                    if (there >= Math.Abs(qty)) return null;
                    if (i > 0) return there;
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { err($"[{deploymentId}] what the account holds of {symbol} could not be read", ex); return null; }
        }
    }
}
