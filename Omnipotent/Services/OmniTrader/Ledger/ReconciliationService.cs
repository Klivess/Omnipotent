using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Ops;
using Omnipotent.Services.OmniTrader.OrderFlow;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;

namespace Omnipotent.Services.OmniTrader.Ledger
{
    /// <summary>
    /// Compares internal state against broker truth and classifies every difference. It runs at
    /// startup, after reconnects, after ambiguous order outcomes, after fills, and on a schedule.
    ///
    /// It never silently "fixes" the ledger to match the broker: a difference becomes a classified
    /// break, corrections are posted as new entries, and material breaks block new automated exposure
    /// until a human clears them. Clearing a position break takes the venue's quantity onto the book
    /// with such an entry; otherwise the next sweep would find the same difference again.
    /// </summary>
    public sealed class ReconciliationService
    {
        private readonly VenueRegistry venues;
        private readonly InstrumentMaster instruments;
        private readonly FirmLedger ledger;
        private readonly FirmOrderRepository orderRepo;
        private readonly ReconciliationRepository repo;
        private readonly AccountRepository accountRepo;
        private readonly OrderService orders;
        private readonly AlertService alerts;
        private readonly EmergencyControls emergency;
        private readonly Action<string>? log;

        public DateTime? LastRunUtc { get; private set; }
        public ReconciliationRun? LastRun { get; private set; }

        /// <summary>The strategy engine's live sessions, which trade the same accounts from their own
        /// order book. Null when no engine runs alongside the firm layer.</summary>
        public IEngineActivity? Engine { get; set; }

        /// <summary>How far back an engine session's orders on an instrument explain a change in the
        /// venue's holding of it (a close leg can rest for days before it fills).</summary>
        public static readonly TimeSpan EngineAttributionWindow = TimeSpan.FromDays(30);

        /// <summary>How long after a fill or submission a difference is put down to timing.</summary>
        private static readonly TimeSpan TimingWindow = TimeSpan.FromMinutes(5);

        public ReconciliationService(
            VenueRegistry venues, InstrumentMaster instruments, FirmLedger ledger,
            FirmOrderRepository orderRepo, ReconciliationRepository repo, AccountRepository accountRepo,
            OrderService orders, AlertService alerts, EmergencyControls emergency, Action<string>? log = null)
        {
            this.venues = venues;
            this.instruments = instruments;
            this.ledger = ledger;
            this.orderRepo = orderRepo;
            this.repo = repo;
            this.accountRepo = accountRepo;
            this.orders = orders;
            this.alerts = alerts;
            this.emergency = emergency;
            this.log = log;
        }

        /// <summary>Reconcile every registered venue. Returns the runs, one per venue.</summary>
        public async Task<List<ReconciliationRun>> ReconcileAllAsync(string trigger, CancellationToken ct = default)
        {
            var runs = new List<ReconciliationRun>();
            foreach (var adapter in venues.All)
            {
                try { runs.Add(await ReconcileVenueAsync(adapter, trigger, ct)); }
                catch (Exception ex)
                {
                    log?.Invoke($"reconciliation of {adapter.Venue} failed: {ex.Message}");
                    await alerts.HighAsync("reconciliation", "Reconciliation failed",
                        $"Could not reconcile {adapter.Venue}/{adapter.Environment}: {ex.Message}",
                        dedupeKey: $"recon-fail:{adapter.Venue}:{adapter.Environment}", ct: ct);
                }
            }
            LastRunUtc = DateTime.UtcNow;
            return runs;
        }

