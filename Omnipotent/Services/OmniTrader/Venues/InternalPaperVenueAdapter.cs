using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.MarketData;
using System.Collections.Concurrent;

namespace Omnipotent.Services.OmniTrader.Venues
{
    /// <summary>
    /// The firm's own paper venue. It behaves like a broker — orders get an identifier, resolve to an
    /// outcome, and can be queried back — so the order service, ledger and reconciliation exercise the
    /// exact same code path they use for Kraken and IG. Its ledger and audit scope are entirely
    /// separate from any real environment.
    ///
    /// Fills are simulated against live market data with an explicit cost model, so paper results stay
    /// comparable to demo and live rather than being optimistic. Market orders fill at once; limit,
    /// stop and take-profit orders rest until the mark reaches their price.
    ///
    /// The book (cash, holdings and orders) is saved to disk after every change and loaded at start,
    /// because the firm ledger keeps its paper positions across restarts and a venue that forgot them
    /// would read to reconciliation as every paper position having vanished.
    /// </summary>
    public sealed class InternalPaperVenueAdapter : IVenueAdapter
    {
        private readonly MarketDataRouter? marketData;
        private readonly Func<string, Task<decimal>> priceSource;
        private readonly ConcurrentDictionary<string, VenueOrderSnapshot> orders = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, decimal> inventory = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, RestingOrder> resting = new(StringComparer.OrdinalIgnoreCase);
        private readonly ChannelHealth health = new() { Channel = "internal-paper", Connected = true, LastOkUtc = DateTime.UtcNow };
        private readonly object bookLock = new();
        private readonly string? statePath;
        // Set when a saved book exists but could not be read: saving over it would erase the only copy.
        private bool saveBlocked;

        /// <summary>Terminal orders are kept this long so a late reconciliation can still read them.</summary>
        private static readonly TimeSpan TerminalOrderRetention = TimeSpan.FromDays(7);

        public decimal FeeFraction { get; set; } = 0.001m;
        public decimal SlippageFraction { get; set; } = 0.0005m;
        public decimal CashBalance { get; private set; }

        public VenueId Venue => VenueId.Internal;
        public TradingEnvironment Environment => TradingEnvironment.Paper;
        public bool IsConfigured => true;

        public VenueCapabilities Capabilities { get; } = new()
        {
            Venue = VenueId.Internal,
            DisplayName = "Internal Paper Simulator",
            Exposure = ExposureKind.Inventory,
            AssetClasses = new[] { AssetClass.Crypto, AssetClass.Index, AssetClass.Equity, AssetClass.Forex, AssetClass.Commodity },
            SupportsShort = true,
            SupportsLeverage = true,
            MaxLeverage = 10m,
            SupportsAttachedProtection = true,
            SupportsStreamingPrices = true,
            SupportsStreamingAccount = true,
            SupportsHistoricalData = true,
            SupportsDemoEnvironment = false,
            OrderTypes = new[] { OrderType.Market, OrderType.Limit, OrderType.StopLoss, OrderType.TakeProfit },
            Limitations =
            {
                ["Fills"] = "Fills are simulated at the last mark plus a configured slippage and fee; real queue position and partial liquidity are not modelled. "
                          + "Resting limit, stop and take-profit orders are checked against the mark when order reconciliation queries them (every few minutes), so a price that touches the level between checks is missed."
            }
        };

