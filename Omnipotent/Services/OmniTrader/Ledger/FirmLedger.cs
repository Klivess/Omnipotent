using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.OrderFlow;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Venues;
using System.Collections.Concurrent;

namespace Omnipotent.Services.OmniTrader.Ledger
{
    /// <summary>
    /// The firm's internal book: balances, inventory, positions, costs and realized P&amp;L, built by
    /// appending immutable entries. It does not replace broker reconciliation — broker-reported orders
    /// and fills determine external reality, and this ledger provides attribution, history and the
    /// thing reconciliation compares against.
    ///
    /// Positions are kept per (account, instrument) with the exposure kind carried through, so CFD
    /// notional is never summed into owned spot inventory.
    /// </summary>
    public sealed class FirmLedger
    {
        private readonly LedgerRepository repo;
        private readonly ReconciliationRepository reconRepo;
        private readonly InstrumentMaster instruments;
        private readonly ConcurrentDictionary<string, FirmPosition> positions = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, decimal> cash = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, bool> tradedPositions = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, bool> addedPositions = new(StringComparer.OrdinalIgnoreCase);
        private readonly object bookLock = new();
        private long tradesFinished;

        public FirmLedger(LedgerRepository repo, ReconciliationRepository reconRepo, InstrumentMaster instruments)
        {
            this.repo = repo;
            this.reconRepo = reconRepo;
            this.instruments = instruments;
        }

        private static string PositionKey(string accountId, string instrumentId) => $"{accountId}|{instrumentId}";

        /// <summary>
        /// The account a venue's positions are held under. Each venue and environment is one real account
        /// (the registry holds one adapter for it), but orders have named it in several ways: "kraken" from
        /// the ticket and the emergency reduce, "paper" from the API default, "kraken-live" from everything
        /// else. Keyed by those names, one holding split into several, and closing it left an opposite
        /// phantom position. Entries keep the name they were booked with; positions always use this one.
        /// </summary>
        public static string AccountFor(VenueId venue, TradingEnvironment environment) => $"{venue}-{environment}".ToLowerInvariant();

        private static string CashKey(string accountId, string currency) => $"{accountId}|{currency}";

        public IReadOnlyList<FirmPosition> Positions => positions.Values.Where(p => p.Quantity != 0m).ToList();
        public IReadOnlyDictionary<string, decimal> CashBalances => cash;

        public FirmPosition? GetPosition(string accountId, string instrumentId)
            => positions.TryGetValue(PositionKey(accountId, instrumentId), out var p) ? p : null;

        /// <summary>Whether the platform itself has booked a fill on the current holding, that is since the
        /// position was last flat. A holding that is only adopted follows the venue; one the firm traded is
        /// held to its own record.</summary>
        public bool HasPlatformFills(string accountId, string instrumentId)
            => tradedPositions.ContainsKey(PositionKey(accountId, instrumentId));

        /// <summary>Whether one of those fills opened the holding, added to it or turned it over. One that only sold
        /// part of what was adopted did not put anything there.</summary>
        public bool HasPlatformAdditions(string accountId, string instrumentId)
            => addedPositions.ContainsKey(PositionKey(accountId, instrumentId));

        /// <summary>Moves each time a position the platform traded goes flat or turns over, so the journal
        /// knows when <see cref="FinishedTradesAsync"/> has something new.</summary>
        public long TradesFinished => Interlocked.Read(ref tradesFinished);

        /// <summary>Rebuild the in-memory book from the durable entry log. Called at startup, so a
        /// restart never invents or loses a position. The whole log is replayed, cash and positions
        /// alike, in the order it was booked.</summary>
        public async Task RehydrateAsync(CancellationToken ct = default)
        {
            var entries = new List<LedgerEntry>();
            await repo.ForEachChronologicalAsync(entries.Add, ct: ct);
            lock (bookLock)
            {
                positions.Clear();
                cash.Clear();
                tradedPositions.Clear();
                addedPositions.Clear();
                foreach (var e in entries) ReplayEntry(e);
                foreach (var p in positions.Values) p.MarkReplayed = true;
            }
        }