        public async Task<ReconciliationRun> ReconcileVenueAsync(IVenueAdapter adapter, string trigger, CancellationToken ct = default)
        {
            var run = new ReconciliationRun
            {
                Id = Guid.NewGuid().ToString("N"),
                Venue = adapter.Venue,
                Environment = adapter.Environment,
                Trigger = trigger
            };

            // 1. Orders first — a fill we have not booked explains most position differences, so
            //    resolving orders before positions stops us raising breaks that are pure timing.
            await ReconcileOrdersAsync(adapter, run, ct);

            // 2. Positions / inventory.
            await ReconcilePositionsAsync(adapter, run, ct);

            // 3. Account balances.
            await ReconcileBalancesAsync(adapter, run, ct);

            // A break describes a *condition*, not an occurrence, and that cuts both ways.
            //
            // Re-detecting the same unresolved condition must not create a second row. And a
            // condition that has stopped being true must close *itself* — a break that survives the
            // thing it was describing is just a chore, and one left over from a rule the platform no
            // longer even applies is worse than that: it blocks automation forever and teaches the
            // operator that the whole screen is noise.
            var detected = run.Breaks.Select(BreakIdentity).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var openHere = (await repo.ListOpenBreaksAsync(ct))
                .Where(b => b.Venue == adapter.Venue && b.Environment == adapter.Environment)
                .ToList();

            // A difference first seen just after a fill is recorded as timing. If it is still there once
            // timing no longer explains it, it is a new, material finding and not a repeat of that row.
            foreach (var identity in run.Breaks.Where(b => b.Material).Select(BreakIdentity).ToList())
            {
                var same = openHere.Where(o => BreakIdentity(o).Equals(identity, StringComparison.OrdinalIgnoreCase)).ToList();
                if (same.Any(o => o.Material)) continue;
                foreach (var timing in same)
                {
                    await repo.ResolveBreakAsync(timing.Id, "no longer explained by timing (by reconciliation)", ct);
                    openHere.Remove(timing);
                }
            }

            int duplicates = run.Breaks.RemoveAll(b =>
                openHere.Any(o => BreakIdentity(o).Equals(BreakIdentity(b), StringComparison.OrdinalIgnoreCase)));
            run.SuppressedDuplicates = duplicates;
            // A re-detected condition writes no new row, but its open break is still there and still
            // material; dropping it from the count read as "all clear" and resolved the alert.
            run.CarriedMaterialBreaks = openHere.Count(o => o.Material && detected.Contains(BreakIdentity(o)));
            int freshMaterial = run.Breaks.Count(b => b.Material);
            bool holdsSessions = run.Breaks.Any(b => b.HoldsSessions) || openHere.Any(o => o.HoldsSessions && detected.Contains(BreakIdentity(o)));

            foreach (var stale in openHere.Where(b => ShouldRetire(b, run.CheckedKinds, detected)))
            {
                await CloseBreakAsync(stale.Id, "condition no longer present at the venue", "reconciliation", ct);
                run.AutoResolved++;
                log?.Invoke($"auto-resolved {stale.Kind} break on {stale.Subject}: no longer detected");
            }

            run.FinishedUtc = DateTime.UtcNow;
            await repo.SaveRunAsync(run, ct);
            LastRun = run;
            LastRunUtc = run.FinishedUtc;

            if (run.MaterialBreaks > 0)
            {
                await alerts.CriticalAsync("reconciliation", "Material reconciliation mismatch",
                    $"{run.MaterialBreaks} unexplained difference(s) between the internal ledger and {adapter.Venue}. "
                    + (holdsSessions ? "New automated exposure is blocked until they are resolved."
                        : "New firm orders are blocked until they are resolved. They do not hold live bots back."),
                    dedupeKey: $"recon-break:{adapter.Venue}:{adapter.Environment}",
                    recoveryHint: "Review the breaks on the Portfolio page and resolve or explain each one.",
                    ct: ct);
                // Safe mode trips on a newly found break. One already open tripped it when it was
                // found; if the operator has since cleared safe mode, that was their decision.
                if (freshMaterial > 0)
                    emergency.EnterSafeMode($"{run.MaterialBreaks} unresolved reconciliation break(s) at {adapter.Venue}",
                        "reconciliation", automatic: true, trigger: EmergencyControls.ReconciliationBreaks, holdsSessions: holdsSessions);
            }
            else
            {
                await alerts.ResolveByDedupeAsync($"recon-break:{adapter.Venue}:{adapter.Environment}", ct);
                await alerts.ResolveByDedupeAsync($"recon-fail:{adapter.Venue}:{adapter.Environment}", ct);
            }

            return run;
        }

