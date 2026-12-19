using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Services.OmniTrader.Ledger
{
    /// <summary>
    /// What the strategy engine's live sessions have done at a venue. They trade the same Kraken
    /// account as the firm layer but keep their own order book, so reconciliation asks here before it
    /// calls a working order or a position change external.
    /// </summary>
    public interface IEngineActivity
    {
        /// <summary>True when a live engine session placed this working order, or the order is the
        /// venue's close leg of one it placed.</summary>
        Task<bool> OwnsOrderAsync(VenueOrderSnapshot order, CancellationToken ct = default);

        /// <summary>True when live engine sessions sent orders for this instrument to the venue since
        /// the given time.</summary>
        Task<bool> TradedSinceAsync(VenueId venue, string instrumentId, DateTime sinceUtc, CancellationToken ct = default);
    }

    /// <summary>The engine's live orders, read from its own order table.</summary>
    public sealed class EngineActivity : IEngineActivity
    {
        private readonly OrderRepository orders;
        private readonly InstrumentMaster instruments;

        public EngineActivity(OrderRepository orders, InstrumentMaster instruments)
        {
            this.orders = orders;
            this.instruments = instruments;
        }

        // Live sessions only ever route to Kraken.
        private static bool EngineTrades(VenueId venue) => venue == VenueId.Kraken;

        public async Task<bool> OwnsOrderAsync(VenueOrderSnapshot order, CancellationToken ct = default)
        {
            if (!EngineTrades(order.Venue)) return false;
            return await orders.FindLiveAsync(new[] { order.VenueOrderId, order.ParentVenueOrderId },
                order.ClientReference, ct) != null;
        }

        public async Task<bool> TradedSinceAsync(VenueId venue, string instrumentId, DateTime sinceUtc, CancellationToken ct = default)
        {
            if (!EngineTrades(venue)) return false;
            var symbols = await orders.ListLiveSymbolsSinceAsync(sinceUtc, ct);
            if (symbols.Count == 0) return false;

            // Spot inventory is held per asset, so an engine pair counts when it trades the same base.
            string engineSymbol = instruments.EngineSymbolFor(instrumentId);
            string? baseAsset = instruments.Get(instrumentId)?.BaseAsset;
            return symbols.Any(s =>
                string.Equals(s, engineSymbol, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(baseAsset)
                    && string.Equals(instruments.Resolve(s, venue)?.BaseAsset, baseAsset, StringComparison.OrdinalIgnoreCase)));
        }
    }
}