        /// <summary>
        /// Book an increment of a fill. Called only from reconciliation with the *newly* filled
        /// quantity, so replaying a reconciliation pass cannot double-count.
        /// </summary>
        public async Task BookFillAsync(FirmOrder order, decimal quantity, decimal price, decimal fee, CancellationToken ct = default)
        {
            if (quantity <= 0m) return;

            var instrument = instruments.Get(order.InstrumentId);
            var exposure = instrument?.Exposure
                ?? (order.Venue == VenueId.IG ? ExposureKind.Derivative : ExposureKind.Inventory);
            string quoteCurrency = instrument?.QuoteCurrency ?? "USD";
            string baseAsset = instrument?.BaseAsset ?? order.InstrumentId;
            decimal signed = order.Side == OrderSide.Buy ? quantity : -quantity;
            decimal notional = quantity * price;
            var ts = DateTime.UtcNow;

            var entries = new List<LedgerEntry>();

            // 1. Cash moves against the trade (spot buys spend cash; CFD deals post margin, which is
            //    tracked as the venue's own available-funds figure rather than as cash leaving).
            if (exposure == ExposureKind.Inventory)
            {
                entries.Add(new LedgerEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Ts = ts,
                    AccountId = order.AccountId,
                    Venue = order.Venue,
                    Environment = order.Environment,
                    InstrumentId = order.InstrumentId,
                    Kind = LedgerEntryKind.Cash,
                    Asset = quoteCurrency,
                    Amount = order.Side == OrderSide.Buy ? -notional : notional,
                    Price = price,
                    SourceType = "fill",
                    SourceId = order.Id,
                    StrategyId = order.StrategyId
                });
            }

            // 2. Quantity change — inventory for spot, exposure for derivatives.
            entries.Add(new LedgerEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                Ts = ts,
                AccountId = order.AccountId,
                Venue = order.Venue,
                Environment = order.Environment,
                InstrumentId = order.InstrumentId,
                Kind = exposure == ExposureKind.Inventory ? LedgerEntryKind.Inventory : LedgerEntryKind.Exposure,
                Asset = baseAsset,
                Amount = signed * price,
                Quantity = signed,
                Price = price,
                SourceType = "fill",
                SourceId = order.Id,
                StrategyId = order.StrategyId
            });

