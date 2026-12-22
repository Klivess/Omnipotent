using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Services.OmniTrader.Ledger
{
    /// <summary>What economic event an entry records.</summary>
    public enum LedgerEntryKind
    {
        /// <summary>Cash moved in or out of an account.</summary>
        Cash = 0,
        /// <summary>Owned quantity of an asset changed (spot inventory).</summary>
        Inventory = 1,
        /// <summary>Derivative exposure opened, changed or closed (CFD).</summary>
        Exposure = 2,
        /// <summary>An explicit cost — see <see cref="CostKind"/> on the entry's detail.</summary>
        Cost = 3,
        /// <summary>Profit or loss realized on a closing trade.</summary>
        RealizedPnL = 4,
        /// <summary>A correction posted against an earlier entry. The original is never altered.</summary>
        Adjustment = 5
    }

    public enum CostKind
    {
        None = 0,
        Spread = 1,
        Commission = 2,
        Financing = 3,
        MakerTakerFee = 4,
        FxConversion = 5,
        BrokerAdjustment = 6
    }

    /// <summary>Whether a cost was measured, estimated, or simply not available. Performance reports
    /// must say which — an estimated cost presented as observed is a lie about the P&amp;L.</summary>
    public enum CostQuality { Observed = 0, Estimated = 1, Unavailable = 2 }

    /// <summary>Where an entry came from. Broker-originated activity the platform did not initiate is
    /// imported but permanently marked as external.</summary>
    public enum EntryOrigin { Platform = 0, BrokerReported = 1, ExternalManual = 2, Correction = 3 }

    public enum ReconciliationState { Unreconciled = 0, Matched = 1, Break = 2, Explained = 3 }

    /// <summary>
    /// One immutable accounting consequence of an external or internal event. Entries are appended,
    /// never updated — a mistake is corrected by posting an <see cref="LedgerEntryKind.Adjustment"/>
    /// that references the original, so the audit trail survives every correction.
    /// </summary>
    public sealed class LedgerEntry
    {
        public required string Id { get; init; }
        public required DateTime Ts { get; init; }
        public required string AccountId { get; init; }
        public required VenueId Venue { get; init; }
        public required TradingEnvironment Environment { get; init; }
        public string? InstrumentId { get; init; }

        public required LedgerEntryKind Kind { get; init; }
        /// <summary>The asset the amount is denominated in (cash currency or crypto ticker).</summary>
        public required string Asset { get; init; }
        /// <summary>Signed value in <see cref="Asset"/> — the debit/credit.</summary>
        public required decimal Amount { get; init; }
        /// <summary>Signed quantity change for inventory/exposure entries.</summary>
        public decimal Quantity { get; init; }
        /// <summary>For reconciliation adoptions and alignments: the position quantity the entry left
        /// the book at (the venue's quantity), so a replay lands on the same figure.</summary>
        public decimal? ResultingQuantity { get; init; }
        public decimal? Price { get; init; }

        public CostKind CostKind { get; init; } = CostKind.None;
        public CostQuality CostQuality { get; init; } = CostQuality.Observed;

        /// <summary>What produced this entry: <c>order</c>, <c>fill</c>, <c>activity</c>, <c>reconciliation</c>.</summary>
        public required string SourceType { get; init; }
        public string? SourceId { get; init; }
        public EntryOrigin Origin { get; init; } = EntryOrigin.Platform;
        public ReconciliationState ReconciliationState { get; set; } = ReconciliationState.Unreconciled;
        public string? StrategyId { get; init; }
        /// <summary>For adjustments: the entry being corrected.</summary>
        public string? CorrectsEntryId { get; init; }
        public string? Note { get; init; }

        public static LedgerEntry Cash(string accountId, VenueId venue, TradingEnvironment env, string currency,
            decimal amount, string sourceType, string? sourceId, DateTime ts, EntryOrigin origin = EntryOrigin.Platform,
            string? strategyId = null) => new()
            {
                Id = Guid.NewGuid().ToString("N"),
                Ts = ts,
                AccountId = accountId,
                Venue = venue,
                Environment = env,
                Kind = LedgerEntryKind.Cash,
                Asset = currency,
                Amount = amount,
                SourceType = sourceType,
                SourceId = sourceId,
                Origin = origin,
                StrategyId = strategyId
            };
    }

    /// <summary>A valuation of a native amount into the reporting currency. Native values are never
    /// overwritten — the conversion is recorded alongside them with its rate and source.</summary>
    public sealed class Valuation
    {
        public required string Asset { get; init; }
        public required decimal NativeAmount { get; init; }
        public required decimal Rate { get; init; }
        public required string ReportingCurrency { get; init; }
        public required decimal ReportingAmount { get; init; }
        public required string Source { get; init; }
        public required DateTime AsOfUtc { get; init; }
    }

    /// <summary>A position as the platform believes it to be, with the venue's own view attached so a
    /// disagreement is visible rather than averaged away.</summary>
    public sealed class FirmPosition
    {
        public required string InstrumentId { get; init; }
        public required VenueId Venue { get; init; }
        public required TradingEnvironment Environment { get; init; }
        public required string AccountId { get; init; }
        public required ExposureKind Exposure { get; init; }
        public decimal Quantity { get; set; }
        public decimal AveragePrice { get; set; }
        public decimal? MarkPrice { get; set; }
        /// <summary>True while the mark is only the price of the last entry replayed at a start, which can
        /// be months old, and no price has been read since.</summary>
        internal bool MarkReplayed { get; set; }
        public decimal RealizedPnL { get; set; }
        public decimal Fees { get; set; }
        public string? StrategyId { get; set; }
        public DateTime? OpenedUtc { get; set; }

        /// <summary>Broker-reported quantity at the last reconciliation, when known.</summary>
        public decimal? VenueQuantity { get; set; }

        public decimal Notional => Math.Abs(Quantity) * (MarkPrice ?? AveragePrice);
        public decimal SignedNotional => Quantity * (MarkPrice ?? AveragePrice);
        public decimal UnrealizedPnL => MarkPrice is > 0m ? (MarkPrice.Value - AveragePrice) * Quantity : 0m;
        /// <summary>Signed quantity an order may close. See <see cref="ClosableOf"/>.</summary>
        internal decimal Closable => ClosableOf(Quantity, VenueQuantity);

        /// <summary>The smaller of the book's and the venue's quantity, and nothing when they are on opposite
        /// sides, so that a disagreement never lets a close open the other way.</summary>
        internal static decimal ClosableOf(decimal book, decimal? atVenue)
            => atVenue is not { } venue ? book
             : Math.Sign(venue) != Math.Sign(book) ? 0m
             : Math.Sign(book) * Math.Min(Math.Abs(book), Math.Abs(venue));

        public bool Disagrees => VenueQuantity.HasValue && Math.Abs(VenueQuantity.Value - Quantity) > 0.00000001m;
    }

    /// <summary>One position from the moment it left flat until it went flat again, or turned over.</summary>
    public sealed class FinishedTrade
    {
        /// <summary>The platform's fills that opened or added to it. Units adopted from the venue are not here.</summary>
        public List<(string OrderId, decimal Quantity, decimal Price)> Entries { get; } = new();
        /// <summary>The platform's orders that closed any of it.</summary>
        public HashSet<string> ExitOrderIds { get; } = new(StringComparer.Ordinal);
        public DateTime ClosedUtc { get; private set; }
        /// <summary>True when the platform's own fill took it flat, false when the venue's quantity did.</summary>
        public bool ClosedByPlatform { get; private set; }
        /// <summary>Average price it was closed at; null when part of it was closed at an unknown price.</summary>
        public decimal? ExitPrice => exitUnpriced || exitQuantity == 0m ? null : exitNotional / exitQuantity;
        public bool Long { get; private set; }

        /// <summary>Signed quantity still open.</summary>
        internal decimal Quantity { get; private set; }
        private decimal exitQuantity, exitNotional;
        private bool exitUnpriced;

        internal void Open(LedgerEntry e, decimal signedQuantity, bool fill)
        {
            Quantity += signedQuantity;
            Long = Quantity > 0m;
            if (fill && e.SourceId != null) Entries.Add((e.SourceId, Math.Abs(signedQuantity), e.Price ?? 0m));
        }

        internal void Close(LedgerEntry e, decimal quantity, bool fill)
        {
            Quantity -= Math.Sign(Quantity) * quantity;
            exitQuantity += quantity;
            if (e.Price is > 0m) exitNotional += quantity * e.Price.Value;
            else exitUnpriced = true;
            if (fill && e.SourceId != null) ExitOrderIds.Add(e.SourceId);
            ClosedByPlatform = fill;
            ClosedUtc = e.Ts;
        }
    }

    // ── reconciliation ────────────────────────────────────────────────────────────

    public enum BreakKind { Position = 0, Order = 1, Balance = 2, Fill = 3 }

    /// <summary>Why internal and broker state differ. Classifying a difference is what turns "the
    /// numbers don't match" into an actionable item.</summary>
    public enum BreakClassification
    {
        /// <summary>A real event we simply have not booked yet — expected to clear on its own.</summary>
        Timing = 0,
        /// <summary>The venue reports something we have no record of receiving.</summary>
        MissingEvent = 1,
        /// <summary>Symbol or account mapping is wrong on our side.</summary>
        MappingError = 2,
        /// <summary>Someone traded this account outside the platform.</summary>
        ExternalManualActivity = 3,
        /// <summary>None of the above — needs a human.</summary>
        Unexplained = 4
    }

    public sealed class ReconciliationBreak
    {
        public required string Id { get; init; }
        public required string RunId { get; init; }
        public required VenueId Venue { get; init; }
        public required TradingEnvironment Environment { get; init; }
        public required BreakKind Kind { get; init; }
        public required BreakClassification Classification { get; set; }
        /// <summary>What the break is about — an instrument id, an order id, or an asset ticker.</summary>
        public required string Subject { get; init; }
        public decimal? InternalValue { get; init; }
        public decimal? VenueValue { get; init; }
        public required string Detail { get; init; }
        public DateTime DetectedUtc { get; init; } = DateTime.UtcNow;
        public DateTime? ResolvedUtc { get; set; }
        public string? Resolution { get; set; }

        public bool Open => ResolvedUtc == null;
        /// <summary>Timing differences are expected to clear; anything else blocks new automated
        /// exposure until it is resolved.</summary>
        public bool Material => Open && Classification != BreakClassification.Timing;
        /// <summary>Whether it holds live engine sessions back too. An order break never does: it is either an order
        /// Klives placed himself, which can rest for months, or a firm order of unknown outcome, which counts
        /// as that.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public bool HoldsSessions => Material && Kind != BreakKind.Order && Risk.EmergencyControls.IsSessionVenue(Venue, Environment);
    }

    public sealed class ReconciliationRun
    {
        public required string Id { get; init; }
        public required VenueId Venue { get; init; }
        public required TradingEnvironment Environment { get; init; }
        /// <summary>startup | reconnect | ambiguous_order | fill | scheduled | manual</summary>
        public required string Trigger { get; init; }
        public DateTime StartedUtc { get; init; } = DateTime.UtcNow;
        public DateTime? FinishedUtc { get; set; }
        public List<ReconciliationBreak> Breaks { get; init; } = new();
        public int Checked { get; set; }
        public string? Error { get; set; }
        /// <summary>Holdings the broker reported that the platform had never seen, and has now taken
        /// onto its own book. These are assets, not problems.</summary>
        public int Adopted { get; set; }
        /// <summary>Sub-threshold exchange dust left alone rather than tracked.</summary>
        public int DustIgnored { get; set; }
        /// <summary>Re-detections of a condition that already has an open break.</summary>
        public int SuppressedDuplicates { get; set; }
        /// <summary>Re-detected conditions whose open break is material: still unresolved, so still
        /// counted, although no new row is written for them.</summary>
        public int CarriedMaterialBreaks { get; set; }
        /// <summary>Positions brought into line with the venue because the difference came from
        /// outside the firm layer: an adopted holding moving, or a live engine session trading.</summary>
        public int Aligned { get; set; }
        /// <summary>Open breaks closed because the condition they described has gone away.</summary>
        public int AutoResolved { get; set; }

        /// <summary>
        /// Which kinds of check actually completed. Only these may retire an existing break: a venue
        /// that failed to answer must never have its breaks cleared on the strength of not looking.
        /// </summary>
        public HashSet<BreakKind> CheckedKinds { get; init; } = new();

        /// <summary>Every order the venue had working, read before its positions: one that is not here had
        /// filled or gone by then. Filled only when <see cref="CheckedKinds"/> has Order.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public List<VenueOrderSnapshot> Working { get; } = new();
        /// <summary>Those of <see cref="Working"/> that live engine sessions placed.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public List<VenueOrderSnapshot> EngineWorking { get; } = new();
        /// <summary>What the venue holds beyond a book quantity this run left as it was, by instrument, at
        /// the current price in the instrument's quote currency.</summary>
        [Newtonsoft.Json.JsonIgnore]
        public Dictionary<string, decimal> UnbookedValue { get; } = new(StringComparer.OrdinalIgnoreCase);

        public int MaterialBreaks => Breaks.Count(b => b.Material) + CarriedMaterialBreaks;
    }
}
