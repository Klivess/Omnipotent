using Omnipotent.Services.OmniTrader.Persistence;

namespace Omnipotent.Services.OmniTrader.Sessions
{
    /// <summary>What the session manager needs of a real-money session, single- or multi-asset.</summary>
    internal interface ILiveSession
    {
        /// <summary>How often this session has been disarmed.</summary>
        int Disarms { get; }
        /// <summary>Arm, unless it was disarmed since <see cref="Disarms"/> read <paramref name="seen"/>.</summary>
        bool ArmUnlessDisarmedSince(int seen);
        void Disarm();
        Task StartAsync(CancellationToken externalToken = default);
        /// <summary>See <see cref="LiveOrderDesk.FlattenAsync"/>.</summary>
        Task FlattenAsync(CancellationToken ct = default);
        /// <summary>What the last flatten had to leave on Kraken as too small to trade; null when nothing.</summary>
        string? LeftBehind { get; }
        /// <summary>The closing order of an earlier flatten is still working.</summary>
        bool StillClosing { get; }
        Task ReconcileFillsAsync(CancellationToken ct);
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
        /// <summary>What it holds and what of its orders it has not booked yet, taken at one moment.</summary>
        LiveBook CaptureBook();
        int AdoptUnknownRows(IEnumerable<OrderRecord> rows, DateTime savedUtc);
    }
}