            // 3. The explicit cost of trading, with its provenance recorded.
            if (fee != 0m)
            {
                entries.Add(new LedgerEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Ts = ts,
                    AccountId = order.AccountId,
                    Venue = order.Venue,
                    Environment = order.Environment,
                    InstrumentId = order.InstrumentId,
                    Kind = LedgerEntryKind.Cost,
                    Asset = string.IsNullOrWhiteSpace(order.FeeCurrency) ? quoteCurrency : order.FeeCurrency,
                    Amount = -Math.Abs(fee),
                    // Exchange venues charge a maker/taker fee; brokers charge commission. Deriving
                    // it from the exposure kind keeps this right for every venue rather than for
                    // the two that happened to exist when it was written.
                    CostKind = exposure == ExposureKind.Derivative || order.Venue == VenueId.Trading212
                        ? CostKind.Commission : CostKind.MakerTakerFee,
                    CostQuality = order.Venue == VenueId.Internal ? CostQuality.Estimated : CostQuality.Observed,
                    SourceType = "fill",
                    SourceId = order.Id,
                    StrategyId = order.StrategyId
                });
            }

            // 4. Realized P&L on whatever portion of the fill closed against the existing position.
            decimal realized = ComputeRealized(AccountFor(order.Venue, order.Environment), order.InstrumentId, signed, price);
            if (realized != 0m)
            {
                entries.Add(new LedgerEntry
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Ts = ts,
                    AccountId = order.AccountId,
                    Venue = order.Venue,
                    Environment = order.Environment,
                    InstrumentId = order.InstrumentId,
                    Kind = LedgerEntryKind.RealizedPnL,
                    Asset = quoteCurrency,
                    Amount = realized,
                    Price = price,
                    SourceType = "fill",
                    SourceId = order.Id,
                    StrategyId = order.StrategyId
                });
            }

            lock (bookLock)
            {
                foreach (var e in entries) ApplyToBook(e);
                ApplyTrade(order.Venue, order.Environment, order.InstrumentId, order.StrategyId,
                    signed, price, fee, exposure, ts);
            }
            await repo.AppendAsync(entries, ct);
        }

        /// <summary>
        /// Adopt a holding the broker reports that the platform never traded.
        ///
        /// This is the normal case for an account that existed before OmniTrader did, or that its
        /// owner tops up by hand: it is not a discrepancy to be explained, it is an asset the firm
        /// owns and the book has simply never been told about. The broker's quantity is taken as
        /// truth, the entry is marked <see cref="EntryOrigin.ExternalManual"/> so it can never be
        /// mistaken for a platform decision, and the cost basis is recorded as the current mark
        /// because the real one is unknowable from here — which keeps unrealized P&amp;L at zero
        /// rather than inventing a profit the firm never made. Units added to a holding that already has
        /// a basis are averaged in at the mark for the same reason.
        ///
        /// Returns true when the book changed.
        /// </summary>
        public async Task<bool> AdoptExternalHoldingAsync(VenueId venue, TradingEnvironment environment,
            string instrumentId, ExposureKind exposure, decimal venueQuantity, decimal? markPrice, CancellationToken ct = default,
            string? note = null)
        {
            string accountId = AccountFor(venue, environment);
            decimal existing = GetPosition(accountId, instrumentId)?.Quantity ?? 0m;
            decimal delta = venueQuantity - existing;
            if (Math.Abs(delta) < 0.00000001m) return false;

            var instrument = instruments.Get(instrumentId);
            decimal price = markPrice ?? 0m;

            var entry = new LedgerEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                Ts = DateTime.UtcNow,
                AccountId = accountId,
                Venue = venue,
                Environment = environment,
                InstrumentId = instrumentId,
                Kind = exposure == ExposureKind.Inventory ? LedgerEntryKind.Inventory : LedgerEntryKind.Exposure,
                Asset = instrument?.BaseAsset ?? instrumentId,
                Amount = delta * price,
                Quantity = delta,
                ResultingQuantity = venueQuantity,
                Price = price > 0m ? price : null,
                SourceType = "reconciliation",
                Origin = EntryOrigin.ExternalManual,
                ReconciliationState = ReconciliationState.Matched,
                Note = note ?? (existing == 0m
                    ? $"Adopted {venueQuantity} {instrumentId} already held at {venue}. Cost basis unknown; marked at {price}."
                    : $"Aligned {instrumentId} to the {venue} quantity ({existing} → {venueQuantity}) from an external change.")
            };

            lock (bookLock)
            {
                ApplyToBook(entry);
                var position = ApplyAlignment(venue, environment, instrumentId, exposure, venueQuantity, price, entry.Ts);
                position.VenueQuantity = venueQuantity;
            }

            await repo.AppendAsync(new[] { entry }, ct);
            return true;
        }

        /// <summary>Import broker-originated activity we did not initiate. It lands in the ledger with
        /// its origin permanently marked so it can never be mistaken for a platform decision.</summary>
        public async Task ImportExternalActivityAsync(string accountId, VenueId venue, TradingEnvironment environment,
            DateTime ts, string asset, decimal amount, string description, CancellationToken ct = default)
        {
            var entry = new LedgerEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                Ts = ts,
                AccountId = accountId,
                Venue = venue,
                Environment = environment,
                Kind = LedgerEntryKind.Cash,
                Asset = asset,
                Amount = amount,
                SourceType = "activity",
                Origin = EntryOrigin.ExternalManual,
                Note = description
            };
            lock (bookLock) ApplyToBook(entry);
            await repo.AppendAsync(new[] { entry }, ct);
        }

        /// <summary>Post a correction. The original entry is never touched; the adjustment references
        /// it, so the audit trail shows both what we believed and what we corrected it to.</summary>
        public async Task PostAdjustmentAsync(LedgerEntry original, decimal correctedAmount, string reason,
            CancellationToken ct = default)
        {
            var adjustment = new LedgerEntry
            {
                Id = Guid.NewGuid().ToString("N"),
                Ts = DateTime.UtcNow,
                AccountId = original.AccountId,
                Venue = original.Venue,
                Environment = original.Environment,
                InstrumentId = original.InstrumentId,
                Kind = LedgerEntryKind.Adjustment,
                Asset = original.Asset,
                Amount = correctedAmount - original.Amount,
                SourceType = "reconciliation",
                SourceId = original.Id,
                Origin = EntryOrigin.Correction,
                CorrectsEntryId = original.Id,
                Note = reason
            };
            lock (bookLock) ApplyToBook(adjustment);
            await repo.AppendAsync(new[] { adjustment }, ct);
        }

        public Task<(decimal Realized, decimal Costs)> PnLSinceAsync(DateTime sinceUtc, string? strategyId = null, CancellationToken ct = default)
            => repo.SumSinceAsync(sinceUtc, strategyId, null, ct);

        public Task<Dictionary<string, decimal>> DailyPnLByStrategyAsync(CancellationToken ct = default)
            => repo.DailyPnLByStrategyAsync(DateTime.UtcNow.Date, ct);

        public async Task<int> CountMaterialBreaksAsync(CancellationToken ct = default)
            => (await ListMaterialBreaksAsync(ct)).Count;

        public async Task<List<ReconciliationBreak>> ListMaterialBreaksAsync(CancellationToken ct = default)
            => (await reconRepo.ListOpenBreaksAsync(ct)).Where(b => b.Material).ToList();

        /// <summary>Apply the latest marks so unrealized P&amp;L and exposure are current.</summary>
        public void ApplyMarks(IReadOnlyDictionary<string, decimal> marksByInstrument)
        {
            foreach (var p in positions.Values)
                if (marksByInstrument.TryGetValue(p.InstrumentId, out var mark) && mark > 0m)
                {
                    p.MarkPrice = mark;
                    p.MarkReplayed = false;
                }
        }

        // ── internals ─────────────────────────────────────────────────────────────

        private void ApplyToBook(LedgerEntry e)
        {
            switch (e.Kind)
            {
                case LedgerEntryKind.Cash:
                case LedgerEntryKind.Cost:
                case LedgerEntryKind.RealizedPnL:
                case LedgerEntryKind.Adjustment:
                    string key = CashKey(e.AccountId, e.Asset);
                    // Realized P&L is an accounting attribution of cash that already moved on the
                    // trade legs — counting it again would double the balance.
                    if (e.Kind != LedgerEntryKind.RealizedPnL)
                        cash[key] = cash.TryGetValue(key, out var c) ? c + e.Amount : e.Amount;
                    break;
            }
        }

        private decimal ComputeRealized(string accountId, string instrumentId, decimal signedQty, decimal price)
        {
            var position = GetPosition(accountId, instrumentId);
            if (position == null || position.Quantity == 0m) return 0m;
            if (Math.Sign(signedQty) == Math.Sign(position.Quantity)) return 0m;

            decimal closeQty = Math.Min(Math.Abs(signedQty), Math.Abs(position.Quantity));
            decimal direction = Math.Sign(position.Quantity);
            return closeQty * (price - position.AveragePrice) * direction;
        }

        /// <summary>Replay one durable entry into the book: cash through <see cref="ApplyToBook"/>, and
        /// quantity through the same position logic that booked it live.</summary>
        private void ReplayEntry(LedgerEntry e)
        {
            ApplyToBook(e);
            if (string.IsNullOrWhiteSpace(e.InstrumentId)) return;
            string instrumentId = e.InstrumentId!;
            string accountId = AccountFor(e.Venue, e.Environment);

            if (e.Kind is LedgerEntryKind.Inventory or LedgerEntryKind.Exposure)
            {
                var exposure = e.Kind == LedgerEntryKind.Inventory
                    ? ExposureKind.Inventory
                    : instruments.Get(instrumentId)?.Exposure is { } known && known != ExposureKind.Inventory
                        ? known : ExposureKind.Derivative;
                decimal price = e.Price ?? 0m;

                if (e.SourceType == "fill")
                {
                    ApplyTrade(e.Venue, e.Environment, instrumentId, e.StrategyId,
                        e.Quantity, price, 0m, exposure, e.Ts);
                    return;
                }

                decimal target = AlignedQuantity(e, GetPosition(accountId, instrumentId)?.Quantity ?? 0m);
                ApplyAlignment(e.Venue, e.Environment, instrumentId, exposure, target, price, e.Ts);
                return;
            }

            if (e.Kind == LedgerEntryKind.Cost && e.SourceType == "fill"
                && positions.TryGetValue(PositionKey(accountId, instrumentId), out var held))
                held.Fees += Math.Abs(e.Amount);
        }

        /// <summary>
        /// The quantity an alignment entry leaves. Adoptions written before entries carried their resulting
        /// quantity were all taken against an empty book (rehydration used to drop every position), so each
        /// one states the venue's whole holding at that moment rather than a change to the true book.
        /// </summary>
        private static decimal AlignedQuantity(LedgerEntry e, decimal existing)
            => e.ResultingQuantity
                ?? (e.SourceType == "reconciliation" && (e.Note?.StartsWith("Adopted ", StringComparison.Ordinal) ?? false)
                    ? e.Quantity
                    : existing + e.Quantity);

        /// <summary>Every position the platform opened that has since gone flat (or turned over), read from
        /// the entry log so that none is missed across a restart.</summary>
        public async Task<List<FinishedTrade>> FinishedTradesAsync(CancellationToken ct = default)
        {
            var open = new Dictionary<string, FinishedTrade>(StringComparer.OrdinalIgnoreCase);
            var finished = new List<FinishedTrade>();
            await repo.ForEachChronologicalAsync(e =>
            {
                if (e.Kind is not (LedgerEntryKind.Inventory or LedgerEntryKind.Exposure) || string.IsNullOrWhiteSpace(e.InstrumentId)) return;
                string key = PositionKey(AccountFor(e.Venue, e.Environment), e.InstrumentId!);
                bool fill = e.SourceType == "fill";
                if (!open.TryGetValue(key, out var trade)) open[key] = trade = new FinishedTrade();

                decimal change = fill ? e.Quantity : AlignedQuantity(e, trade.Quantity) - trade.Quantity;
                if (change == 0m) return;
                decimal closing = trade.Quantity != 0m && Math.Sign(change) != Math.Sign(trade.Quantity)
                    ? Math.Min(Math.Abs(change), Math.Abs(trade.Quantity)) : 0m;
                if (closing > 0m)
                {
                    trade.Close(e, closing, fill);
                    if (trade.Quantity == 0m)
                    {
                        if (trade.Entries.Count > 0) finished.Add(trade);
                        open[key] = trade = new FinishedTrade();
                    }
                }
                decimal opening = Math.Abs(change) - closing;
                if (opening > 0m) trade.Open(e, Math.Sign(change) * opening, fill);
            }, ct: ct);
            return finished;
        }

        /// <summary>Set a position to the venue's quantity. The mark is the only defensible cost for units
        /// the firm did not buy, so a holding that starts from nothing (or turns over to the other side) is
        /// based on it, units added to a holding are averaged in at it, and a smaller holding keeps its
        /// basis.</summary>
        private FirmPosition ApplyAlignment(VenueId venue, TradingEnvironment environment,
            string instrumentId, ExposureKind exposure, decimal quantity, decimal price, DateTime ts)
        {
            string accountId = AccountFor(venue, environment);
            string key = PositionKey(accountId, instrumentId);
            var position = positions.GetOrAdd(key, _ => new FirmPosition
            {
                InstrumentId = instrumentId,
                Venue = venue,
                Environment = environment,
                AccountId = accountId,
                Exposure = exposure,
                OpenedUtc = ts
            });
            decimal existing = position.Quantity;
            position.Quantity = quantity;
            if (quantity == 0m)
            {
                position.OpenedUtc = null;
                addedPositions.TryRemove(key, out _);
                if (tradedPositions.TryRemove(key, out _)) Interlocked.Increment(ref tradesFinished);
            }
            else
            {
                bool fresh = Math.Sign(existing) != Math.Sign(quantity);
                if (fresh) position.OpenedUtc = ts;
                if (price > 0m)
                {
                    // An average of 0 is a holding adopted when it could not be priced: no basis to blend.
                    if (fresh || position.AveragePrice <= 0m)
                        position.AveragePrice = price;
                    else if (Math.Abs(quantity) > Math.Abs(existing))
                        position.AveragePrice = (Math.Abs(existing) * position.AveragePrice
                            + Math.Abs(quantity - existing) * price) / Math.Abs(quantity);
                }
            }
            if (price > 0m)
            {
                position.MarkPrice = price;
                position.MarkReplayed = false;
            }
            return position;
        }

        private void ApplyTrade(VenueId venue, TradingEnvironment environment, string instrumentId,
            string? strategyId, decimal signedQty, decimal price, decimal fee, ExposureKind exposure, DateTime ts)
        {
            string accountId = AccountFor(venue, environment);
            string key = PositionKey(accountId, instrumentId);
            tradedPositions[key] = true;
            var position = positions.GetOrAdd(key, _ => new FirmPosition
            {
                InstrumentId = instrumentId,
                Venue = venue,
                Environment = environment,
                AccountId = accountId,
                Exposure = exposure,
                StrategyId = strategyId,
                OpenedUtc = ts
            });

            decimal existing = position.Quantity;
            if (existing == 0m || Math.Sign(signedQty) == Math.Sign(existing) || Math.Abs(signedQty) > Math.Abs(existing))
                addedPositions[key] = true;
            position.Fees += Math.Abs(fee);
            position.MarkPrice = price;
            position.MarkReplayed = false;

            if (existing == 0m)
            {
                position.Quantity = signedQty;
                position.AveragePrice = price;
                position.OpenedUtc = ts;
                position.StrategyId ??= strategyId;
                return;
            }

            if (Math.Sign(signedQty) == Math.Sign(existing))
            {
                decimal totalCost = position.AveragePrice * Math.Abs(existing) + price * Math.Abs(signedQty);
                position.Quantity = existing + signedQty;
                position.AveragePrice = totalCost / Math.Abs(position.Quantity);
                return;
            }

            decimal closeQty = Math.Min(Math.Abs(signedQty), Math.Abs(existing));
            position.RealizedPnL += closeQty * (price - position.AveragePrice) * Math.Sign(existing);
            decimal next = existing + signedQty;
            if (next == 0m)
            {
                position.Quantity = 0m;
                position.OpenedUtc = null;
                addedPositions.TryRemove(key, out _);
                if (tradedPositions.TryRemove(key, out _)) Interlocked.Increment(ref tradesFinished);
                return;
            }
            if (Math.Sign(next) != Math.Sign(existing))
            {
                Interlocked.Increment(ref tradesFinished);
                // Flipped through flat — the remainder is a fresh position at this price.
                position.AveragePrice = price;
                position.OpenedUtc = ts;
            }
            position.Quantity = next;
        }
    }
}