        private async Task ReconcileOrdersAsync(IVenueAdapter adapter, ReconciliationRun run, CancellationToken ct)
        {
            var tracked = (await orderRepo.ListOpenAsync(ct))
                .Concat(await orderRepo.ListUnknownAsync(ct))
                .Where(o => o.Venue == adapter.Venue && o.Environment == adapter.Environment)
                .DistinctBy(o => o.Id)
                .ToList();

            foreach (var order in tracked)
            {
                var before = order.State;
                await orders.ReconcileOrderAsync(order, adapter, ct);
                run.Checked++;

                if (order.State == FirmOrderState.Unknown)
                {
                    run.Breaks.Add(new ReconciliationBreak
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        RunId = run.Id,
                        Venue = adapter.Venue,
                        Environment = adapter.Environment,
                        Kind = BreakKind.Order,
                        // We asked the venue and it could not tell us. That is not timing.
                        Classification = BreakClassification.Unexplained,
                        Subject = order.ClientReference,
                        Detail = $"Order {order.ClientReference} ({order.Side} {order.Quantity} {order.VenueSymbol}) "
                               + $"still has an unproven outcome. Last error: {order.Error ?? "none"}."
                    });
                }
                else if (before == FirmOrderState.Unknown)
                {
                    log?.Invoke($"reconciliation resolved {order.ClientReference}: {before} → {order.State}");
                }
            }

            // Working orders the venue knows about that we have no record of: someone placed them
            // outside the platform, or a submission we treated as failed actually landed.
            IReadOnlyList<VenueOrderSnapshot> working;
            try { working = await adapter.GetWorkingOrdersAsync(ct); }
            catch { return; }

            run.CheckedKinds.Add(BreakKind.Order);
            run.Working.AddRange(working);

            foreach (var snapshot in working)
            {
                if (string.IsNullOrWhiteSpace(snapshot.VenueOrderId)) continue;
                var known = await orderRepo.GetByVenueOrderIdAsync(snapshot.VenueOrderId, ct);
                if (known != null) continue;
                if (!string.IsNullOrWhiteSpace(snapshot.ClientReference)
                    && await orderRepo.GetByClientReferenceAsync(snapshot.ClientReference!, ct) != null) continue;
                // A close leg the venue spawned from an entry the firm placed.
                if (!string.IsNullOrWhiteSpace(snapshot.ParentVenueOrderId)
                    && await orderRepo.GetByVenueOrderIdAsync(snapshot.ParentVenueOrderId!, ct) != null) continue;
                // Live engine sessions keep their orders in their own table, not firm_orders.
                if (Engine != null && await Engine.OwnsOrderAsync(snapshot, ct))
                {
                    run.EngineWorking.Add(snapshot);
                    continue;
                }

                run.Breaks.Add(new ReconciliationBreak
                {
                    Id = Guid.NewGuid().ToString("N"),
                    RunId = run.Id,
                    Venue = adapter.Venue,
                    Environment = adapter.Environment,
                    Kind = BreakKind.Order,
                    Classification = BreakClassification.ExternalManualActivity,
                    Subject = snapshot.VenueOrderId,
                    VenueValue = snapshot.Quantity,
                    Detail = $"{adapter.Venue} reports a working order ({snapshot.Side} {snapshot.Quantity} "
                           + $"{snapshot.VenueSymbol}) that the platform did not place."
                });
            }
        }

