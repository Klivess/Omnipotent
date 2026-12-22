using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Services.OmniTrader.Risk
{
    /// <summary>
    /// Holds the strategy engine's live sessions to the firm's gross and venue exposure limits. Their orders
    /// go straight to Kraken rather than through the order service, so those limits never saw them.
    ///
    /// Only the part of an order that adds exposure is measured, and only the order that would pass a limit
    /// is refused: the session stays armed. It works from the last reading (<see cref="Observe"/>) plus what
    /// sessions have sent since, because reading every venue takes longer than a strategy may wait. A
    /// reading is what the platform itself holds (<see cref="PlatformExposure"/>; Klives's own coins and shares are
    /// not the sessions' to be limited by) and what that does not contain: Kraken's margin positions, and the
    /// orders sessions have resting there. Where timing leaves a doubt, something is counted twice until the
    /// next reading rather than not at all. Cash is not checked here: Kraken refuses an order the account
    /// cannot pay for. Loss and drawdown limits reach sessions through safe mode.
    /// </summary>
    public sealed class SessionExposureGuard
    {
        /// <summary>Readings come every five minutes; one much older is no longer a measurement.</summary>
        private static readonly TimeSpan MaxReadingAge = TimeSpan.FromMinutes(20);
        /// <summary>How long after its answer was lost an order may still turn up at the venue.</summary>
        private static readonly TimeSpan LateArrival = TimeSpan.FromMinutes(2);

        private readonly Func<RiskLimits> limits;
        private readonly InstrumentMaster instruments;
        private readonly Func<string, CancellationToken, Task<decimal>> price;
        private readonly Func<CancellationToken, Task> read;
        private readonly Func<string, Task>? onRefused;
        private readonly SemaphoreSlim reading = new(1, 1);
        private readonly object sync = new();
        private Reading? last;
        private readonly List<Change> changes = new();

        /// <summary>Exposure an order added or took off since the last reading.</summary>
        public sealed class Change
        {
            internal string IntentId { get; init; } = "";
            /// <summary>What one unit of the order is worth in the reporting currency.</summary>
            internal decimal UnitValue { get; init; }
            /// <summary>How much of the order closes what its session held, which fills first.</summary>
            internal decimal Closing { get; init; }
            /// <summary>What a close took off, instead of the figures above.</summary>
            internal decimal Freed { get; init; }
            /// <summary>Null while the order is on its way.</summary>
            internal DateTime? AnsweredUtc { get; set; }
            internal string? ExchangeOrderId { get; set; }
            /// <summary>How much of the order fills in the end, and how much of that the last reading has.</summary>
            internal decimal Fills { get; set; }
            internal decimal FilledAtReading { get; set; }
            // What the session is left holding once this much has filled, long or short.
            private decimal HeldAfter(decimal filled) => Math.Abs(Closing - filled);
            internal decimal Counted => Freed > 0m ? -Freed : UnitValue * Math.Max(0m, HeldAfter(Fills) - HeldAfter(FilledAtReading));
        }

        private sealed record Reading(RiskPortfolioState Portfolio, decimal Gross, decimal AtKraken, DateTime TakenUtc,
            IReadOnlyList<(string Currency, decimal Amount)> Beyond, IReadOnlyList<OrderRequest> Resting);

        /// <param name="read">Reads everything now and hands it to <see cref="Observe"/>, for when the
        /// scheduled readings have stopped or failed.</param>
        public SessionExposureGuard(Func<RiskLimits> limits, InstrumentMaster instruments,
            Func<string, CancellationToken, Task<decimal>> price, Func<CancellationToken, Task> read,
            Func<string, Task>? onRefused = null)
        {
            this.limits = limits;
            this.instruments = instruments;
            this.price = price;
            this.read = read;
            this.onRefused = onRefused;
        }

        /// <summary>
        /// Take a new reading: a valuation, the Kraken reconciliation its book comes from, and the margin
        /// positions read after that. False, and nothing changes, when Kraken did not tell everything: then
        /// what sessions sent goes on counting. An order is dropped once it was answered before the
        /// reconciliation began and is not working any more, because what it filled is in what was read since.
        /// </summary>
        /// <param name="platform">What the platform holds of the valuation; without it the whole valuation counts.</param>
        public bool Observe(RiskPortfolioState portfolio, ReconciliationRun? kraken, IReadOnlyList<VenueMarginPosition>? margin, PlatformExposure? platform = null)
        {
            if (kraken == null || kraken.Error != null || margin == null
                || !kraken.CheckedKinds.Contains(BreakKind.Position) || !kraken.CheckedKinds.Contains(BreakKind.Order)) return false;

            var beyond = margin.Select(p => (p.QuoteCurrency, p.Notional)).ToList();
            foreach (var (instrumentId, value) in kraken.UnbookedValue.Where(u => platform == null || platform.IsTraded(u.Key)))
                beyond.Add((instruments.Get(instrumentId)?.QuoteCurrency ?? "USD", value));

            lock (sync)
            {
                changes.RemoveAll(c =>
                {
                    // Closes: the positions may have been read after one, so none is taken off twice.
                    if (c.Freed > 0m) return true;
                    if (kraken.Working.FirstOrDefault(o => IsOrder(o, c)) is { } working)
                    {
                        c.Fills = Math.Min(c.Fills, working.Quantity);
                        c.FilledAtReading = Math.Min(c.Fills, working.FilledQuantity);
                        return false;
                    }
                    if (c.AnsweredUtc is { } answered && answered < kraken.StartedUtc
                        && (c.ExchangeOrderId != null || answered + LateArrival < kraken.StartedUtc)) return true;
                    c.FilledAtReading = 0m; // counted in full from here on
                    return false;
                });
                var resting = kraken.EngineWorking.Where(o => !changes.Any(c => IsOrder(o, c)));
                var adding = AddingExposure(resting, margin);
                decimal gross = portfolio.GrossExposure, atKraken = portfolio.ExposureByVenue.GetValueOrDefault(VenueId.Kraken);
                if (platform != null)
                {
                    (gross, atKraken) = (platform.Gross, platform.AtKraken);
                    foreach (var (symbol, quantity, unitValue) in platform.HeldBySessions(kraken.Working,
                        id => changes.Any(c => c.IntentId == id), kraken.UnbookedValue.Keys))
                    {
                        gross += quantity * unitValue;
                        atKraken += quantity * unitValue;
                        // Not valued with the rest: priced when an order is measured.
                        if (unitValue <= 0m)
                            adding.Add(new OrderRequest { IntentId = "held:" + symbol, Side = OrderSide.Buy, Type = OrderType.Market, Symbol = symbol, Qty = quantity });
                    }
                }
                last = new Reading(portfolio, gross, atKraken, DateTime.UtcNow, beyond, adding);
            }
            return true;
        }

        private static bool IsOrder(VenueOrderSnapshot order, Change change)
        {
            // Kraken may give a client id back with dashes.
            static string Bare(string? id) => (id ?? "").Replace("-", "").ToLowerInvariant();
            return change.ExchangeOrderId != null ? order.VenueOrderId == change.ExchangeOrderId
                : Bare(order.ClientReference) == Bare(change.IntentId);
        }

        /// <summary>
        /// The parts of resting orders that would add exposure, for orders that were not admitted here: those
        /// from before a restart, and stops. On spot that is every buy. On margin it is what goes beyond
        /// closing the open position.
        /// </summary>
        private static List<OrderRequest> AddingExposure(IEnumerable<VenueOrderSnapshot> resting, IReadOnlyList<VenueMarginPosition> margin)
        {
            var open = margin.GroupBy(p => (p.BaseAsset, p.QuoteCurrency)).ToDictionary(g => g.Key, g => g.Sum(p => p.Quantity));
            var adding = new List<OrderRequest>();
            foreach (var order in resting)
            {
                decimal left = order.Quantity - order.FilledQuantity;
                var pair = KrakenVenueAdapter.SplitPair(order.VenueSymbol);
                if (order.OnMargin)
                {
                    decimal position = open.GetValueOrDefault(pair);
                    decimal closing = Math.Min(left, Math.Max(0m, order.Side == OrderSide.Sell ? position : -position));
                    if (closing > 0m) open[pair] = position + (order.Side == OrderSide.Sell ? -closing : closing);
                    left -= closing;
                }
                else if (order.Side == OrderSide.Sell) continue;
                if (left <= 0m) continue;
                adding.Add(new OrderRequest
                {
                    IntentId = order.VenueOrderId, Side = order.Side, Type = OrderType.Limit, Qty = left, LimitPrice = order.Price,
                    Symbol = pair.BaseAsset + (pair.Quote == "USD" ? "USDT" : pair.Quote)
                });
            }
            return adding;
        }

        /// <summary>
        /// Admit an order that adds to what its session holds, or say why not. The first
        /// <paramref name="closingQuantity"/> of it closes the session's position, so for one that turns the
        /// position over only the net increase is charged. The caller reports what became of an admitted order
        /// with <see cref="Answered"/>.
        /// </summary>
        public async Task<(Change? Admitted, string? Refusal)> AdmitAsync(OrderRequest request, decimal closingQuantity, CancellationToken ct = default)
        {
            if (request.Qty <= closingQuantity) return (null, null);
            string? refusal = null;
            while (refusal == null)
            {
                Reading? current = null;
                decimal? unitValue = null, beyond = null;
                string why = "";
                try
                {
                    current = await CurrentAsync(ct);
                    if (current != null)
                    {
                        unitValue = await NotionalAsync(request, 1m, current.Portfolio, ct);
                        beyond = await BeyondAsync(current, ct);
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { why = $" ({ex.Message})"; }
                if (current == null || unitValue == null || beyond == null)
                    return (null, "the firm's exposure cannot be measured right now, so its limits cannot be checked" + why);

                lock (sync)
                {
                    // A reading that came in meanwhile dropped changes that this one does not contain.
                    if (!ReferenceEquals(last, current)) continue;
                    var cap = limits();
                    decimal atVenue = current.AtKraken;
                    // Closes make no more room than there was exposure at Kraken.
                    var change = new Change { IntentId = request.IntentId, Closing = closingQuantity, Fills = request.Qty, UnitValue = unitValue.Value };
                    decimal more = Math.Max(-atVenue, beyond.Value + changes.Sum(c => c.Counted)) + change.Counted;
                    decimal gross = current.Gross + more;
                    decimal venue = atVenue + more;
                    if (gross <= cap.MaxGrossExposure && venue <= cap.MaxVenueExposure)
                    {
                        changes.Add(change);
                        return (change, null);
                    }
                    refusal = gross > cap.MaxGrossExposure
                        ? $"gross exposure would reach {gross:F2} (firm limit {cap.MaxGrossExposure:F2})"
                        : $"exposure at Kraken would reach {venue:F2} (firm limit {cap.MaxVenueExposure:F2})";
                }
            }
            if (onRefused != null) try { await onRefused($"{request.Side} {request.Qty - closingQuantity:0.########} {request.Symbol}: {refusal}"); } catch { }
            return (null, refusal);
        }

        /// <summary>What became of an admitted order; null when that is unknown. One the venue refused gives its
        /// room back, any other counts until a reading shows where it went.</summary>
        public void Answered(Change change, OrderIntent? answer)
        {
            lock (sync)
            {
                if (answer?.Status is OrderStatus.Rejected or OrderStatus.Cancelled) { changes.Remove(change); return; }
                change.ExchangeOrderId = string.IsNullOrEmpty(answer?.ExchangeOrderId) ? null : answer.ExchangeOrderId;
                change.AnsweredUtc = DateTime.UtcNow;
            }
        }

        public bool Counts(string? exchangeOrderId)
        {
            lock (sync) return exchangeOrderId != null && changes.Any(c => c.ExchangeOrderId == exchangeOrderId);
        }

        /// <summary>An order was cancelled after <paramref name="filledQuantity"/> of it had filled: only what
        /// filled since the last reading still counts.</summary>
        public void Cancelled(string exchangeOrderId, decimal filledQuantity)
        {
            lock (sync)
                foreach (var c in changes.Where(c => c.ExchangeOrderId == exchangeOrderId))
                    c.Fills = Math.Min(c.Fills, Math.Max(filledQuantity, c.FilledAtReading));
        }

        /// <summary>A market order that closed exposure makes room at once. A resting stop or limit has not
        /// closed anything yet, so it does not; nor does one sent before the last reading, which may
        /// show the position without it already.</summary>
        public async Task NoteReductionAsync(OrderRequest request, DateTime sentUtc, CancellationToken ct = default)
        {
            if (request.Type != OrderType.Market) return;
            Reading? current;
            lock (sync) current = last;
            if (current == null || sentUtc <= current.TakenUtc) return;
            try
            {
                if (await NotionalAsync(request, request.Qty, current.Portfolio, ct) is { } notional)
                    lock (sync)
                        if (ReferenceEquals(last, current)) changes.Add(new Change { IntentId = request.IntentId, Freed = notional });
            }
            catch (Exception) { /* the next reading shows it */ }
        }

        /// <summary>Take a reading now if there is none, so that the first order does not have to wait for it.</summary>
        public Task PrepareAsync(CancellationToken ct = default) => CurrentAsync(ct);

        private async Task<Reading?> CurrentAsync(CancellationToken ct)
        {
            if (Fresh() is { } known) return known;
            await reading.WaitAsync(ct);
            try
            {
                if (Fresh() is { } since) return since;
                await read(ct);
                return Fresh();
            }
            finally { reading.Release(); }
        }

        private Reading? Fresh()
        {
            lock (sync) return last is { } l && DateTime.UtcNow - l.TakenUtc < MaxReadingAge ? l : null;
        }

        /// <summary>What a reading holds that its valuation does not, in the reporting currency; null when a part
        /// cannot be priced or converted.</summary>
        private async Task<decimal?> BeyondAsync(Reading current, CancellationToken ct)
        {
            decimal total = 0m;
            foreach (var (currency, amount) in current.Beyond)
            {
                if (await ConvertAsync(amount, currency, current.Portfolio, ct) is not { } converted) return null;
                total += converted;
            }
            foreach (var order in current.Resting)
            {
                if (await NotionalAsync(order, order.Qty, current.Portfolio, ct) is not { } notional) return null;
                total += notional;
            }
            return total;
        }

        /// <summary>In the reporting currency, as the limits are; null when it cannot be priced or converted.</summary>
        private async Task<decimal?> NotionalAsync(OrderRequest request, decimal quantity, RiskPortfolioState portfolio, CancellationToken ct)
        {
            // A sell limit is a floor, not a size, so it counts at the higher of the two prices.
            decimal unit = request.LimitPrice ?? request.StopPrice ?? 0m;
            if (unit <= 0m || request.Side == OrderSide.Sell) unit = Math.Max(unit, await price(request.Symbol, ct));
            if (unit <= 0m) return null;
            string quote = instruments.Resolve(request.Symbol, VenueId.Kraken)?.QuoteCurrency
                ?? InstrumentMaster.SplitEnginePair(request.Symbol).Quote;
            return await ConvertAsync(quantity * unit, quote, portfolio, ct);
        }

        private async Task<decimal?> ConvertAsync(decimal amount, string quote, RiskPortfolioState portfolio, CancellationToken ct)
        {
            if (amount == 0m) return 0m;
            // The valuation carries money rates only, so a pair quoted in bitcoin goes through dollars.
            if (quote == "BTC") { amount *= await price("BTCUSDT", ct); quote = "USD"; }
            return amount > 0m && portfolio.RatesToReporting.TryGetValue(RiskPortfolioState.CurrencyKey(quote), out var rate) && rate > 0m
                ? amount * rate : null;
        }
    }
}
