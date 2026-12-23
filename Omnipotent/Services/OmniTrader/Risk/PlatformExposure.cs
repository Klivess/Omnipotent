using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.Portfolio;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Services.OmniTrader.Risk
{
    /// <summary>
    /// The part of the firm's real-money exposure the platform created, which is what live sessions are held to
    /// the firm limits by. The rest is what Klives owns anyway (coins and shares the book merely adopted), and
    /// counted in, it could use up the limits before a session has bought anything.
    ///
    /// Two records make it up. A position a platform fill opened or added to counts whole; one it only sold part of
    /// is still what Klives owned, and does not count. What sessions bought is adopted by
    /// reconciliation like Klives's own coins, so it is read from the sessions' books instead. Where an asset has
    /// both, the larger counts, not the sum. Margin positions are not in here: the guard gets them separately.
    /// </summary>
    public sealed class PlatformExposure
    {
        /// <summary>Notional of the positions the platform opened or added to, in the reporting currency.</summary>
        public decimal Gross { get; private init; }
        public decimal AtKraken { get; private init; }

        private readonly HashSet<string> traded = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Holding> atKraken = new(StringComparer.OrdinalIgnoreCase);
        private IReadOnlyList<LiveBook> sessions = Array.Empty<LiveBook>();

        private sealed class Holding
        {
            /// <summary>Of the positions the platform opened or added to.</summary>
            public decimal Traded { get; set; }
            public decimal AtVenue { get; set; }
            /// <summary>What one unit is worth in the reporting currency; 0 when it is not known.</summary>
            public decimal UnitValue { get; set; }
        }

        /// <param name="spotSessions">The books of every live session without leverage, read after Kraken was.</param>
        public static PlatformExposure From(FirmPortfolioView view, FirmLedger ledger, InstrumentMaster instruments, IReadOnlyList<LiveBook> spotSessions)
        {
            bool Traded(PortfolioLine l) => ledger.HasPlatformAdditions(FirmLedger.AccountFor(l.Venue, l.Environment), l.InstrumentId);
            var real = view.Lines.Where(l => PortfolioService.IsRealMoney(l.Environment)).ToList();
            var result = new PlatformExposure
            {
                Gross = real.Where(Traded).Sum(l => l.Notional),
                AtKraken = real.Where(l => l.Venue == VenueId.Kraken && Traded(l)).Sum(l => l.Notional),
                sessions = spotSessions
            };
            foreach (var line in real.Where(l => l.Venue == VenueId.Kraken))
            {
                string asset = AssetOf(instruments.Get(line.InstrumentId)?.BaseAsset ?? BaseOf(line.InstrumentId));
                if (!result.atKraken.TryGetValue(asset, out var holding)) result.atKraken[asset] = holding = new Holding();
                decimal quantity = Math.Abs(line.Quantity);
                holding.AtVenue += Math.Abs(line.VenueQuantity ?? line.Quantity);
                if (quantity > 0m) holding.UnitValue = Math.Max(holding.UnitValue, Math.Abs(line.Notional) / quantity);
                if (!Traded(line)) continue;
                holding.Traded += quantity;
                result.traded.Add(line.InstrumentId);
            }
            return result;
        }

        /// <summary>Whether the platform opened or added to this Kraken position.</summary>
        internal bool IsTraded(string instrumentId) => traded.Contains(instrumentId);

        /// <summary>
        /// What sessions hold beyond the positions counted already, by asset, with a unit's value (0 when not known).
        /// A fill a session has not booked yet counts as held: single-symbol sessions book once a bar, and Kraken's
        /// balance does not say whose the coins are. One still on its way out does not: the guard charges it when it
        /// is admitted and goes on counting it, and the reading may be the one its admission waits for.
        /// </summary>
        /// <param name="stillCounted">Whether the guard goes on counting the order with this client id in full.</param>
        /// <param name="excessCounted">Instruments whose holding at Kraken beyond the book is counted separately.</param>
        internal IEnumerable<(string Symbol, decimal Quantity, decimal UnitValue)> HeldBySessions(
            IReadOnlyList<VenueOrderSnapshot> working, Func<string, bool> stillCounted, IEnumerable<string> excessCounted)
        {
            var held = new Dictionary<string, (string Symbol, decimal Quantity)>(StringComparer.OrdinalIgnoreCase);
            void Add(string symbol, decimal quantity)
            {
                if (quantity <= 0m) return;
                string asset = AssetOf(BaseOf(symbol));
                held[asset] = (symbol, held.GetValueOrDefault(asset).Quantity + quantity);
            }

            foreach (var book in sessions)
            {
                foreach (var p in book.Positions.Values) Add(p.Symbol, p.Qty);
                foreach (var o in book.Desk.Orders.Concat(book.Desk.Unknown).Where(o => o.Request.Side == OrderSide.Buy && !o.OnItsWay))
                {
                    var resting = working.FirstOrDefault(w => o.ExchangeOrderId != null ? w.VenueOrderId == o.ExchangeOrderId
                        : Bare(w.ClientReference) == Bare(o.Request.IntentId));
                    if (resting != null) Add(o.Request.Symbol, resting.FilledQuantity - o.BookedQty);
                    else if (!stillCounted(o.Request.IntentId)) Add(o.Request.Symbol, o.Request.Qty - o.BookedQty);
                }
            }

            var counted = excessCounted.Where(IsTraded).Select(BaseOf).Select(AssetOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (asset, (symbol, quantity)) in held)
            {
                if (counted.Contains(asset)) continue;
                // An asset Kraken did not show may only be spelled another way, so it is not cut to nothing.
                var there = atKraken.GetValueOrDefault(asset);
                decimal beyond = there == null ? quantity : Math.Min(quantity, there.AtVenue) - there.Traded;
                if (beyond > 0m) yield return (symbol, beyond, there?.UnitValue ?? 0m);
            }
        }

        private static string Bare(string? id) => (id ?? "").Replace("-", "").ToLowerInvariant();

        // Takes an engine pair, a venue symbol or an instrument id ("crypto:BTC/USD").
        private static string BaseOf(string symbol)
        {
            string pair = symbol[(symbol.IndexOf(':') + 1)..];
            return InstrumentMaster.SplitEnginePair(pair).BaseAsset is { Length: > 0 } asset ? asset : pair;
        }

        // "XBT.F" is the same coin earning rewards.
        private static string AssetOf(string asset)
            => KrakenVenueAdapter.NormalizeAsset(asset.EndsWith(".F", StringComparison.OrdinalIgnoreCase) ? asset[..^2] : asset);
    }
}
