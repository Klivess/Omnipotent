using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Services.OmniTrader.Risk
{
    /// <summary>
    /// Holds the strategy engine's live sessions to the firm's gross and venue exposure limits. Their orders
    /// go straight to Kraken rather than through the order service, so those limits never saw them.
    ///
    /// Only the part of an order that adds exposure is measured, and only the order that would pass a limit
    /// is refused: the session stays armed. It works from the firm's last scheduled valuation plus what
    /// sessions have sent since, because valuing every venue takes longer than a strategy may wait. Cash is
    /// not checked here: Kraken refuses an order the account cannot pay for. Loss and drawdown limits
    /// reach sessions through safe mode.
    /// </summary>
    public sealed class SessionExposureGuard
    {
        /// <summary>Valuations come every five minutes; one much older is no longer a measurement.</summary>
        private static readonly TimeSpan MaxStateAge = TimeSpan.FromMinutes(20);

        private readonly Func<RiskLimits> limits;
        private readonly InstrumentMaster instruments;
        private readonly Func<string, CancellationToken, Task<decimal>> price;
        private readonly Func<CancellationToken, Task<RiskPortfolioState>> value;
        private readonly Func<string, Task>? onRefused;
        private readonly SemaphoreSlim valuing = new(1, 1);
        private readonly object sync = new();
        private (RiskPortfolioState Portfolio, DateTime AtUtc)? last;
        private readonly List<Change> changes = new();

        /// <summary>Exposure an order added or took off that the last valuation may not include.</summary>
        public sealed class Change
        {
            internal DateTime AtUtc { get; init; }
            internal decimal Notional { get; init; }
        }

        public SessionExposureGuard(Func<RiskLimits> limits, InstrumentMaster instruments,
            Func<string, CancellationToken, Task<decimal>> price, Func<CancellationToken, Task<RiskPortfolioState>> value,
            Func<string, Task>? onRefused = null)
        {
            this.limits = limits;
            this.instruments = instruments;
            this.price = price;
            this.value = value;
            this.onRefused = onRefused;
        }

        /// <summary>Take a valuation built after a reconciliation that started at <paramref name="reconciledFromUtc"/>:
        /// what sessions did before then is in the book it values.</summary>
        public void Observe(RiskPortfolioState portfolio, DateTime reconciledFromUtc)
        {
            lock (sync)
            {
                last = (portfolio, DateTime.UtcNow);
                changes.RemoveAll(c => c.AtUtc < reconciledFromUtc);
            }
        }

        /// <summary>
        /// Admit an order that adds <paramref name="addedQuantity"/> to what its session holds, or say why
        /// not. An admitted order counts until a valuation includes it; <see cref="Release"/> takes it back
        /// when the venue refuses it.
        /// </summary>
        public async Task<(Change? Admitted, string? Refusal)> AdmitAsync(OrderRequest request, decimal addedQuantity, CancellationToken ct = default)
        {
            if (addedQuantity <= 0m) return (null, null);
            decimal? notional;
            RiskPortfolioState? portfolio;
            try
            {
                portfolio = await CurrentAsync(ct);
                notional = portfolio == null ? null : await NotionalAsync(request, addedQuantity, portfolio, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { portfolio = null; notional = null; }
            if (portfolio == null || notional == null)
                return (null, "the firm's exposure cannot be measured right now, so its limits cannot be checked");

            string refusal;
            lock (sync)
            {
                var cap = limits();
                decimal since = changes.Sum(c => c.Notional);
                decimal gross = portfolio.GrossExposure + since + notional.Value;
                decimal venue = portfolio.ExposureByVenue.GetValueOrDefault(VenueId.Kraken) + since + notional.Value;
                if (gross <= cap.MaxGrossExposure && venue <= cap.MaxVenueExposure)
                {
                    var change = new Change { AtUtc = DateTime.UtcNow, Notional = notional.Value };
                    changes.Add(change);
                    return (change, null);
                }
                refusal = gross > cap.MaxGrossExposure
                    ? $"gross exposure would reach {gross:F2} (firm limit {cap.MaxGrossExposure:F2})"
                    : $"exposure at Kraken would reach {venue:F2} (firm limit {cap.MaxVenueExposure:F2})";
            }
            if (onRefused != null) try { await onRefused($"{request.Side} {addedQuantity:0.########} {request.Symbol}: {refusal}"); } catch { }
            return (null, refusal);
        }

        public void Release(Change change) { lock (sync) changes.Remove(change); }

        /// <summary>A market order that closed exposure makes room at once. A resting stop or limit has not
        /// closed anything yet, so it does not.</summary>
        public async Task NoteReductionAsync(OrderRequest request, CancellationToken ct = default)
        {
            if (request.Type != OrderType.Market) return;
            RiskPortfolioState? portfolio;
            lock (sync) portfolio = last?.Portfolio;
            if (portfolio == null) return;
            try
            {
                if (await NotionalAsync(request, request.Qty, portfolio, ct) is { } notional)
                    lock (sync) changes.Add(new Change { AtUtc = DateTime.UtcNow, Notional = -notional });
            }
            catch (Exception) { /* the next valuation shows it */ }
        }

        private async Task<RiskPortfolioState?> CurrentAsync(CancellationToken ct)
        {
            if (Fresh() is { } known) return known;
            await valuing.WaitAsync(ct);
            try
            {
                if (Fresh() is { } since) return since;
                var portfolio = await value(ct);
                lock (sync) last = (portfolio, DateTime.UtcNow);
                return portfolio;
            }
            finally { valuing.Release(); }
        }

        private RiskPortfolioState? Fresh()
        {
            lock (sync) return last is { } l && DateTime.UtcNow - l.AtUtc < MaxStateAge ? l.Portfolio : null;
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
            // The valuation carries money rates only, so a pair quoted in bitcoin goes through dollars.
            if (quote == "BTC") { unit *= await price("BTCUSDT", ct); quote = "USD"; }
            return unit > 0m && portfolio.RatesToReporting.TryGetValue(RiskPortfolioState.CurrencyKey(quote), out var rate) && rate > 0m
                ? quantity * unit * rate : null;
        }
    }
}