        public InternalPaperVenueAdapter(MarketDataRouter marketData, decimal startingCash = 10_000m, string? statePath = null)
            : this(symbol => marketData.GetLatestPriceAsync(symbol), startingCash,
                   statePath ?? Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.OmniTraderDirectory), "paper-venue.json"))
        {
            this.marketData = marketData;
        }

        /// <summary>Price source and state file supplied directly; a null path keeps the book in memory only.</summary>
        internal InternalPaperVenueAdapter(Func<string, Task<decimal>> priceSource, decimal startingCash, string? statePath)
        {
            this.priceSource = priceSource;
            this.statePath = statePath;
            CashBalance = startingCash;
            Load();
        }

        public VenueHealthSnapshot Health => new()
        {
            Venue = VenueId.Internal,
            Environment = TradingEnvironment.Paper,
            Configured = true,
            Channels = new List<ChannelHealth> { health }
        };

        public Task<bool> ConnectAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<IReadOnlyList<VenueInstrumentDescriptor>> GetInstrumentsAsync(string? search = null, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VenueInstrumentDescriptor>>(Array.Empty<VenueInstrumentDescriptor>());

        public Task<VenueAccountSnapshot> GetAccountAsync(CancellationToken ct = default)
        {
            lock (bookLock)
            {
                // Cash promised to resting buys and holdings promised to resting sells are not free.
                decimal committedCash = 0m;
                var reserved = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in resting.Values)
                {
                    if (r.Side == OrderSide.Buy) committedCash += r.Qty * (TriggerPrice(r) ?? 0m);
                    else reserved[r.Symbol] = (reserved.TryGetValue(r.Symbol, out var q) ? q : 0m) + r.Qty;
                }

                return Task.FromResult(new VenueAccountSnapshot
                {
                    Venue = VenueId.Internal,
                    AccountId = "paper",
                    Environment = TradingEnvironment.Paper,
                    AsOfUtc = DateTime.UtcNow,
                    BaseCurrency = "USD",
                    Balance = CashBalance,
                    AvailableFunds = CashBalance - committedCash,
                    Inventory = new Dictionary<string, decimal>(inventory, StringComparer.OrdinalIgnoreCase),
                    Reserved = reserved
                });
            }
        }

        public async Task<IReadOnlyList<VenuePositionSnapshot>> GetPositionsAsync(CancellationToken ct = default)
        {
            var snapshot = inventory.ToArray();
            var list = new List<VenuePositionSnapshot>();
            foreach (var (symbol, qty) in snapshot)
            {
                if (qty == 0m) continue;
                decimal mark = await MarkAsync(symbol);
                list.Add(new VenuePositionSnapshot
                {
                    Venue = VenueId.Internal,
                    VenueSymbol = symbol,
                    Quantity = qty,
                    Exposure = ExposureKind.Inventory,
                    MarkPrice = mark > 0 ? mark : null
                });
            }
            return list;
        }

        public Task<IReadOnlyList<VenueOrderSnapshot>> GetWorkingOrdersAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<VenueOrderSnapshot>>(
                orders.Values.Where(o => o.Status is OrderStatus.Open or OrderStatus.PartiallyFilled).ToList());

        public async Task<IReadOnlyList<VenueOrderSnapshot>> QueryOrdersAsync(IEnumerable<string> venueOrderIds, CancellationToken ct = default)
        {
            var ids = venueOrderIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // Resting orders fill only here, inside the order reconciliation that books the fill to the
            // ledger in the same pass. Filling from a position or working-order read would move the
            // book before the ledger and show reconciliation a difference nobody can explain.
            await TryTriggerAsync(ids);
            return ids.Where(orders.ContainsKey).Select(id => orders[id]).ToList();
        }

        public async Task<VenueSubmissionResult> SubmitOrderAsync(OrderRequest request, string clientReference, CancellationToken ct = default)
        {
            var order = new RestingOrder
            {
                Id = "paper-" + Guid.NewGuid().ToString("N")[..12],
                Symbol = request.Symbol,
                Side = request.Side,
                Type = request.Type,
                Qty = request.Qty,
                LimitPrice = request.LimitPrice,
                StopPrice = request.StopPrice,
                ClientReference = clientReference,
                CreatedUtc = DateTime.UtcNow
            };
            if (order.Type != OrderType.Market && TriggerPrice(order) is not > 0m)
                return VenueSubmissionResult.Rejected($"a {order.Type} order needs a price to rest at");

            decimal mark = await MarkAsync(request.Symbol);
            if (order.Type == OrderType.Market && mark <= 0m)
                return VenueSubmissionResult.Rejected("no mark price available to simulate a fill");

            lock (bookLock)
            {
                if (mark > 0m && IsTriggered(order, mark))
                    Fill(order, mark);
                else
                {
                    // Not reachable at the current mark (or no mark yet): it waits, like a real working order.
                    resting[order.Id] = order;
                    orders[order.Id] = Snapshot(order, OrderStatus.Open, 0m, null, 0m);
                }
                Save();
            }
            return VenueSubmissionResult.Accepted(order.Id, clientReference);
        }

        public Task<bool> CancelOrderAsync(string venueOrderId, CancellationToken ct = default)
        {
            lock (bookLock)
            {
                if (!resting.Remove(venueOrderId, out var order)) return Task.FromResult(false);
                orders[venueOrderId] = Snapshot(order, OrderStatus.Cancelled, 0m, null, 0m);
                Save();
                return Task.FromResult(true);
            }
        }

        public async Task<decimal> GetLatestPriceAsync(string venueSymbol, CancellationToken ct = default)
            => await MarkAsync(venueSymbol);

        public async Task<IReadOnlyList<OHLCCandle>> GetHistoricalCandlesAsync(string venueSymbol, TimeInterval interval, int count, CancellationToken ct = default)
        {
            if (marketData == null) return Array.Empty<OHLCCandle>();
            try { return await marketData.GetHistoricalCandlesAsync(venueSymbol, interval, count); }
            catch { return Array.Empty<OHLCCandle>(); }
        }

        // ── simulation ────────────────────────────────────────────────────────────

        private async Task<decimal> MarkAsync(string symbol)
        {
            try { return await priceSource(symbol); } catch { return 0m; }
        }

        private async Task TryTriggerAsync(IEnumerable<string> ids)
        {
            List<RestingOrder> candidates;
            lock (bookLock) candidates = ids.Where(resting.ContainsKey).Select(id => resting[id]).ToList();
            foreach (var order in candidates)
            {
                decimal mark = await MarkAsync(order.Symbol);
                if (mark <= 0m || !IsTriggered(order, mark)) continue;
                lock (bookLock)
                {
                    // Cancelled or filled by another caller while the mark was being read.
                    if (!resting.Remove(order.Id)) continue;
                    Fill(order, mark);
                    Save();
                }
            }
        }

        /// <summary>The level a non-market order waits for. Stops read the stop price first and
        /// take-profits the limit price first, the same fields the Kraken router sends.</summary>
        private static decimal? TriggerPrice(RestingOrder o) => o.Type switch
        {
            OrderType.Limit => o.LimitPrice,
            OrderType.StopLoss => o.StopPrice ?? o.LimitPrice,
            OrderType.TakeProfit => o.LimitPrice ?? o.StopPrice,
            _ => null
        };

        internal static bool IsTriggered(RestingOrder o, decimal mark)
        {
            if (o.Type == OrderType.Market) return true;
            if (TriggerPrice(o) is not { } level || level <= 0m) return false;
            bool buy = o.Side == OrderSide.Buy;
            return o.Type switch
            {
                // A limit or take-profit buys at or below its level and sells at or above it.
                OrderType.Limit or OrderType.TakeProfit => buy ? mark <= level : mark >= level,
                // A stop buys once the price has risen to it and sells once it has fallen to it.
                OrderType.StopLoss => buy ? mark >= level : mark <= level,
                _ => false
            };
        }

        /// <summary>Book a fill. Caller holds <see cref="bookLock"/>.</summary>
        private void Fill(RestingOrder order, decimal mark)
        {
            decimal fillPrice = order.Side == OrderSide.Buy
                ? mark * (1m + SlippageFraction)
                : mark * (1m - SlippageFraction);
            // A limit order never fills worse than its limit.
            if (order.Type == OrderType.Limit && order.LimitPrice is { } limit)
                fillPrice = order.Side == OrderSide.Buy ? Math.Min(fillPrice, limit) : Math.Max(fillPrice, limit);

            decimal notional = fillPrice * order.Qty;
            decimal fee = notional * FeeFraction;
            decimal signed = order.Side == OrderSide.Buy ? order.Qty : -order.Qty;
            CashBalance += order.Side == OrderSide.Buy ? -(notional + fee) : (notional - fee);
            inventory.AddOrUpdate(order.Symbol, signed, (_, existing) => existing + signed);
            orders[order.Id] = Snapshot(order, OrderStatus.Filled, order.Qty, fillPrice, fee);
        }

        private static VenueOrderSnapshot Snapshot(RestingOrder o, OrderStatus status, decimal filled, decimal? price, decimal fee) => new()
        {
            Venue = VenueId.Internal,
            VenueOrderId = o.Id,
            VenueSymbol = o.Symbol,
            Side = o.Side,
            Quantity = o.Qty,
            FilledQuantity = filled,
            AverageFillPrice = price,
            Fee = fee,
            FeeCurrency = "USD",
            Status = status,
            ClientReference = o.ClientReference,
            CreatedUtc = o.CreatedUtc
        };

        // ── persistence ───────────────────────────────────────────────────────────

        private void Load()
        {
            if (statePath == null || !File.Exists(statePath)) return;
            try
            {
                var book = JsonConvert.DeserializeObject<PaperBook>(File.ReadAllText(statePath))
                           ?? throw new InvalidDataException("empty paper book");
                CashBalance = book.Cash;
                foreach (var (symbol, qty) in book.Inventory) inventory[symbol] = qty;
                foreach (var o in book.Orders) orders[o.VenueOrderId] = o;
                foreach (var r in book.Resting) resting[r.Id] = r;
            }
            catch (Exception ex)
            {
                saveBlocked = true;
                health.LastErrorUtc = DateTime.UtcNow;
                health.LastError = $"Saved paper book at {statePath} could not be read ({ex.Message}); "
                                 + "it is left untouched and paper trades are not being saved until it is fixed or removed.";
            }
        }

        /// <summary>Write the book to a temp file and swap it in. Caller holds <see cref="bookLock"/>.</summary>
        private void Save()
        {
            if (statePath == null || saveBlocked) return;
            try
            {
                var cutoff = DateTime.UtcNow - TerminalOrderRetention;
                var book = new PaperBook
                {
                    Cash = CashBalance,
                    Inventory = inventory.Where(kv => kv.Value != 0m).ToDictionary(kv => kv.Key, kv => kv.Value),
                    Orders = orders.Values
                        .Where(o => o.Status is OrderStatus.Open or OrderStatus.PartiallyFilled || (o.CreatedUtc ?? DateTime.UtcNow) >= cutoff)
                        .ToList(),
                    Resting = resting.Values.ToList()
                };
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(statePath))!);
                string temp = statePath + ".tmp";
                File.WriteAllText(temp, JsonConvert.SerializeObject(book));
                if (File.Exists(statePath)) File.Replace(temp, statePath, statePath + ".bak");
                else File.Move(temp, statePath);
            }
            catch (Exception ex)
            {
                health.LastErrorUtc = DateTime.UtcNow;
                health.LastError = $"paper book save failed: {ex.Message}";
            }
        }

        internal sealed class RestingOrder
        {
            public string Id { get; init; } = "";
            public string Symbol { get; init; } = "";
            public OrderSide Side { get; init; }
            public OrderType Type { get; init; }
            public decimal Qty { get; init; }
            public decimal? LimitPrice { get; init; }
            public decimal? StopPrice { get; init; }
            public string? ClientReference { get; init; }
            public DateTime CreatedUtc { get; init; }
        }

        private sealed class PaperBook
        {
            public decimal Cash { get; set; }
            public Dictionary<string, decimal> Inventory { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public List<VenueOrderSnapshot> Orders { get; set; } = new();
            public List<RestingOrder> Resting { get; set; } = new();
        }
    }
}
