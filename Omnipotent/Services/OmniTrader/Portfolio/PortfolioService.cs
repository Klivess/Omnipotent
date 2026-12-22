using Omnipotent.Services.OmniTrader.Instruments;
using Omnipotent.Services.OmniTrader.Ledger;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Risk;
using Omnipotent.Services.OmniTrader.Venues;
using System.Collections.Concurrent;

namespace Omnipotent.Services.OmniTrader.Portfolio
{
    /// <summary>
    /// One side of the book — real money or simulated. Every value figure the platform reports is
    /// one of these, never a mixture, because a paper balance added to a real one is not a number
    /// anybody can act on.
    /// </summary>
    public sealed class PortfolioTotals
    {
        public decimal Cash { get; set; }
        public decimal InventoryValue { get; set; }
        public decimal DerivativeEquity { get; set; }
        public decimal DerivativeNotional { get; set; }
        public decimal UnrealizedPnL { get; set; }
        public decimal GrossExposure { get; set; }
        public decimal NetExposure { get; set; }
        public int Positions { get; set; }

        public decimal TotalValue => Cash + InventoryValue + DerivativeEquity;
    }

    /// <summary>The firm view. Owned inventory and derivative notional are reported separately and
    /// summed only where that is economically meaningful.</summary>
    public sealed class FirmPortfolioView
    {
        public required string ReportingCurrency { get; init; }
        public required DateTime AsOfUtc { get; init; }

        /// <summary>Real money: live broker accounts only.</summary>
        public PortfolioTotals Real { get; init; } = new();
        /// <summary>The paper simulator and broker demo accounts. Never added to anything above.</summary>
        public PortfolioTotals Simulated { get; init; } = new();

        // The headline fields are the *real* ones. The internal paper trader holds no money, so
        // counting it toward firm value would report wealth that does not exist.
        public decimal Cash => Real.Cash;
        public decimal InventoryValue => Real.InventoryValue;
        public decimal DerivativeEquity => Real.DerivativeEquity;
        public decimal DerivativeNotional => Real.DerivativeNotional;
        public decimal UnrealizedPnL => Real.UnrealizedPnL;
        public decimal GrossExposure => Real.GrossExposure;
        public decimal NetExposure => Real.NetExposure;

        public decimal RealizedPnLToday { get; set; }
        public decimal CostsToday { get; set; }
        public decimal SimulatedRealizedPnLToday { get; set; }

        /// <summary>Total firm value: cash + owned inventory + broker-reported derivative equity,
        /// across live accounts only.</summary>
        public decimal TotalValue => Real.TotalValue;
        public decimal SimulatedTotalValue => Simulated.TotalValue;
        /// <summary>True when nothing real is configured — the UI says "simulated only" rather than
        /// presenting a £0 firm as a loss.</summary>
        public bool HasRealAccounts { get; set; }

        /// <summary>
        /// False when a live venue could not be reached, so part of the firm's money is unaccounted
        /// for in these totals. The figure is still shown (with its warning), but it must never be
        /// written to the value history: a broker outage would otherwise be recorded as a crash.
        /// </summary>
        public bool ValuationComplete { get; set; } = true;