        private async Task ReconcilePositionsAsync(IVenueAdapter adapter, ReconciliationRun run, CancellationToken ct)
        {
            // Taken before the venue is read: see CheckPendingOrdersAsync.
            var pendingBefore = await PendingFirmOrdersAsync(adapter, null, ct);

            Dictionary<string, decimal> venueByInstrument, venueMarks;
            try { (venueByInstrument, venueMarks) = await ReadVenuePositionsAsync(adapter, ct); }
            catch (Exception ex) { run.Error = ex.Message; return; }

            run.CheckedKinds.Add(BreakKind.Position);

            var internalPositions = ledger.Positions
                .Where(p => p.Venue == adapter.Venue && p.Environment == adapter.Environment)
                .ToList();

            foreach (var position in internalPositions)
            {
                run.Checked++;
                decimal venueQty = venueByInstrument.TryGetValue(position.InstrumentId, out var v) ? v : 0m;
                position.VenueQuantity = venueQty;
                decimal difference = position.Quantity - venueQty;
                if (Math.Abs(difference) <= Tolerance(position.Quantity)) continue;

                var classification = await ClassifyPositionBreakAsync(adapter, position.InstrumentId, ct);
                string? explanation = classification == BreakClassification.Timing
                    ? null : await ExternalExplanationAsync(adapter, position, ct);
                var pending = explanation == null
                    ? PendingOrders.Unproven : await CheckPendingOrdersAsync(adapter, position.InstrumentId, pendingBefore, ct);
                if (pending == PendingOrders.Settling) classification = BreakClassification.Timing;
                if (pending == PendingOrders.Accounted)
                {
                    decimal before = position.Quantity;
                    decimal? price = await MarkForAsync(adapter, position, venueMarks, ct);
                    await ledger.AdoptExternalHoldingAsync(adapter.Venue, adapter.Environment,
                        position.InstrumentId, position.Exposure, venueQty, price, ct,
                        note: $"Aligned {position.InstrumentId} to the {adapter.Venue} quantity ({before} → {venueQty}): {explanation}.");
                    run.Aligned++;
                    log?.Invoke($"aligned {position.InstrumentId} {before} → {venueQty} at {adapter.Venue}: {explanation}");
                    continue;
                }

                if (Math.Abs(venueQty) > Math.Abs(position.Quantity))
                    run.UnbookedValue[position.InstrumentId] = (Math.Abs(venueQty) - Math.Abs(position.Quantity))
                        * (await MarkForAsync(adapter, position, venueMarks, ct) ?? position.AveragePrice);
                run.Breaks.Add(new ReconciliationBreak
                {
                    Id = Guid.NewGuid().ToString("N"),
                    RunId = run.Id,
                    Venue = adapter.Venue,
                    Environment = adapter.Environment,
                    Kind = BreakKind.Position,
                    Classification = classification,
                    Subject = position.InstrumentId,
                    InternalValue = position.Quantity,
                    VenueValue = venueQty,
                    Detail = $"Internal position {position.Quantity} vs {adapter.Venue} {venueQty} "
                           + $"(difference {difference})."
                           + (pending == PendingOrders.Settling
                               ? $" Not aligned yet, a firm order on it is still being settled: {explanation}." : "")
                });
            }

            // Anything the venue holds that we do not track at all is *adopted*, not accused.
            //
            // An account that existed before this platform did — or that its owner tops up by hand —
            // is the normal case, not a discrepancy. Raising a break for every pre-existing coin
            // produced a screen full of red that said nothing except "you own things", and it
            // tripped safe mode for the crime of holding assets. What the platform actually needs to
            // know is that the holding exists, which is what adoption records.
            foreach (var (instrumentId, qty) in venueByInstrument)
            {
                if (qty == 0m) continue;
                if (internalPositions.Any(p => string.Equals(p.InstrumentId, instrumentId, StringComparison.OrdinalIgnoreCase))) continue;

                decimal mark = 0m;
                try { mark = await adapter.GetLatestPriceAsync(instruments.VenueSymbolFor(instrumentId, adapter.Venue), ct); }
                catch { /* an unpriceable holding is still a holding */ }

                // Exchange dust — a fraction of a coin worth less than a coffee — is left alone.
                // Tracking it costs an operator more attention than the position is worth.
                if (mark > 0m && Math.Abs(qty * mark) < DustThreshold)
                {
                    run.DustIgnored++;
                    continue;
                }

                var instrument = instruments.Get(instrumentId);
                bool changed = await ledger.AdoptExternalHoldingAsync(adapter.Venue, adapter.Environment,
                    instrumentId, instrument?.Exposure ?? ExposureKind.Inventory, qty, mark > 0m ? mark : null, ct);
                if (changed)
                {
                    run.Adopted++;
                    log?.Invoke($"adopted {qty} {instrumentId} already held at {adapter.Venue}");
                }
            }
        }

