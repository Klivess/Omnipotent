using Omnipotent.Services.OmniTrader.Persistence;

namespace Omnipotent.Services.OmniTrader.Sessions
{
    /// <summary>What the session manager needs of a real-money session, single- or multi-asset.</summary>
    internal interface ILiveSession
    {
        void Arm();
        void Disarm();
        Task StartAsync(CancellationToken externalToken = default);
        Task FlattenAsync(CancellationToken ct = default);
        Task ReconcileFillsAsync(CancellationToken ct);
        Task SettleOrdersAsync(CancellationToken ct);
        /// <summary>Signed quantity held by symbol; flat symbols are left out.</summary>
        IReadOnlyDictionary<string, decimal> Holdings { get; }
        bool HasOpenOrders { get; }
        /// <summary>Orders whose outcome at the venue is not known yet.</summary>
        int UnknownOrders { get; }
        decimal Leverage { get; }
        /// <summary>The position came from a saved book and has not been checked against the venue yet: its
        /// take-profits and stop resizing wait until it has.</summary>
        bool Unverified { get; }
        void MarkVerified();
        /// <summary>Checks the restored book against the venue; returns why they disagree, or null.</summary>
        Func<CancellationToken, Task<string?>>? Verify { get; set; }
        int AdoptUnknownRows(IEnumerable<OrderRecord> rows, DateTime savedUtc);
    }
}