        public List<PortfolioLine> Lines { get; init; } = new();
        public Dictionary<string, decimal> ExposureByAssetClass { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, decimal> ExposureByCurrency { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, decimal> ExposureByVenue { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, decimal> ExposureByStrategy { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public List<Valuation> Valuations { get; init; } = new();
        public List<string> Warnings { get; init; } = new();

        /// <summary>Account snapshots fetched while valuing, so the risk state built from this view
        /// does not ask the same venue again.</summary>
        internal Dictionary<IVenueAdapter, VenueAccountSnapshot> AccountSnapshots { get; } = new();
        /// <summary>The real-money holdings these totals were built from.</summary>
        internal FirmBookMark Book { get; } = new();
        /// <summary>True when money the stored peak was measured with has not been read since the start, so
        /// the gap between the two is not a loss; or when an amount had to be counted without a rate.</summary>
        internal bool DrawdownUnmeasured { get; set; }
        /// <summary>True when all that is missing is holdings at a venue that is no longer registered.</summary>
        internal bool MissingOnlyRemovedVenues { get; set; }
    }

    public sealed class PortfolioLine
    {
        public required string InstrumentId { get; init; }
        public required string DisplayName { get; init; }
        public required VenueId Venue { get; init; }
        public required TradingEnvironment Environment { get; init; }
        public required ExposureKind Exposure { get; init; }
        public required decimal Quantity { get; init; }
        public decimal AveragePrice { get; init; }
        public decimal? MarkPrice { get; init; }
        public decimal Notional { get; init; }
        public decimal UnrealizedPnL { get; init; }
        public decimal RealizedPnL { get; init; }
        public string? StrategyId { get; init; }
        public string NativeCurrency { get; init; } = "USD";
        public decimal? VenueQuantity { get; init; }
        public bool Disagrees { get; init; }
    }

    /// <summary>
    /// Builds the combined portfolio picture and the risk engine's view of it.
    ///
    /// Two rules shape everything here: native currency and quantity are preserved and never
    /// overwritten by the reporting-currency conversion, and leveraged CFD notional is never added to
    /// owned spot value as though both were assets.
    /// </summary>
    public sealed class PortfolioService
    {
        private readonly FirmLedger ledger;
        private readonly InstrumentMaster instruments;
        private readonly VenueRegistry venues;
        private readonly LedgerRepository ledgerRepo;
        private readonly AccountRepository accountRepo;
        private readonly FirmValueRepository valueRepo;
        /// <summary>Good rates only, keyed "native->reporting".</summary>
        private readonly ConcurrentDictionary<string, (decimal Rate, DateTime AsOf, string Source)> fxCache = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>When a cross last failed, so an outage is not retried on every line of a valuation.</summary>
        private readonly ConcurrentDictionary<string, DateTime> fxFailedUtc = new(StringComparer.OrdinalIgnoreCase);
        private static readonly TimeSpan FxFresh = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan FxRetryAfterFailure = TimeSpan.FromMinutes(2);
        /// <summary>How old a last good rate may be and still value the firm when the cross cannot be read.</summary>
        private static readonly TimeSpan FxLastGoodLimit = TimeSpan.FromHours(24);

        public string ReportingCurrency { get; set; } = "GBP";
        public decimal PeakEquity { get; private set; }
        // The peak is stored so a restart in drawdown does not measure drawdown from the depressed value.
        private readonly SemaphoreSlim peakGate = new(1, 1);
        private bool peakLoaded;
        private FirmPeakEquity? storedPeak;
        /// <summary>The book as the last tracked valuation read it; what moved since is a trade or a transfer.</summary>
        private FirmBookMark? trackedBook;
        /// <summary>False while <see cref="trackedBook"/> is still the one an earlier process stored: the
        /// ledger starts without positions, so what it lacks then may only not have been read again yet.</summary>
        private bool bookTrackedThisRun;
        /// <summary>When the first book tracked since the start was read.</summary>
        private DateTime firstTrackedUtc;
        private DateTime? bookUnsettledSinceUtc;
        /// <summary>How long the book may disagree with the ledger (an entry still being written) before the
        /// peak is measured from the book as it stands.</summary>
        internal TimeSpan BookSettleLimit { get; set; } = TimeSpan.FromMinutes(30);
        /// <summary>What a venue last answered about holdings missing after a start; null when it did not.</summary>
        private readonly ConcurrentDictionary<VenueId, (DateTime AtUtc, IReadOnlyList<VenuePositionSnapshot>? Positions)> venueAnswers = new();
        /// <summary>What each derivative account last reported, standing in while its broker does not answer.</summary>
        private readonly ConcurrentDictionary<IVenueAdapter, (decimal Equity, string Currency)> lastEquity = new();
        /// <summary>Valuations run every few seconds; a venue is not asked that often.</summary>
        internal TimeSpan VenueAskEvery { get; set; } = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan PeakStoreEvery = TimeSpan.FromHours(1);

        /// <summary>Prices the pairs a currency rate is built from.</summary>
        internal Func<string, CancellationToken, Task<decimal>> FxPrice { get; set; }
        /// <summary>Prices an engine symbol from the shared feeds when its venue cannot.</summary>
        internal Func<string, CancellationToken, Task<decimal>> FeedPrice { get; set; }

        public PortfolioService(FirmLedger ledger, InstrumentMaster instruments, VenueRegistry venues,
            MarketDataRouter marketData, LedgerRepository ledgerRepo, AccountRepository accountRepo,
            FirmValueRepository valueRepo)
        {
            this.ledger = ledger;
            this.instruments = instruments;
            this.venues = venues;
            FxPrice = (symbol, ct) => marketData.GetLatestPriceAsync(symbol, ct);
            FeedPrice = (symbol, ct) => marketData.GetLatestPriceAsync(symbol, ct);
            this.ledgerRepo = ledgerRepo;
            this.accountRepo = accountRepo;
            this.valueRepo = valueRepo;
        }

        public async Task<FirmPortfolioView> BuildAsync(CancellationToken ct = default)
        {
            var view = new FirmPortfolioView { ReportingCurrency = ReportingCurrency, AsOfUtc = DateTime.UtcNow };

            // Refresh marks for everything we hold before measuring anything. One venue's marks are
            // read in turn (its adapter paces and logs in on its own); different venues side by side.
            var marks = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            var toMark = ledger.Positions.GroupBy(p => p.InstrumentId, StringComparer.OrdinalIgnoreCase).Select(g => g.First());
            var markedByVenue = await Task.WhenAll(toMark.GroupBy(p => p.Venue).Select(async group =>
            {
                var found = new List<(string InstrumentId, decimal Mark)>();
                var reported = await GetReportedMarksAsync(group.Key, group.ToList(), ct);
                foreach (var position in group)
                    found.Add((position.InstrumentId, reported.TryGetValue(position.InstrumentId, out var mark)
                        ? mark : await GetMarkAsync(position.InstrumentId, position.Venue, ct)));
                return found;
            }));
            foreach (var (instrumentId, mark) in markedByVenue.SelectMany(m => m))
                if (mark > 0m) marks[instrumentId] = mark;
            ledger.ApplyMarks(marks);
            var lastBook = await LoadPeakAsync(view, ct);

            view.Book.PositionsUtc = DateTime.UtcNow;
            foreach (var position in ledger.Positions)
            {
                var instrument = instruments.Get(position.InstrumentId);
                string native = instrument?.QuoteCurrency ?? "USD";
                decimal rate = await RateForAsync(view, native, IsRealMoney(position.Environment), ct);
                if (position.MarkReplayed && IsRealMoney(position.Environment) && position.Exposure == ExposureKind.Inventory)
                    await StandInMarkAsync(view, position, lastBook, rate, ct);

                decimal notionalNative = position.Notional;
                decimal notionalReporting = notionalNative * rate;
                var totals = IsRealMoney(position.Environment) ? view.Real : view.Simulated;
                if (IsRealMoney(position.Environment) && position.Exposure == ExposureKind.Inventory)
                {
                    string key = FirmBookMark.Key(position.Venue, position.InstrumentId);
                    if (view.Book.Holdings.TryGetValue(key, out var holding)) holding.Quantity += position.Quantity;
                    else view.Book.Holdings[key] = new FirmHolding
                    {
                        Venue = position.Venue,
                        InstrumentId = position.InstrumentId,
                        Quantity = position.Quantity,
                        UnitValue = (position.MarkPrice ?? position.AveragePrice) * rate,
                        AtUtc = DateTime.UtcNow
                    };
                }

                view.Lines.Add(new PortfolioLine
                {
                    InstrumentId = position.InstrumentId,
                    DisplayName = instrument?.DisplayName ?? position.InstrumentId,
                    Venue = position.Venue,
                    Environment = position.Environment,
                    Exposure = position.Exposure,
                    Quantity = position.Quantity,
                    AveragePrice = position.AveragePrice,
                    MarkPrice = position.MarkPrice,
                    Notional = notionalReporting,
                    UnrealizedPnL = position.UnrealizedPnL * rate,
                    RealizedPnL = position.RealizedPnL * rate,
                    StrategyId = position.StrategyId,
                    NativeCurrency = native,
                    VenueQuantity = position.VenueQuantity,
                    Disagrees = position.Disagrees
                });

                totals.UnrealizedPnL += position.UnrealizedPnL * rate;
                totals.GrossExposure += notionalReporting;
                totals.NetExposure += position.SignedNotional * rate;
                totals.Positions++;

                if (position.Exposure == ExposureKind.Inventory) totals.InventoryValue += position.SignedNotional * rate;
                else totals.DerivativeNotional += notionalReporting;

                Accumulate(view.ExposureByAssetClass, (instrument?.AssetClass ?? AssetClass.Unknown).ToString(), notionalReporting);
                Accumulate(view.ExposureByCurrency, native, notionalReporting);
                Accumulate(view.ExposureByVenue, position.Venue.ToString(), notionalReporting);
                Accumulate(view.ExposureByStrategy, position.StrategyId ?? "manual", notionalReporting);

                if (position.Disagrees)
                    view.Warnings.Add($"{position.InstrumentId}: internal {position.Quantity} vs venue {position.VenueQuantity}.");
            }

            // Cash, converted but never overwritten in its native form. The account id prefix carries
            // the environment, so simulated cash lands on the simulated side.
            view.Book.CashUtc = DateTime.UtcNow;
            foreach (var (key, amount) in ledger.CashBalances)
            {
                string currency = key.Contains('|') ? key[(key.IndexOf('|') + 1)..] : "USD";
                string account = key.Contains('|') ? key[..key.IndexOf('|')] : key;
                var (rate, source) = await RateAndSourceForAsync(view, currency, IsRealMoneyAccount(account) && amount != 0m, ct);
                (IsRealMoneyAccount(account) ? view.Real : view.Simulated).Cash += amount * rate;
                if (amount != 0m)
                    view.Valuations.Add(new Valuation
                    {
                        Asset = currency,
                        NativeAmount = amount,
                        Rate = rate,
                        ReportingCurrency = ReportingCurrency,
                        ReportingAmount = amount * rate,
                        Source = source,
                        AsOfUtc = DateTime.UtcNow
                    });
            }

            // Broker-reported derivative equity — the CFD account's own number, not a derived one.
            // Each account is a different adapter, so they are asked side by side.
            var derivativeAccounts = await Task.WhenAll(venues.All.Where(a => a.Capabilities.Exposure == ExposureKind.Derivative)
                .Select(async adapter =>
                {
                    try { return (adapter, Account: (VenueAccountSnapshot?)await adapter.GetAccountAsync(ct), Error: (Exception?)null); }
                    catch (Exception ex) { return (adapter, Account: (VenueAccountSnapshot?)null, Error: ex); }
                }));
            foreach (var (adapter, account, error) in derivativeAccounts)
            {
                (decimal Equity, string Currency) equity;
                if (account == null)
                {
                    bool known = lastEquity.TryGetValue(adapter, out equity);
                    view.Warnings.Add($"{adapter.Venue} account unavailable: {error?.Message}" + (known ? " Its last known equity is used." : ""));
                    if (IsRealMoney(adapter.Environment)) view.ValuationComplete = false;
                    // Left out, an outage would read as a loss of the whole account and trip safe mode.
                    if (!known) continue;
                }
                else
                {
                    view.AccountSnapshots[adapter] = account;
                    lastEquity[adapter] = equity = (account.Equity ?? account.Balance ?? 0m, account.BaseCurrency);
                }
                decimal rate = await RateForAsync(view, equity.Currency, IsRealMoney(adapter.Environment), ct);
                (IsRealMoney(adapter.Environment) ? view.Real : view.Simulated).DerivativeEquity += equity.Equity * rate;
            }

            view.HasRealAccounts = venues.All.Any(a => IsRealMoney(a.Environment) && a.IsConfigured);

            var (realized, costs) = await ledgerRepo.SumSinceAsync(DateTime.UtcNow.Date, null, RealEnvironments, ct);
            view.RealizedPnLToday = realized;
            view.CostsToday = costs;
            var (simRealized, _) = await ledgerRepo.SumSinceAsync(DateTime.UtcNow.Date, null, SimulatedEnvironments, ct);
            view.SimulatedRealizedPnLToday = simRealized;

            await TrackPeakAsync(view, ct);
            return view;
        }

        /// <summary>
        /// After a start the book remembers every holding, but the only price it has for one is that of its
        /// last booked entry, which can be months old and would read as a gain or a loss. Until a price is
        /// read the holding keeps the value it had in the last stored valuation. While its venue does not
        /// answer, the valuation is incomplete as well: neither the quantity nor the price is confirmed.
        /// </summary>
        private async Task StandInMarkAsync(FirmPortfolioView view, FirmPosition position, FirmBookMark? lastBook, decimal rate, CancellationToken ct)
        {
            if (rate > 0m && lastBook?.Holdings.GetValueOrDefault(FirmBookMark.Key(position.Venue, position.InstrumentId)) is { UnitValue: > 0m } last)
                position.MarkPrice = last.UnitValue / rate;

            bool connected = venues.Resolve(position.Venue, TradingEnvironment.Live) != null;
            bool answered = connected && await VenuePositionsAsync(position.Venue, ct) != null;
            if (connected && !answered) view.ValuationComplete = false;
            view.Warnings.Add($"{position.InstrumentId}: no price has been read since the last start"
                + (answered ? "" : connected ? $" and {position.Venue} does not answer" : $" and {position.Venue} is not connected")
                + ", so its last known value is used.");
        }

        /// <summary>Reads the stored peak once and returns the book the firm was last valued with.</summary>
        private async Task<FirmBookMark?> LoadPeakAsync(FirmPortfolioView view, CancellationToken ct)
        {
            await peakGate.WaitAsync(ct);
            try
            {
                if (!peakLoaded)
                {
                    try
                    {
                        var stored = await valueRepo.GetPeakAsync(ct);
                        if (stored != null && string.Equals(stored.Currency, ReportingCurrency, StringComparison.OrdinalIgnoreCase))
                        {
                            storedPeak = stored;
                            trackedBook = stored.Book;
                            if (stored.Value > PeakEquity) PeakEquity = stored.Value;
                        }
                        peakLoaded = true;
                    }
                    // Unread, the stored peak is retried on the next valuation and is never overwritten meanwhile.
                    catch (Exception ex) when (ex is not OperationCanceledException) { view.Warnings.Add($"stored peak equity unreadable: {ex.Message}"); }
                }
                return trackedBook;
            }
            finally { peakGate.Release(); }
        }

        /// <summary>
        /// Keeps the peak that drawdown is measured from. A complete valuation raises it, and money moved
        /// in or out from outside the platform moves it with the firm, so neither a withdrawal nor a
        /// deposit reads as a loss or a gain; trading profit and loss never moves it down. It is stored
        /// with the book it was measured against and read back on the first valuation after a start. A
        /// partial valuation is missing money (or was converted at a fallback rate), so it changes nothing.
        /// </summary>
        private async Task TrackPeakAsync(FirmPortfolioView view, CancellationToken ct)
        {
            await peakGate.WaitAsync(ct);
            try
            {
                if (!view.ValuationComplete)
                {
                    view.DrawdownUnmeasured |= !bookTrackedThisRun;
                    return;
                }
                if (!peakLoaded)
                {
                    PeakEquity = Math.Max(PeakEquity, view.TotalValue);
                    return;
                }

                if (trackedBook != null)
                {
                    // Valuations overlap; one that started before the last tracked one says nothing new.
                    if (view.Book.PositionsUtc < trackedBook.PositionsUtc)
                    {
                        // Unless it ran while the start was still reading holdings into the book: then it lacks them.
                        if (view.Book.PositionsUtc < firstTrackedUtc && trackedBook.Holdings.Any(h => h.Value.Quantity > (view.Book.Holdings.GetValueOrDefault(h.Key)?.Quantity ?? 0m)))
                        {
                            view.ValuationComplete = false;
                            view.DrawdownUnmeasured = true;
                        }
                        return;
                    }
                    var (flow, settled, unread) = await ExternalFlowAsync(view, trackedBook, ct);
                    if (unread.Count > 0)
                    {
                        // However long it takes: taking the book without them would store a loss that never
                        // happened, and count the same holdings as a deposit once they are read.
                        view.ValuationComplete = false;
                        view.DrawdownUnmeasured = true;
                        view.MissingOnlyRemovedVenues = unread.All(h => venues.Resolve(h.Venue, TradingEnvironment.Live) == null);
                        foreach (var h in unread)
                            view.Warnings.Add($"{h.InstrumentId}: {h.Quantity} held at {h.Venue} before the last start is not in the book yet"
                                + (venues.Resolve(h.Venue, TradingEnvironment.Live) == null ? $" and {h.Venue} is not connected" : "")
                                + ", so it is missing from the total and drawdown is not measured.");
                        return;
                    }
                    if (!settled && DateTime.UtcNow - (bookUnsettledSinceUtc ??= DateTime.UtcNow) < BookSettleLimit) return;
                    if (flow != 0m) PeakEquity = PeakAfterFlow(PeakEquity, view.TotalValue, flow);
                }
                TrackBook(view);
                PeakEquity = Math.Max(PeakEquity, view.TotalValue);

                if (storedPeak?.Book == null || storedPeak.Value != PeakEquity || view.AsOfUtc - storedPeak.AtUtc >= PeakStoreEvery
                    || !SameQuantities(storedPeak.Book, view.Book))
                    try { await StorePeakAsync(view, ct); }
                    catch (Exception ex) when (ex is not OperationCanceledException) { view.Warnings.Add($"storing peak equity failed: {ex.Message}"); }
            }
            finally { peakGate.Release(); }
        }

        private void TrackBook(FirmPortfolioView view)
        {
            if (!bookTrackedThisRun) firstTrackedUtc = view.Book.PositionsUtc;
            trackedBook = view.Book;
            bookTrackedThisRun = true;
            bookUnsettledSinceUtc = null;
            venueAnswers.Clear();
        }

        private async Task StorePeakAsync(FirmPortfolioView view, CancellationToken ct)
        {
            var peak = new FirmPeakEquity { Currency = ReportingCurrency, Value = PeakEquity, AtUtc = view.AsOfUtc, Book = view.Book };
            await valueRepo.SetPeakAsync(peak, ct);
            storedPeak = peak;
        }

        /// <summary>
        /// Start measuring drawdown from the firm's value now. For money moved where the ledger cannot see
        /// it, such as a withdrawal from an IG account, which arrives only as a smaller broker equity.
        /// Returns the new peak; throws when the firm cannot be valued completely, unless all that is missing
        /// is holdings at a venue that was removed, which nothing else would ever settle.
        /// </summary>
        public async Task<decimal> ResetPeakAsync(CancellationToken ct = default)
        {
            var view = await BuildAsync(ct);
            if (!view.ValuationComplete && !view.MissingOnlyRemovedVenues)
                throw new InvalidOperationException("The firm cannot be fully valued right now, so the peak was not reset: "
                    + string.Join(" ", view.Warnings));
            await peakGate.WaitAsync(ct);
            try
            {
                PeakEquity = Math.Max(0m, view.TotalValue);
                TrackBook(view);
                peakLoaded = true;
                await StorePeakAsync(view, ct);
                return PeakEquity;
            }
            finally { peakGate.Release(); }
        }

        /// <summary>
        /// The peak after money moved. It is scaled by what the move did to the firm's value, so the
        /// drawdown percentage is the same before and after: taking the plain amount off both would turn a
        /// 10% drawdown into 20% when half the firm is withdrawn.
        /// </summary>
        internal static decimal PeakAfterFlow(decimal peak, decimal totalAfter, decimal flow)
        {
            decimal totalBefore = totalAfter - flow;
            return totalBefore > 0m && totalAfter >= 0m ? peak * (totalAfter / totalBefore) : Math.Max(0m, peak + flow);
        }

        /// <summary>
        /// Value (reporting currency) that entered or left the live accounts other than by a platform trade
        /// since <paramref name="then"/>. Each holding's change in quantity, less what the platform traded,
        /// is what moved outside; the ledger's external entries are not summed, because a restart can adopt
        /// the same holding again. Not settled when a quantity changed and no entry explains it yet. After a
        /// start, a holding the ledger lacks counts as moved out only once its venue has answered without
        /// it; until then it is returned as unread.
        /// </summary>
        private async Task<(decimal Flow, bool Settled, List<FirmHolding> Unread)> ExternalFlowAsync(FirmPortfolioView view, FirmBookMark then, CancellationToken ct)
        {
            var since = then.PositionsUtc < then.CashUtc ? then.PositionsUtc : then.CashUtc;
            var entries = (await ledgerRepo.ListAsync(fromUtc: since, limit: int.MaxValue, ct: ct))
                .Where(e => IsRealMoney(e.Environment)).ToList();

            decimal flow = 0m;
            bool settled = true;
            var unread = new List<FirmHolding>();
            foreach (var e in entries.Where(e => e.Kind == LedgerEntryKind.Cash && e.Origin == EntryOrigin.ExternalManual && e.Ts > then.CashUtc))
                flow += e.Amount * await RateForAsync(view, e.Asset, true, ct);

            var moves = entries.Where(e => e.Kind == LedgerEntryKind.Inventory).ToLookup(e => FirmBookMark.Key(e.Venue, e.InstrumentId));
            foreach (var key in then.Holdings.Keys.Union(view.Book.Holdings.Keys).Union(moves.Select(m => m.Key)).ToList())
            {
                var before = then.Holdings.GetValueOrDefault(key);
                var after = view.Book.Holdings.GetValueOrDefault(key);
                var moved = moves[key].Where(e => e.Ts > (before?.AtUtc ?? then.PositionsUtc)).ToList();
                decimal outside = (after?.Quantity ?? 0m) - (before?.Quantity ?? 0m)
                    - moved.Where(e => e.Origin != EntryOrigin.ExternalManual).Sum(e => e.Quantity);
                if (Math.Abs(outside) < 0.00000001m) continue;
                decimal unitValue = after?.UnitValue ?? before?.UnitValue ?? 0m;

                decimal inBook = after?.Quantity ?? 0m, expected = inBook - outside;
                if (!bookTrackedThisRun && outside < 0m && expected > 0m)
                {
                    // An entry does not explain this: it may be from before the start. A holding first bought
                    // after the stored book was read is known only from its entries.
                    var bought = before == null ? moved.First() : null;
                    var missing = new FirmHolding
                    {
                        Venue = before?.Venue ?? bought!.Venue,
                        InstrumentId = before?.InstrumentId ?? bought!.InstrumentId ?? "",
                        Quantity = expected
                    };
                    if (bought != null && after == null)
                        unitValue = (bought.Price ?? 0m) * await RateForAsync(view, instruments.Get(missing.InstrumentId)?.QuoteCurrency ?? "USD", true, ct);
                    decimal? atVenue = await VenueQuantityAsync(missing, ct);
                    if (atVenue == null || (atVenue > inBook && !await IsDustAsync(missing, atVenue.Value - inBook, ct)))
                        unread.Add(missing);
                    else flow += Math.Min(0m, Math.Max(atVenue.Value, inBook) - expected) * unitValue;
                }
                else if (moved.Any(e => e.Origin == EntryOrigin.ExternalManual)) flow += outside * unitValue;
                else settled = false;
            }
            return (flow, settled, unread);
        }

        /// <summary>What the holding's venue says it holds now; null when it is not connected or did not answer.</summary>
        private async Task<decimal?> VenueQuantityAsync(FirmHolding holding, CancellationToken ct)
        {
            return (await VenuePositionsAsync(holding.Venue, ct))?
                .Where(p => string.Equals(instruments.Resolve(p.VenueSymbol, holding.Venue)?.Id ?? p.VenueSymbol, holding.InstrumentId, StringComparison.OrdinalIgnoreCase))
                .Sum(p => p.Quantity);
        }

        /// <summary>What a live venue last said it holds, asked at most every <see cref="VenueAskEvery"/>;
        /// null when it is not connected or did not answer.</summary>
        private async Task<IReadOnlyList<VenuePositionSnapshot>?> VenuePositionsAsync(VenueId venue, CancellationToken ct)
        {
            if (venues.Resolve(venue, TradingEnvironment.Live) is not { } adapter) return null;
            if (!venueAnswers.TryGetValue(venue, out var answer) || DateTime.UtcNow - answer.AtUtc >= VenueAskEvery)
            {
                IReadOnlyList<VenuePositionSnapshot>? positions = null;
                try { positions = await adapter.GetPositionsAsync(ct); }
                catch (Exception) when (!ct.IsCancellationRequested) { }
                venueAnswers[venue] = answer = (DateTime.UtcNow, positions);
            }
            return answer.Positions;
        }

        /// <summary>The same test reconciliation leaves a remainder unadopted by; waiting for one would never end.</summary>
        private async Task<bool> IsDustAsync(FirmHolding holding, decimal quantity, CancellationToken ct)
        {
            decimal mark = 0m;
            try
            {
                if (venues.Resolve(holding.Venue, TradingEnvironment.Live) is { } adapter)
                    mark = await adapter.GetLatestPriceAsync(instruments.VenueSymbolFor(holding.InstrumentId, holding.Venue), ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
            return mark > 0m && Math.Abs(quantity * mark) < ReconciliationService.DustThreshold;
        }

        private static bool SameQuantities(FirmBookMark a, FirmBookMark b)
            => a.Holdings.Count == b.Holdings.Count
               && a.Holdings.All(h => b.Holdings.TryGetValue(h.Key, out var other) && other.Quantity == h.Value.Quantity);

        /// <summary>
        /// Only live broker accounts hold real money. The built-in paper trader and broker demo
        /// accounts are simulations: useful for measuring a strategy, worthless as a statement of
        /// what the firm is worth, and never summed into one.
        /// </summary>
        public static bool IsRealMoney(TradingEnvironment environment) => environment == TradingEnvironment.Live;

        private static readonly string[] RealEnvironments = { nameof(TradingEnvironment.Live) };
        private static readonly string[] SimulatedEnvironments =
            { nameof(TradingEnvironment.Paper), nameof(TradingEnvironment.Demo), nameof(TradingEnvironment.Historical) };

        /// <summary>Account ids are `{venue}-{environment}`, so the environment is recoverable without
        /// a second lookup. An unparseable id is treated as simulated — the safe direction to fail.</summary>
        private static bool IsRealMoneyAccount(string accountId)
            => accountId.EndsWith($"-{nameof(TradingEnvironment.Live)}", StringComparison.OrdinalIgnoreCase);

        /// <summary>The compact state the risk engine measures proposals against.</summary>
        public async Task<RiskPortfolioState> BuildRiskStateAsync(CancellationToken ct = default)
            => await BuildRiskStateAsync(await BuildAsync(ct), ct);

        /// <summary>Overload for callers that have already built the portfolio — valuing the whole
        /// firm hits every venue, and doing it twice in one sweep is pure latency.</summary>
        public async Task<RiskPortfolioState> BuildRiskStateAsync(FirmPortfolioView view, CancellationToken ct = default)
        {
            var exposureByInstrument = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in view.Lines)
                exposureByInstrument[line.InstrumentId] =
                    (exposureByInstrument.TryGetValue(line.InstrumentId, out var e) ? e : 0m)
                    + line.Quantity * (line.MarkPrice ?? line.AveragePrice);

            var byVenue = new Dictionary<VenueId, decimal>();
            foreach (var line in view.Lines)
                byVenue[line.Venue] = (byVenue.TryGetValue(line.Venue, out var v) ? v : 0m) + line.Notional;

            // What an order closes is measured against the smaller of the book's and the venue's
            // quantity, so a disagreement never lets a "reduce" open the other way.
            var held = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in view.Lines)
            {
                decimal qty = line.Quantity;
                if (line.VenueQuantity is { } venueQty)
                    qty = Math.Sign(venueQty) != Math.Sign(qty) ? 0m : Math.Sign(qty) * Math.Min(Math.Abs(qty), Math.Abs(venueQty));
                string key = RiskPortfolioState.PositionKey(line.InstrumentId, line.Venue, line.Environment);
                held[key] = (held.TryGetValue(key, out var h) ? h : 0m) + qty;
            }

            // Accounts the valuation already fetched are reused; the rest are asked side by side
            // (one call per adapter).
            var snapshots = await Task.WhenAll(venues.All.Select(async adapter =>
            {
                if (view.AccountSnapshots.TryGetValue(adapter, out var known)) return (adapter, Account: (VenueAccountSnapshot?)known);
                try { return (adapter, Account: (VenueAccountSnapshot?)await adapter.GetAccountAsync(ct)); }
                catch { return (adapter, Account: (VenueAccountSnapshot?)null); } // unreachable: no free inventory, which fails safe
            }));

            var freeInventory = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            decimal? availableFunds = null;
            var accounts = new Dictionary<string, RiskAccountState>(StringComparer.OrdinalIgnoreCase);
            var rates = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            foreach (var (adapter, account) in snapshots)
            {
                if (account == null) continue;
                var free = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                foreach (var (asset, qty) in account.Inventory)
                {
                    decimal reserved = account.Reserved.TryGetValue(asset, out var r) ? r : 0m;
                    free[asset] = Math.Max(0m, qty - reserved);
                    freeInventory[asset] = free[asset];
                }
                if (account.AvailableFunds is { } funds) availableFunds = (availableFunds ?? 0m) + funds;
                accounts[RiskPortfolioState.AccountKey(adapter.Venue, adapter.Environment)] = new RiskAccountState
                {
                    FreeInventory = free,
                    AvailableFunds = account.AvailableFunds,
                    Currency = account.BaseCurrency
                };
            }

            // Rates for the currencies an order or an account is likely to be in, so funds in one can
            // be compared with an order priced in another. Only rates actually read are given.
            var currencies = new HashSet<string>(StringComparer.Ordinal) { RiskPortfolioState.CurrencyKey(ReportingCurrency), "USD", "USDT", "USDC", "GBP", "GBX", "EUR" };
            foreach (var a in accounts.Values) currencies.Add(RiskPortfolioState.CurrencyKey(a.Currency));
            foreach (var line in view.Lines) currencies.Add(RiskPortfolioState.CurrencyKey(line.NativeCurrency));
            foreach (var currency in currencies)
            {
                var fx = await ResolveRateAsync(currency, ct);
                if (fx.Resolved) rates[currency] = fx.Rate;
            }

            var openByStrategy = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in view.Lines)
            {
                string key = line.StrategyId ?? "manual";
                openByStrategy[key] = (openByStrategy.TryGetValue(key, out var c) ? c : 0) + 1;
            }

            return new RiskPortfolioState
            {
                GrossExposure = view.GrossExposure,
                NetExposure = view.NetExposure,
                Equity = view.TotalValue,
                PeakEquity = view.DrawdownUnmeasured ? view.TotalValue : Math.Max(PeakEquity, view.TotalValue),
                DailyRealizedPnL = view.RealizedPnLToday + view.CostsToday,
                ExposureByInstrument = exposureByInstrument,
                ExposureByVenue = byVenue,
                DailyPnLByStrategy = await ledger.DailyPnLByStrategyAsync(ct),
                OpenPositionsByStrategy = openByStrategy,
                FreeInventory = freeInventory,
                AvailableFunds = availableFunds,
                Accounts = accounts,
                HeldQuantity = held,
                RatesToReporting = rates
            };
        }

        /// <summary>
        /// Firm value over time — real money only, in the reporting currency, one point per
        /// valuation. Recorded by <see cref="RecordValuePointAsync"/> rather than derived from broker
        /// balances, because "what is the firm worth" is a whole-firm question and no single account
        /// snapshot answers it.
        /// </summary>
        public Task<List<FirmValuePoint>> ValueSeriesAsync(DateTime? fromUtc = null, CancellationToken ct = default)
            => valueRepo.SeriesAsync(fromUtc, ct);

        /// <summary>
        /// Write one point of firm value history. An incomplete valuation is skipped rather than
        /// recorded: a venue that failed to answer means money is missing from the total, and a dip
        /// caused by an outage is indistinguishable from a real one once it is in the chart.
        /// </summary>
        public async Task<bool> RecordValuePointAsync(FirmPortfolioView view, CancellationToken ct = default)
        {
            if (!view.ValuationComplete) return false;
            await valueRepo.RecordAsync(ToValuePoint(view), ct);
            return true;
        }

        /// <summary>
        /// The one place a portfolio view becomes a value point. Every money field is taken from the
        /// <em>real</em> side; the simulated total rides along in its own field so research can see it
        /// without any arithmetic being able to pull it into firm value.
        /// </summary>
        public static FirmValuePoint ToValuePoint(FirmPortfolioView view) => new()
        {
            Ts = view.AsOfUtc,
            Currency = view.ReportingCurrency,
            TotalValue = view.TotalValue,
            Cash = view.Cash,
            InventoryValue = view.InventoryValue,
            DerivativeEquity = view.DerivativeEquity,
            DerivativeNotional = view.DerivativeNotional,
            GrossExposure = view.GrossExposure,
            UnrealizedPnL = view.UnrealizedPnL,
            RealizedPnLToday = view.RealizedPnLToday,
            Positions = view.Real.Positions,
            HasRealAccounts = view.HasRealAccounts,
            SimulatedValue = view.SimulatedTotalValue
        };

        /// <summary>
        /// Marks a venue gives for everything held there in one call. Trading 212 prices only what the
        /// account holds, inside its positions list, so asking per instrument fetches that whole list each
        /// time at one call a second. Empty for other venues and when the call fails;
        /// <see cref="GetMarkAsync"/> covers what is missing.
        /// </summary>
        private async Task<Dictionary<string, decimal>> GetReportedMarksAsync(VenueId venue, IReadOnlyList<FirmPosition> held, CancellationToken ct)
        {
            var marks = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
            if (venue != VenueId.Trading212) return marks;
            foreach (var group in held.GroupBy(p => p.Environment))
            {
                var adapter = venues.Resolve(venue, group.Key);
                if (adapter == null) continue;
                try
                {
                    var bySymbol = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in await adapter.GetPositionsAsync(ct))
                        if (p.MarkPrice is > 0m) bySymbol[p.VenueSymbol] = p.MarkPrice.Value;
                    foreach (var position in group)
                    {
                        if (!bySymbol.TryGetValue(instruments.VenueSymbolFor(position.InstrumentId, venue), out var mark)) continue;
                        marks[position.InstrumentId] = mark;
                        instruments.NoteDataUpdate(position.InstrumentId, venue.ToString());
                    }
                }
                // An HTTP timeout is an OperationCanceledException too; only the caller's own cancellation leaves here.
                catch (Exception) when (!ct.IsCancellationRequested) { }
            }
            return marks;
        }

        /// <summary>Mark for an instrument, preferring the venue it is held on and falling back to the
        /// shared market-data router so a venue outage does not blank the whole portfolio.</summary>
        public async Task<decimal> GetMarkAsync(string instrumentId, VenueId venue, CancellationToken ct = default)
        {
            var adapter = venues.ResolveUnambiguous(venue) ?? venues.All.FirstOrDefault(a => a.Venue == venue);
            if (adapter != null)
            {
                try
                {
                    string venueSymbol = instruments.VenueSymbolFor(instrumentId, venue);
                    decimal price = await adapter.GetLatestPriceAsync(venueSymbol, ct);
                    if (price > 0m)
                    {
                        instruments.NoteDataUpdate(instrumentId, adapter.Venue.ToString());
                        return price;
                    }
                }
                catch { }
            }
            try
            {
                decimal price = await FeedPrice(instruments.EngineSymbolFor(instrumentId), ct);
                if (price > 0m) instruments.NoteDataUpdate(instrumentId, "market-data-router");
                return price;
            }
            catch { return 0m; }
        }

        /// <summary>
        /// Rate from a native currency into the reporting currency: multiply a native amount by it.
        /// Crypto quote assets are treated as USD-equivalents; fiat crosses come from the venue's own
        /// crypto pairs, or from the FX pair itself for a currency BTC is not quoted in.
        /// </summary>
        public async Task<decimal> GetRateAsync(string nativeCurrency, CancellationToken ct = default)
            => (await ResolveRateAsync(nativeCurrency, ct)).Rate;

        /// <summary>
        /// The rate with where it came from. When the cross cannot be read, the last good rate (up to
        /// <see cref="FxLastGoodLimit"/> old) is used; failing that the rate is 1 with
        /// <c>Resolved</c> false, and a valuation that needed it is marked incomplete rather than
        /// recorded at a made-up rate.
        /// </summary>
        internal async Task<(decimal Rate, bool Resolved, string Source)> ResolveRateAsync(string nativeCurrency, CancellationToken ct = default)
        {
            string native = Normalise(nativeCurrency);
            string reporting = Normalise(ReportingCurrency);
            if (string.Equals(native, reporting, StringComparison.OrdinalIgnoreCase)) return (1m, true, "identity");

            // Pence, which London shares are quoted in. No feed prices them; they are a hundredth of a pound.
            if (native == "GBX")
            {
                var pounds = await ResolveRateAsync("GBP", ct);
                return (pounds.Rate * 0.01m, pounds.Resolved, $"{pounds.Source}, pence");
            }

            string key = $"{native}->{reporting}";
            bool haveGood = fxCache.TryGetValue(key, out var cached);
            if (haveGood && DateTime.UtcNow - cached.AsOf < FxFresh) return (cached.Rate, true, cached.Source);

            bool recentlyFailed = fxFailedUtc.TryGetValue(key, out var failedAt) && DateTime.UtcNow - failedAt < FxRetryAfterFailure;
            if (!recentlyFailed)
            {
                try
                {
                    // BTC priced in both currencies gives the cross without another data source.
                    decimal nativeLeg = await FxPrice("BTC" + (native == "USD" ? "USDT" : native), ct);
                    decimal reportingLeg = nativeLeg > 0m ? await FxPrice("BTC" + (reporting == "USD" ? "USDT" : reporting), ct) : 0m;
                    decimal rate = nativeLeg > 0m && reportingLeg > 0m ? CrossRate(nativeLeg, reportingLeg) : 0m;
                    string source = $"BTC cross ({native}->{reporting})";
                    if (rate <= 0m)
                    {
                        rate = await FxPrice($"{native}{reporting}=X", ct);
                        source = $"FX pair {native}{reporting}";
                    }
                    if (rate > 0m)
                    {
                        fxCache[key] = (rate, DateTime.UtcNow, source);
                        fxFailedUtc.TryRemove(key, out _);
                        return (rate, true, source);
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested) { }
                fxFailedUtc[key] = DateTime.UtcNow;
            }

            if (haveGood && DateTime.UtcNow - cached.AsOf < FxLastGoodLimit)
                return (cached.Rate, true, $"{cached.Source}, last good {cached.AsOf:yyyy-MM-dd HH:mm} UTC");
            return (1m, false, $"unresolved ({native}->{reporting})");
        }

        /// <summary>Native-to-reporting rate from BTC's price in each: one native unit is 1/nativeLeg BTC,
        /// worth reportingLeg/nativeLeg in the reporting currency.</summary>
        internal static decimal CrossRate(decimal btcInNative, decimal btcInReporting) => btcInReporting / btcInNative;

        /// <summary>A rate for a line of the valuation; an unresolved rate on real money makes the valuation incomplete.</summary>
        private async Task<decimal> RateForAsync(FirmPortfolioView view, string currency, bool realMoney, CancellationToken ct)
            => (await RateAndSourceForAsync(view, currency, realMoney, ct)).Rate;

        private async Task<(decimal Rate, string Source)> RateAndSourceForAsync(FirmPortfolioView view, string currency, bool realMoney, CancellationToken ct)
        {
            var fx = await ResolveRateAsync(currency, ct);
            if (!fx.Resolved && realMoney)
            {
                view.ValuationComplete = false;
                view.DrawdownUnmeasured = true;
                string warning = $"No {Normalise(currency)}->{Normalise(ReportingCurrency)} rate: {Normalise(currency)} amounts are counted 1:1.";
                if (!view.Warnings.Contains(warning)) view.Warnings.Add(warning);
            }
            return (fx.Rate, fx.Source);
        }

        private static string Normalise(string currency) => RiskPortfolioState.CurrencyKey(currency) switch
        {
            "USDT" or "USDC" or "ZUSD" => "USD",
            "ZGBP" => "GBP",
            "ZEUR" => "EUR",
            var other => other
        };

        private static void Accumulate(Dictionary<string, decimal> map, string key, decimal value)
            => map[key] = (map.TryGetValue(key, out var existing) ? existing : 0m) + value;
    }
}