        /// <summary>The venue's holdings by canonical instrument, with the marks it reported for them.</summary>
        private async Task<(Dictionary<string, decimal> Quantities, Dictionary<string, decimal> Marks)> ReadVenuePositionsAsync(
            IVenueAdapter adapter, CancellationToken ct)
        {
            var quantities = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            var marks = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in await adapter.GetPositionsAsync(ct))
            {
                var instrument = instruments.Resolve(p.VenueSymbol, adapter.Venue);
                string id = instrument?.Id ?? p.VenueSymbol;
                quantities[id] = quantities.TryGetValue(id, out var q) ? q + p.Quantity : p.Quantity;
                if (p.MarkPrice is > 0m) marks[id] = p.MarkPrice.Value;
            }
            return (quantities, marks);
        }

        /// <summary>The price to align a position at: what the venue says now. The book's own mark is the
        /// last resort, because after a restart it is only the price of the last replayed entry.</summary>
        private async Task<decimal?> MarkForAsync(IVenueAdapter adapter, FirmPosition position,
            IReadOnlyDictionary<string, decimal> venueMarks, CancellationToken ct)
        {
            if (venueMarks.TryGetValue(position.InstrumentId, out var reported)) return reported;
            try
            {
                decimal latest = await adapter.GetLatestPriceAsync(instruments.VenueSymbolFor(position.InstrumentId, adapter.Venue), ct);
                if (latest > 0m) return latest;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log?.Invoke($"no {adapter.Venue} price for {position.InstrumentId}: {ex.Message}"); }
            return position.MarkPrice;
        }

        /// <summary>Holdings worth less than this in their quote currency are ignored rather than
        /// tracked. Exchanges leave dust behind constantly and it is never a decision.</summary>
        public const decimal DustThreshold = 1.0m;

        private async Task ReconcileBalancesAsync(IVenueAdapter adapter, ReconciliationRun run, CancellationToken ct)
        {
            VenueAccountSnapshot account;
            try { account = await adapter.GetAccountAsync(ct); }
            catch (Exception ex) { run.Error = ex.Message; return; }

            run.CheckedKinds.Add(BreakKind.Balance);

            await accountRepo.RecordSnapshotAsync(account, ct);
            run.Checked++;

            // The simulator starts from a play balance that the ledger never booked, so its cash and the
            // ledger's flows always differ by at least that much and nothing could ever clear it.
            if (adapter.Venue == VenueId.Internal) return;

            // The internal cash figure is only meaningful once the platform has actually traded the
            // account; before that a difference is expected, not a break.
            string cashKey = $"{account.AccountId}|{account.BaseCurrency}";
            if (!ledger.CashBalances.TryGetValue(cashKey, out var internalCash)) return;
            if (account.Balance is not { } venueCash) return;

            decimal difference = internalCash - venueCash;
            if (Math.Abs(difference) <= Math.Max(0.01m, Math.Abs(venueCash) * 0.0001m)) return;

            run.Breaks.Add(new ReconciliationBreak
            {
                Id = Guid.NewGuid().ToString("N"),
                RunId = run.Id,
                Venue = adapter.Venue,
                Environment = adapter.Environment,
                Kind = BreakKind.Balance,
                Classification = BreakClassification.Unexplained,
                Subject = account.BaseCurrency,
                InternalValue = internalCash,
                VenueValue = venueCash,
                Detail = $"Internal cash {internalCash:F2} vs {adapter.Venue} {venueCash:F2} (difference {difference:F2})."
            });
        }

        /// <summary>A position difference with a fill booked in the last few minutes is almost always
        /// settlement timing; anything older needs a human's attention.</summary>
        private async Task<BreakClassification> ClassifyPositionBreakAsync(IVenueAdapter adapter, string instrumentId, CancellationToken ct)
        {
            var recent = await orderRepo.ListFilledSinceAsync(DateTime.UtcNow - TimingWindow, ct);
            bool recentlyTraded = recent.Any(o => string.Equals(o.InstrumentId, instrumentId, StringComparison.OrdinalIgnoreCase)
                                               && o.Venue == adapter.Venue);
            return recentlyTraded ? BreakClassification.Timing : BreakClassification.Unexplained;
        }

        /// <summary>
        /// Why a position difference is not the firm's to explain, or null when it is. A holding the
        /// firm only ever adopted follows the venue, as adoption itself does; and a live engine session
        /// trades the same account from its own book, so its fills (and the venue's close legs of its
        /// entries) move the venue quantity without any firm order. Either way the book is aligned with
        /// a recorded entry rather than accused every sweep with no way to clear it. The paper simulator is
        /// the firm's own: if its book was lost or reset there is no outside truth to disagree with.
        /// </summary>
        private async Task<string?> ExternalExplanationAsync(IVenueAdapter adapter, FirmPosition position, CancellationToken ct)
        {
            if (adapter.Venue == VenueId.Internal)
                return "the paper simulator no longer holds what the ledger recorded";

            if (!ledger.HasPlatformFills(position.AccountId, position.InstrumentId))
                return "an adopted holding the platform never traded, changed at the venue";
            if (Engine != null && await Engine.TradedSinceAsync(adapter.Venue, position.InstrumentId,
                    DateTime.UtcNow - EngineAttributionWindow, ct))
                return "a live engine session trades this instrument on the same account";
            return null;
        }

        private enum PendingOrders
        {
            /// <summary>Every fill in the venue's reported quantity is booked, so the position can be aligned.</summary>
            Accounted,
            /// <summary>A fill or submission is in progress. Look again on the next sweep.</summary>
            Settling,
            /// <summary>The venue cannot say what became of an order, so its fill may be the difference.</summary>
            Unproven
        }

        /// <summary>
        /// Whether the firm's own open orders on an instrument could be behind a position difference.
        /// Aligning to a quantity that contains a fill we have not booked would count that fill twice.
        /// <paramref name="before"/> was listed before the venue's positions were read, so an order the
        /// venue still reports at the same filled quantity cannot have moved them in between: a limit
        /// order that only rests holds nothing up.
        /// </summary>
        private async Task<PendingOrders> CheckPendingOrdersAsync(IVenueAdapter adapter, string instrumentId,
            IReadOnlyCollection<FirmOrder> before, CancellationToken ct)
        {
            if (adapter.Venue == VenueId.Internal) return PendingOrders.Accounted;

            var pending = before.Where(o => string.Equals(o.InstrumentId, instrumentId, StringComparison.OrdinalIgnoreCase)).ToList();
            var now = await PendingFirmOrdersAsync(adapter, instrumentId, ct);
            if (now.Any(o => o.State == FirmOrderState.Unknown)) return PendingOrders.Unproven;

            var result = now.All(o => pending.Any(p => p.Id == o.Id)) ? PendingOrders.Accounted : PendingOrders.Settling;
            IReadOnlyList<VenueOrderSnapshot>? working = null;
            foreach (var order in pending)
            {
                VenueOrderSnapshot? snapshot;
                try
                {
                    snapshot = (await adapter.QueryOrdersAsync(new[] { order.VenueOrderId ?? order.ClientReference }, ct)).FirstOrDefault();
                    // Some venues answer by reference only for a short while, but still list the order.
                    snapshot ??= (working ??= await adapter.GetWorkingOrdersAsync(ct)).FirstOrDefault(w =>
                        w.VenueOrderId == order.VenueOrderId || w.ClientReference == order.ClientReference);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log?.Invoke($"{adapter.Venue} could not be asked about {order.ClientReference}: {ex.Message}");
                    result = PendingOrders.Settling;
                    continue;
                }

                if (snapshot == null)
                {
                    if ((order.SubmittedUtc ?? order.CreatedUtc) < DateTime.UtcNow - TimingWindow) return PendingOrders.Unproven;
                    result = PendingOrders.Settling;
                }
                else if (snapshot.FilledQuantity != order.FilledQuantity) result = PendingOrders.Settling;
            }
            return result;
        }

        /// <summary>Firm orders on an instrument (null = any) that are still working or have an unproven outcome.</summary>
        private async Task<List<FirmOrder>> PendingFirmOrdersAsync(IVenueAdapter adapter, string? instrumentId, CancellationToken ct)
            => (await orderRepo.ListOpenAsync(ct)).Concat(await orderRepo.ListUnknownAsync(ct))
                .Where(o => o.Venue == adapter.Venue && o.Environment == adapter.Environment
                         && (instrumentId == null || string.Equals(o.InstrumentId, instrumentId, StringComparison.OrdinalIgnoreCase)))
                .DistinctBy(o => o.Id)
                .ToList();

        /// <summary>What makes two breaks "the same condition" for deduplication.</summary>
        public static string BreakIdentity(ReconciliationBreak b)
            => $"{b.Venue}:{b.Environment}:{b.Kind}:{b.Subject}";

        /// <summary>
        /// Should an existing open break close itself?
        ///
        /// Yes when this run *looked* for its kind and did not find the condition — the difference
        /// has gone away, whether because it settled, because someone fixed it, or because the
        /// platform no longer treats it as a problem at all. No when the run could not check that
        /// kind: not looking is not the same as finding nothing, and clearing a break on the
        /// strength of a failed request is how you lose a real discrepancy.
        /// </summary>
        public static bool ShouldRetire(ReconciliationBreak open, IReadOnlyCollection<BreakKind> checkedKinds,
            ICollection<string> detectedIdentities)
            => checkedKinds.Contains(open.Kind) && !detectedIdentities.Contains(BreakIdentity(open));

        /// <summary>
        /// Collapse historical duplicates left by earlier runs: for each condition, keep the oldest
        /// open break and close the rest as duplicates. Runs once at startup so an operator inheriting
        /// a screen full of repeats gets one row per real problem.
        /// </summary>
        public async Task<int> CollapseDuplicateBreaksAsync(CancellationToken ct = default)
        {
            var open = await repo.ListOpenBreaksAsync(ct);
            int collapsed = 0;
            foreach (var group in open.GroupBy(BreakIdentity, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var duplicate in group.OrderBy(b => b.DetectedUtc).Skip(1))
                {
                    await repo.ResolveBreakAsync(duplicate.Id, "duplicate of an existing open break (auto)", ct);
                    collapsed++;
                }
            }
            if (collapsed > 0) log?.Invoke($"collapsed {collapsed} duplicate reconciliation break(s)");
            return collapsed;
        }

        /// <summary>Resolve a break on an operator's word. Explaining a position break accepts the venue's
        /// quantity: it goes onto the book as a new entry carrying the explanation and who gave it, so the
        /// next sweep finds no difference. Other kinds are only closed.</summary>
        public async Task<bool> ResolveBreakAsync(string breakId, string resolution, string who, CancellationToken ct = default)
        {
            var open = (await repo.ListOpenBreaksAsync(ct)).FirstOrDefault(b => b.Id == breakId);
            if (open is { Kind: BreakKind.Position }) await AcceptVenueQuantityAsync(open, resolution, who, ct);
            return await CloseBreakAsync(breakId, resolution, who, ct);
        }

        private async Task AcceptVenueQuantityAsync(ReconciliationBreak open, string resolution, string who, CancellationToken ct)
        {
            var position = ledger.GetPosition(FirmLedger.AccountFor(open.Venue, open.Environment), open.Subject);
            if (position == null || position.Quantity == 0m) return;

            decimal? venueQty = null, price = position.MarkPrice;
            if (venues.Resolve(open.Venue, open.Environment) is { } adapter)
            {
                // Fills the venue already reports are booked first, or they would be counted again later.
                foreach (var order in await PendingFirmOrdersAsync(adapter, open.Subject, ct))
                    await orders.ReconcileOrderAsync(order, adapter, ct);
                try
                {
                    var (quantities, marks) = await ReadVenuePositionsAsync(adapter, ct);
                    venueQty = quantities.TryGetValue(open.Subject, out var q) ? q : 0m;
                    price = await MarkForAsync(adapter, position, marks, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log?.Invoke($"{open.Venue} could not be read while resolving {open.Subject}, using its last reported quantity: {ex.Message}");
                }
            }
            if ((venueQty ?? position.VenueQuantity ?? open.VenueValue) is not { } target) return;

            decimal before = position.Quantity;
            if (Math.Abs(before - target) <= Tolerance(before)) return;
            await ledger.AdoptExternalHoldingAsync(open.Venue, open.Environment, open.Subject, position.Exposure,
                target, price, ct,
                note: $"Aligned {open.Subject} to the {open.Venue} quantity ({before} → {target}): break resolved by {who}: {resolution}");
            log?.Invoke($"aligned {open.Subject} {before} → {target} at {open.Venue}: break resolved by {who}: {resolution}");
        }

        private async Task<bool> CloseBreakAsync(string breakId, string resolution, string who, CancellationToken ct)
        {
            await repo.ResolveBreakAsync(breakId, $"{resolution} (by {who})", ct);
            int remaining = await ledger.CountMaterialBreaksAsync(ct);
            if (remaining == 0) emergency.ConditionCleared(EmergencyControls.ReconciliationBreaks, who);
            return true;
        }

        public Task<List<ReconciliationBreak>> ListOpenBreaksAsync(CancellationToken ct = default)
            => repo.ListOpenBreaksAsync(ct);

        public Task<List<ReconciliationRun>> ListRunsAsync(int limit = 50, CancellationToken ct = default)
            => repo.ListRunsAsync(limit, ct);

        /// <summary>Quantity tolerance scaled to the position — crypto sizes are small, index CFDs are not.</summary>
        private static decimal Tolerance(decimal quantity) => Math.Max(0.00000001m, Math.Abs(quantity) * 0.0001m);
    }
}
