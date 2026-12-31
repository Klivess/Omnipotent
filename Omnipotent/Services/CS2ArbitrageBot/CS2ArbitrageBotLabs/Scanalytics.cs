using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.CS2ArbitrageBot.CSFloat;
using Omnipotent.Services.CS2ArbitrageBot.Engine;
using Omnipotent.Services.CS2ArbitrageBot.Steam;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using static Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs.CS2LiquidityFinder;

namespace Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs
{
    /// <summary>
    /// The bot's analytics and purchase ledger.
    ///
    /// Storage is bounded. The previous version wrote one indented JSON file (with a full Steam order book)
    /// per CSFloat listing ever evaluated, kept every one in memory, and read them all — synchronously, on
    /// the service thread — before the service registered its routes. After a year of scanning that load
    /// is why /cs2arbitragebot/* answered "Route not found". Now: purchases (small) are kept in full,
    /// evaluations feed a running aggregate, and only notable evaluations are logged (daily JSONL, rotated).
    /// Legacy ScannedComparisons/ScanResults folders are left untouched on disk and never loaded.
    /// </summary>
    public class Scanalytics
    {
        public List<PurchasedListing> AllPurchasedListingsInHistory { get; private set; } = new();
        private readonly object historyLock = new();
        private readonly CS2ArbitrageBot parent;

        private ScanAggregate aggregate = new();
        private bool aggregateDirty;
        private readonly LinkedList<OpportunityEvaluation> recentNotable = new();
        private readonly List<OpportunityEvaluation> pendingNotableLog = new();
        private List<ScanCycleSummary> recentCycles = new();
        private bool cyclesDirty;

        public const int RecentNotableCapacity = 300;
        public const int RecentCycleCapacity = 500;
        public const int NotableLogRetentionDays = 30;
        /// <summary>Evaluations within this distance of a buy threshold are logged in full.</summary>
        public const double NotableRoiMargin = 0.10;

        public Scanalytics(CS2ArbitrageBot parent)
        {
            this.parent = parent;
        }

        private static string LabsDirectory => OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotLabsDirectory);
        private static string AggregatePath => Path.Combine(LabsDirectory, "scan-aggregate.json");
        private static string CyclesPath => Path.Combine(LabsDirectory, "scan-cycles.json");
        private static string NotableDirectory => Path.Combine(LabsDirectory, "NotableEvaluations");

        // ───────────────────────────── Loading ─────────────────────────────

        /// <summary>Loads the small state files. Never touches the legacy per-listing folders.</summary>
        public async Task LoadAsync()
        {
            var unreadable = new ConcurrentBag<(string Path, Exception Error)>();
            var loadedPurchases = await JsonFiles<PurchasedListing>(OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotPurchasedItemsDirectory),
                (path, ex) => unreadable.Add((path, ex)), p => !string.IsNullOrEmpty(p.CSFloatListingID));
            lock (historyLock) AllPurchasedListingsInHistory = loadedPurchases;
            UnreadablePurchases = unreadable.OrderBy(u => u.Path, StringComparer.Ordinal).ToList();

            try
            {
                if (File.Exists(AggregatePath))
                    aggregate = JsonConvert.DeserializeObject<ScanAggregate>(await File.ReadAllTextAsync(AggregatePath)) ?? new ScanAggregate();
            }
            catch (Exception ex) { await parent.ServiceLogError(ex, "Couldn't read the CS2 scan aggregate; starting a new one.", false); }
            try
            {
                if (File.Exists(CyclesPath))
                    recentCycles = JsonConvert.DeserializeObject<List<ScanCycleSummary>>(await File.ReadAllTextAsync(CyclesPath)) ?? new();
            }
            catch (Exception ex) { await parent.ServiceLogError(ex, "Couldn't read the CS2 scan cycle summaries.", false); }
        }

        /// <summary>Purchase files the last load could not read. Their positions are not followed, and "already bought"
        /// does not know them, so the bot tells Klives. The files stay as they are.</summary>
        internal IReadOnlyList<(string Path, Exception Error)> UnreadablePurchases { get; private set; } = Array.Empty<(string, Exception)>();

        /// <summary>One alert for all of them. The key follows the set of files, so another damaged file is a new alert.</summary>
        internal static (string Key, string Message) UnreadablePurchasesAlert(IReadOnlyList<(string Path, Exception Error)> files)
        {
            string names = string.Join("\n", files.Select(f => Path.GetFileName(f.Path)).OrderBy(n => n, StringComparer.Ordinal));
            string key = "unreadable-purchases:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(names)))[..16];
            return (key, $"{files.Count} purchase record(s) can't be read, so the bot does not follow these items and may not know it already bought them. "
                + "The files were left as they are; check them and the CSFloat trades by hand.\n"
                + string.Join("\n", files.Select(f => $"{f.Path}: {f.Error.Message}")));
        }

        /// <summary>
        /// Every item in a folder of JSON files. A file that can't be read, holds nothing or is not
        /// <paramref name="complete"/> is left out and handed to <paramref name="unreadable"/>, which is called from
        /// several threads at once; it never stops the rest from loading.
        /// </summary>
        internal static async Task<List<T>> JsonFiles<T>(string directory, Action<string, Exception> unreadable, Func<T, bool>? complete = null) where T : class
        {
            if (!Directory.Exists(directory)) return new List<T>();
            // Read eight at a time, kept in the folder's order: one after another took 300 s on the server's busy disk.
            string[] files = Directory.GetFiles(directory, "*.json");
            var items = new T?[files.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, files.Length), new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (i, ct) =>
            {
                try
                {
                    var item = JsonConvert.DeserializeObject<T>(await ReadTextAsync(files[i], ct));
                    if (item == null || complete?.Invoke(item) == false) throw new FormatException("The record is empty or incomplete.");
                    items[i] = item;
                }
                catch (Exception ex) { unreadable(files[i], ex); }
            });
            return items.OfType<T>().ToList();
        }

        /// <summary>A file's text. One that is in use at that moment is tried up to three more times.</summary>
        private static async Task<string> ReadTextAsync(string path, CancellationToken ct)
        {
            for (int retries = 0; ; retries++)
            {
                try { return await File.ReadAllTextAsync(path, ct); }
                catch (IOException) when (retries < 3) { await Task.Delay(250, ct); }
            }
        }

        /// <summary>Counts legacy per-listing files (reported on the status route; nothing is read or deleted).</summary>
        public static long CountLegacyFiles(CancellationToken ct)
        {
            long count = 0;
            foreach (string dir in new[] { OmniPaths.GlobalPaths.CS2ArbitrageBotScannedComparisonsDirectory, OmniPaths.GlobalPaths.CS2ArbitrageBotScanResultsDirectory })
            {
                string path = OmniPaths.GetPath(dir);
                if (!Directory.Exists(path)) continue;
                foreach (var _ in Directory.EnumerateFiles(path))
                {
                    if (ct.IsCancellationRequested) return count;
                    count++;
                }
            }
            return count;
        }

        // ───────────────────────────── Evaluations ─────────────────────────────

        public void RecordEvaluation(OpportunityEvaluation evaluation, EvaluationSettings settings)
        {
            lock (historyLock)
            {
                aggregate.Record(evaluation);
                aggregateDirty = true;
                double nearestThreshold = (!settings.AllowSteamExit ? settings.MinimumRelistRoiPercent
                    : !settings.AllowRelistExit ? settings.MinimumSteamRoiPercent
                    : Math.Min(settings.MinimumSteamRoiPercent, settings.MinimumRelistRoiPercent)) / 100.0;
                if (evaluation.ShouldBuy || evaluation.BestRoi >= nearestThreshold - NotableRoiMargin)
                {
                    recentNotable.AddFirst(evaluation);
                    while (recentNotable.Count > RecentNotableCapacity) recentNotable.RemoveLast();
                    pendingNotableLog.Add(evaluation);
                }
            }
        }

        public void RecordModelVerdict(OpportunityEvaluation evaluation)
        {
            lock (historyLock)
            {
                aggregate.RecordModelVerdict(evaluation.ShouldBuy, evaluation.BestRoi, evaluation.EvaluatedAtUtc == default ? DateTime.UtcNow : evaluation.EvaluatedAtUtc);
                aggregateDirty = true;
            }
        }

        public void RecordBlocked(string reason)
        {
            lock (historyLock)
            {
                aggregate.RecordBlocked(reason, DateTime.UtcNow);
                aggregateDirty = true;
            }
        }

        public void RecordPurchaseOutcome(bool purchased)
        {
            lock (historyLock)
            {
                aggregate.RecordPurchaseAttempt(purchased);
                aggregateDirty = true;
            }
        }

        public List<OpportunityEvaluation> RecentNotable(int max = 100)
        {
            lock (historyLock) return recentNotable.Take(max).ToList();
        }

        public void RecordCycle(ScanCycleSummary cycle)
        {
            lock (historyLock)
            {
                recentCycles.Add(cycle);
                if (recentCycles.Count > RecentCycleCapacity) recentCycles.RemoveRange(0, recentCycles.Count - RecentCycleCapacity);
                cyclesDirty = true;
            }
        }

        public List<ScanCycleSummary> RecentCycles(int max = RecentCycleCapacity)
        {
            lock (historyLock) return recentCycles.Skip(Math.Max(0, recentCycles.Count - max)).ToList();
        }

        public ScanAggregate SnapshotAggregate()
        {
            lock (historyLock) return JsonConvert.DeserializeObject<ScanAggregate>(JsonConvert.SerializeObject(aggregate))!;
        }

        public ScannedComparisonAnalytics BuildAnalytics(double conversionCoefficient)
        {
            ScanAggregate copy;
            List<PurchasedListing> purchases;
            lock (historyLock)
            {
                copy = JsonConvert.DeserializeObject<ScanAggregate>(JsonConvert.SerializeObject(aggregate))!;
                purchases = new List<PurchasedListing>(AllPurchasedListingsInHistory);
            }
            return new ScannedComparisonAnalytics(copy, purchases, conversionCoefficient);
        }

        /// <summary>Persists dirty state. Called on a timer and at shutdown.</summary>
        public async Task FlushAsync()
        {
            string? aggregateJson = null, cyclesJson = null;
            List<OpportunityEvaluation> notable;
            lock (historyLock)
            {
                if (aggregateDirty) { aggregateJson = JsonConvert.SerializeObject(aggregate); aggregateDirty = false; }
                if (cyclesDirty) { cyclesJson = JsonConvert.SerializeObject(recentCycles); cyclesDirty = false; }
                notable = new List<OpportunityEvaluation>(pendingNotableLog);
                pendingNotableLog.Clear();
            }
            Directory.CreateDirectory(LabsDirectory);
            if (aggregateJson != null) await parent.GetDataHandler().WriteToFile(AggregatePath, aggregateJson);
            if (cyclesJson != null) await parent.GetDataHandler().WriteToFile(CyclesPath, cyclesJson);
            if (notable.Count > 0)
            {
                Directory.CreateDirectory(NotableDirectory);
                var byDay = notable.GroupBy(e => e.EvaluatedAtUtc.ToString("yyyy-MM-dd"));
                foreach (var day in byDay)
                {
                    var sb = new StringBuilder();
                    foreach (var e in day) sb.AppendLine(JsonConvert.SerializeObject(e, Formatting.None));
                    await parent.GetDataHandler().AppendContentToFile(Path.Combine(NotableDirectory, day.Key + ".jsonl"), sb.ToString());
                }
                PruneNotableLogs();
            }
        }

        private static void PruneNotableLogs()
        {
            try
            {
                DateTime cutoff = DateTime.UtcNow.Date.AddDays(-NotableLogRetentionDays);
                foreach (string file in Directory.EnumerateFiles(NotableDirectory, "*.jsonl"))
                {
                    if (DateTime.TryParse(Path.GetFileNameWithoutExtension(file), out var day) && day < cutoff) File.Delete(file);
                }
            }
            catch { /* best effort */ }
        }

        // ───────────────────────────── Purchases ─────────────────────────────

        public bool HasPurchased(string csfloatListingId)
        {
            lock (historyLock) return AllPurchasedListingsInHistory.Any(p => p.CSFloatListingID == csfloatListingId);
        }

        public List<PurchasedListing> PurchasesSnapshot()
        {
            lock (historyLock) return new List<PurchasedListing>(AllPurchasedListingsInHistory);
        }

        public async Task SavePurchasedListing(PurchasedListing purchasedListing)
        {
            string path = OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotPurchasedItemsDirectory);
            string filename = purchasedListing.ItemMarketHashName + purchasedListing.CSFloatListingID + "id.json";
            filename = string.Join("-", filename.Split(Path.GetInvalidFileNameChars()));
            await parent.GetDataHandler().WriteToFile(Path.Combine(path, filename), JsonConvert.SerializeObject(purchasedListing, Formatting.Indented));
        }

        public async Task UpdatePurchasedListing(PurchasedListing purchasedListing)
        {
            lock (historyLock)
            {
                AllPurchasedListingsInHistory.RemoveAll(k => k.CSFloatListingID == purchasedListing.CSFloatListingID);
                AllPurchasedListingsInHistory.Add(purchasedListing);
            }
            await SavePurchasedListing(purchasedListing);
            parent.QueueAnalyticsRefresh();
        }

        // ───────────────────────────── Balances ─────────────────────────────

        // The daily records are read from disk once and then kept: re-reading 104 small files for every request made
        // /cs2arbitragebot/balanceHistory take p50 1.0 s, p95 19.2 s on the server (30 days to 2026-11-13).
        private List<CSFloatAndSteamBalance>? balanceRecords;
        private readonly SemaphoreSlim balanceLoad = new(1, 1);
        private static string BalanceCopyPath => Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotLabsDirectory), "balance-history.snapshot.json");

        public async Task<List<CSFloatAndSteamBalance>> GetAllLogsOfCSFloatAndSteamBalance()
        {
            var cached = Volatile.Read(ref balanceRecords);
            if (cached != null) lock (historyLock) return new List<CSFloatAndSteamBalance>(cached);
            await balanceLoad.WaitAsync();
            try
            {
                cached = Volatile.Read(ref balanceRecords);
                if (cached == null)
                {
                    // One file with every day in it answers at once; the daily files (139 of them took up to 98 s after a
                    // start, on a busy disk) are then read in the background and replace it.
                    cached = await ReadBalanceCopyAsync(BalanceCopyPath);
                    if (cached != null) _ = Task.Run(RereadBalanceFilesAsync);
                    else cached = await LoadBalanceFilesAsync();
                    Volatile.Write(ref balanceRecords, cached);
                }
            }
            finally { balanceLoad.Release(); }
            lock (historyLock) return new List<CSFloatAndSteamBalance>(cached);
        }

        /// <summary>Every daily balance file, oldest first; also refreshes the one-file copy. Call holding <see cref="balanceLoad"/>.</summary>
        private async Task<List<CSFloatAndSteamBalance>> LoadBalanceFilesAsync()
        {
            var loaded = await JsonFiles<CSFloatAndSteamBalance>(OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotDailyAccountInfoDirectory),
                (path, ex) => _ = parent.ServiceLogError(ex, $"Couldn't read the balance record {Path.GetFileName(path)}; the balance history leaves that day out.", false));
            var records = loaded.OrderBy(b => b.DateTimeOfBalanceRecord).ToList();
            await SaveBalanceCopyAsync(records);
            return records;
        }

        private async Task RereadBalanceFilesAsync()
        {
            await balanceLoad.WaitAsync();
            try { Volatile.Write(ref balanceRecords, await LoadBalanceFilesAsync()); }
            catch (Exception ex) { await parent.ServiceLogError(ex, "Couldn't re-read the daily balance files; the saved copy stays in use.", false); }
            finally { balanceLoad.Release(); }
        }

        /// <summary>The one-file copy, or null when there is none or it can't be read (the daily files are the record).</summary>
        internal static async Task<List<CSFloatAndSteamBalance>?> ReadBalanceCopyAsync(string path)
        {
            try
            {
                if (!File.Exists(path)) return null;
                var saved = JsonConvert.DeserializeObject<List<CSFloatAndSteamBalance>>(await File.ReadAllTextAsync(path));
                return saved is { Count: > 0 } && saved.All(b => b != null) ? saved.OrderBy(b => b.DateTimeOfBalanceRecord).ToList() : null;
            }
            catch { return null; }
        }

        private async Task SaveBalanceCopyAsync(List<CSFloatAndSteamBalance> records)
        {
            string json;
            lock (historyLock) json = JsonConvert.SerializeObject(records);
            try { await parent.GetDataHandler().WriteToFile(BalanceCopyPath, json); }
            catch (Exception ex) { await parent.ServiceLogError(ex, "Couldn't save the balance history copy; the next start reads the daily files.", false); }
        }

        /// <summary>Adds a record to the kept list: one file per day, so a second record that day replaces the first.</summary>
        internal static void MergeBalanceRecord(List<CSFloatAndSteamBalance> records, CSFloatAndSteamBalance record)
        {
            records.RemoveAll(b => b.DateTimeOfBalanceRecord.Date == record.DateTimeOfBalanceRecord.Date);
            records.Add(record);
            records.Sort((a, b) => a.DateTimeOfBalanceRecord.CompareTo(b.DateTimeOfBalanceRecord));
        }

        /// <summary>Records today's balances. A missing Steam balance carries the last known value forward.</summary>
        public async Task RecordAccountInfoAsync()
        {
            var info = new CSFloatAndSteamBalance();
            var account = await parent.csFloatWrapper.GetAccountInformation();
            parent.csfloatAccountInformation = account;
            info.CSFloatUsableBalanceInPounds = account.BalanceInPounds;
            info.CSFloatPendingBalanceInPounds = account.PendingBalanceInPounds;
            info.CSFloatTotalBalanceInPounds = info.CSFloatUsableBalanceInPounds + info.CSFloatPendingBalanceInPounds;
            info.CSFloatProfileStatistics = account.Statistics;
            info.CSFloatFee = account.Fee;
            info.CSFloatWithdrawFee = account.WithdrawFee;

            SteamAPIProfileWrapper.SteamBalance? steam = null;
            try { steam = await parent.steamAPIWrapper.profileWrapper.GetSteamBalance(); }
            catch (Exception ex) { await parent.ServiceLogError(ex, "Steam balance unavailable for the daily record.", false); }
            if (steam is { } s)
            {
                info.SteamUsableBalanceInPounds = s.UsableBalanceInPounds;
                info.SteamPendingBalanceInPounds = s.PendingBalanceInPounds;
            }
            else
            {
                var last = (await GetAllLogsOfCSFloatAndSteamBalance()).LastOrDefault();
                info.SteamUsableBalanceInPounds = last?.SteamUsableBalanceInPounds ?? 0;
                info.SteamPendingBalanceInPounds = last?.SteamPendingBalanceInPounds ?? 0;
                info.SteamBalanceCarriedForward = true;
            }
            info.SteamTotalBalanceInPounds = info.SteamUsableBalanceInPounds + info.SteamPendingBalanceInPounds;
            info.DateTimeOfBalanceRecord = DateTime.Now;

            string path = OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotDailyAccountInfoDirectory);
            string filename = string.Join("-", $"AccountInfo{DateTime.Now:yyyy-MM-dd}.json".Split(Path.GetInvalidFileNameChars()));
            // Under the load's lock: a load that had already passed today's file would otherwise keep a history without this
            // record. (The read of the last record above has let go of it by now.)
            await balanceLoad.WaitAsync();
            try
            {
                await parent.GetDataHandler().WriteToFile(Path.Combine(path, filename), JsonConvert.SerializeObject(info, Formatting.Indented));
                var kept = Volatile.Read(ref balanceRecords);
                if (kept != null)
                {
                    lock (historyLock) MergeBalanceRecord(kept, info);
                    await SaveBalanceCopyAsync(kept);
                }
            }
            finally { balanceLoad.Release(); }
            await parent.ServiceLog($"Recorded account info: £{info.CSFloatUsableBalanceInPounds:F2} CSFloat, £{info.SteamUsableBalanceInPounds:F2} Steam{(info.SteamBalanceCarriedForward ? " (carried forward)" : "")}.");
        }

        public class CSFloatAndSteamBalance
        {
            public double CSFloatUsableBalanceInPounds { get; set; }
            public double CSFloatTotalBalanceInPounds { get; set; }
            public double CSFloatPendingBalanceInPounds { get; set; }
            public double SteamUsableBalanceInPounds { get; set; }
            public double SteamPendingBalanceInPounds { get; set; }
            public double SteamTotalBalanceInPounds { get; set; }
            public bool SteamBalanceCarriedForward { get; set; }

            public DateTime DateTimeOfBalanceRecord { get; set; }
            public CSFloatWrapper.Statistics CSFloatProfileStatistics { get; set; } = new();
            public double CSFloatFee;
            public double CSFloatWithdrawFee;
        }

        // ───────────────────────────── Conversion plan (KM "liquidity plan") ─────────────────────────────

        public class LiquidityPlan
        {
            public DateTime ProductionDateOfLiquiditySearchResultUsed;
            public List<ContainerGap> Top10Gaps = new();
            public Dictionary<string, List<LiquidityPlanBuyTactics>> BuyOrderTacticsAndCorrespondingReturns = new();
            public Dictionary<string, SteamPriceHistoryDataPoint> OptimalPurchasePointsForEachContainerGap = new();
            public string LiquidityPlanDescription = "";
            public double ConversionCoefficientUsed;
            public string ConversionBasis = "";

            public struct LiquidityPlanBuyTactics
            {
                public string ItemMarketHashName;
                public double ReturnCoefficient;
                public double PriceNeededToBuyOnSteam;
                public double PriceNeededToSellOnCSFloat;
                public SteamPriceHistoryDataPoint LastTimeSoldAtThisPriceOrBelow;
            }
        }

        /// <summary>
        /// Turns the conversion model into the plan the KM page and Discord command show: which items to buy
        /// on Steam (and at what price) to carry Steam wallet funds back to CSFloat.
        /// </summary>
        public static LiquidityPlan BuildLiquidityPlan(ConversionModelSnapshot model, IReadOnlyDictionary<string, List<SteamPricePoint>> histories, double gbpPerUsd)
        {
            var plan = new LiquidityPlan
            {
                ProductionDateOfLiquiditySearchResultUsed = model.ComputedAtUtc,
                ConversionCoefficientUsed = model.Coefficient,
                ConversionBasis = model.Basis,
            };
            foreach (var converter in model.Converters.Where(c => c.Coefficient > 0).Take(10))
            {
                histories.TryGetValue(converter.MarketHashName, out var history);
                var points = (history ?? new List<SteamPricePoint>())
                    .Select(p => new SteamPriceHistoryDataPoint { DateTimeRecorded = p.TimeUtc, PriceInPounds = p.MedianPriceGbp, QuantitySold = p.Purchases })
                    .ToList();
                double csfloatSaleCents = converter.CSFloatAverageSaleCents > 0 ? converter.CSFloatAverageSaleCents : converter.CSFloatMinAskCents;
                int csfloatPence = ArbitrageMath.UsdCentsToPenceFloor((long)Math.Floor(csfloatSaleCents), gbpPerUsd);
                double steamPounds = (converter.SteamUnitCostPence > 0 ? converter.SteamUnitCostPence : converter.SteamLowestSellPence) / 100.0;
                var gap = new ContainerGap
                {
                    csfloatContainer = new Container
                    {
                        MarketHashName = converter.MarketHashName,
                        PriceInCents = (int)Math.Round(csfloatSaleCents),
                        PriceInPence = csfloatPence,
                        PriceInPounds = csfloatPence / 100.0,
                        ImageURL = "",
                        containerType = ContainerType.WeaponCase,
                    },
                    steamListing = new SteamAPIWrapper.ItemListing
                    {
                        Name = converter.MarketHashName,
                        CheapestSellOrderPriceInPence = converter.SteamLowestSellPence,
                        CheapestSellOrderPriceInPounds = converter.SteamLowestSellPence / 100.0,
                        HighestBuyOrderPriceInPence = converter.SteamHighestBuyPence,
                        HighestBuyOrderPriceInPounds = converter.SteamHighestBuyPence / 100.0,
                        PriceText = "£" + (converter.SteamLowestSellPence / 100.0).ToString("F2"),
                        ListingURL = "https://steamcommunity.com/market/listings/730/" + Uri.EscapeDataString(converter.MarketHashName),
                        SellListings = converter.SteamSellOrderCount.ToString(),
                    },
                    ReturnCoefficientFromSteamtoCSFloat = steamPounds > 0 ? (csfloatPence / 100.0) / steamPounds : 0,
                    ReturnCoefficientFromSteamToCSFloatTaxIncluded = converter.Coefficient,
                    priceHistory = points.Where(p => p.DateTimeRecorded >= DateTime.UtcNow.AddDays(-14)).ToList(),
                    IdealCSFloatSellPriceInCents = (int)Math.Round(csfloatSaleCents),
                    IdealCSFloatSellPriceInPence = csfloatPence,
                    IdealCSFloatSellPriceInPounds = csfloatPence / 100.0,
                    // Buying with a buy order one penny over the current best one is usually filled within days.
                    IdealPriceToPurchaseOnSteamInPounds = converter.SteamHighestBuyPence > 0 ? (converter.SteamHighestBuyPence + 1) / 100.0 : steamPounds,
                };
                gap.IdealReturnCoefficientFromSteamtoCSFloat = gap.IdealPriceToPurchaseOnSteamInPounds > 0 ? gap.csfloatContainer.PriceInPounds / gap.IdealPriceToPurchaseOnSteamInPounds : 0;
                gap.IdealReturnCoefficientFromSteamToCSFloatTaxIncluded = gap.IdealReturnCoefficientFromSteamtoCSFloat * 0.98;
                plan.Top10Gaps.Add(gap);

                var tactics = new List<LiquidityPlan.LiquidityPlanBuyTactics>();
                for (int i = 84; i < 100; i++)
                {
                    double coefficient = i / 100.0;
                    double buyAt = gap.csfloatContainer.PriceInPounds * 0.98 / coefficient;
                    var match = points.Where(p => p.PriceInPounds <= buyAt).OrderByDescending(p => p.DateTimeRecorded).FirstOrDefault();
                    tactics.Add(new LiquidityPlan.LiquidityPlanBuyTactics
                    {
                        ItemMarketHashName = converter.MarketHashName,
                        ReturnCoefficient = coefficient,
                        PriceNeededToBuyOnSteam = buyAt,
                        PriceNeededToSellOnCSFloat = gap.csfloatContainer.PriceInPounds,
                        LastTimeSoldAtThisPriceOrBelow = match,
                    });
                }
                plan.BuyOrderTacticsAndCorrespondingReturns[converter.MarketHashName] = tactics;
            }
            plan.OptimalPurchasePointsForEachContainerGap = GetOptimalPurchasePoints(plan);

            var sb = new StringBuilder();
            sb.AppendLine($"Steam→CSFloat conversion coefficient: {model.Coefficient:P1} ({model.Basis}).");
            foreach (var gap in plan.Top10Gaps.Take(5))
            {
                sb.AppendLine($"Item: {gap.csfloatContainer.MarketHashName} — buy on Steam at ≤ £{gap.IdealPriceToPurchaseOnSteamInPounds:F2}, sell on CSFloat at ~£{gap.csfloatContainer.PriceInPounds:F2} " +
                              $"(returns {gap.ReturnCoefficientFromSteamToCSFloatTaxIncluded:P0} buying at the ask, {gap.IdealReturnCoefficientFromSteamToCSFloatTaxIncluded:P0} via buy order).");
            }
            sb.AppendLine("Steam holds Market purchases for 7 days before they can be traded to a CSFloat buyer, and the CSFloat sale then pays out " +
                          "after the buyer's own 7-day protection: allow ~15 days from wallet to spendable CSFloat cash. The coefficient above is at " +
                          "prices expected after the hold; prefer converters that sell daily, so the hold is the only wait.");
            plan.LiquidityPlanDescription = sb.ToString().TrimEnd();
            return plan;
        }

        public static Dictionary<string, SteamPriceHistoryDataPoint> GetOptimalPurchasePoints(LiquidityPlan plan)
        {
            var optimalPoints = new Dictionary<string, SteamPriceHistoryDataPoint>();
            var now = DateTime.UtcNow;
            foreach (var kvp in plan.BuyOrderTacticsAndCorrespondingReturns)
            {
                var scored = kvp.Value
                    .Where(t => t.LastTimeSoldAtThisPriceOrBelow.DateTimeRecorded != default)
                    .Select(t =>
                    {
                        var daysSince = (now - t.LastTimeSoldAtThisPriceOrBelow.DateTimeRecorded).TotalDays;
                        double score = (t.ReturnCoefficient * t.LastTimeSoldAtThisPriceOrBelow.QuantitySold) / (1.0 + daysSince);
                        return new { DataPoint = t.LastTimeSoldAtThisPriceOrBelow, Score = score, Age = daysSince };
                    })
                    .ToList();
                var recent = scored.Where(x => x.Age <= 7).ToList();
                var candidates = recent.Any() ? recent : scored;
                if (candidates.Any()) optimalPoints[kvp.Key] = candidates.OrderByDescending(x => x.Score).First().DataPoint;
            }
            return optimalPoints;
        }

        /// <summary>Kept for callers of the old API: the current model coefficient (no disk I/O any more).</summary>
        public Task<double> ExpectedSteamToCSFloatConversionPercentage() => Task.FromResult(parent.CurrentConversionCoefficient);

        // ───────────────────────────── Data shapes ─────────────────────────────

        /// <summary>Strategy stages. Values are persisted and shown by the KM site — only ever append.</summary>
        public enum StrategicStages
        {
            WaitingForCSFloatSellerToAcceptSale,
            WaitingForCSFloatTradeToBeSent,
            WaitingForCSFloatTradeToBeAccepted,
            JustRetrieved,
            WaitingForMarketSaleOnSteam,
            WaitingForConversionItemsToPurchase,
            WaitingForConversionItemsToSell,
            StrategyCompleted,
            /// <summary>The CSFloat trade was cancelled or failed; the purchase was refunded.</summary>
            TradeCancelled,
            /// <summary>Relisted on CSFloat after trade protection; waiting for a buyer.</summary>
            WaitingForCSFloatResale,
            /// <summary>The unit left the inventory without the bot selling it (sold or moved by hand); closed with no recorded result.</summary>
            LeftInventory,
        }

        public class PurchasedListing
        {
            public ScannedComparison comparison = null!;
            public string CSFloatListingID = "";
            public int ExpectedAbsoluteProfitInPence;
            public float ExpectedAbsoluteProfitInPounds;
            public float ExpectedProfitPercentage;

            public float ActualProfitPercentage;
            public float ActualAbsoluteProfitInPounds;
            public float ActualAbsoluteProfitInPence;

            public DateTime TimeOfPurchase;
            public DateTime TimeOfSellerToAcceptSale;
            public DateTime TimeOfSellerToSendTradeOffer;
            public DateTime TimeOfItemRetrieval;
            public DateTime PredictedTimeToBeResoldOnSteam;
            public DateTime ActualTimeResoldOnSteam;
            public DateTime TimeOfConvertToRealFunds;
            public DateTime TimeOfCollectedRevenue;

            public string CSFloatToSteamTradeOfferLink = "";

            public float ItemFloatValue;
            public string ItemMarketHashName = "";

            public float ActualSalePriceOnSteam;

            public StrategicStages CurrentStrategicStage;

            // ── v2 fields (absent in old files → defaults) ──
            /// <summary>"SteamMarket" or "CSFloatRelist" — the exit chosen at purchase time.</summary>
            public string PlannedExit = nameof(ExitRoute.SteamMarket);
            public int PurchasePriceCents;
            public int PurchaseCostPence;
            public int ExpectedNetCashPence;
            public double ConversionCoefficientAtPurchase;
            public string PurchaseSource = "";
            public string LastTradeState = "";
            public int SaleAttempts;
            public DateTime LastSaleAttemptUtc;
            public string CSFloatResaleListingID = "";
            public int CSFloatResalePriceCents;
            public string Notes = "";

            // ── v3 fields: the exit model (absent in old files → defaults) ──
            /// <summary>The exit plan made at purchase, with its forecasts for when the item becomes tradable.</summary>
            public ExitDecision? PurchasePlan;
            /// <summary>Exit decisions since (the sale decision, listing reviews), oldest first; bounded.</summary>
            public List<ExitDecision> ExitHistory = new();
            /// <summary>CSFloat's value for this unit at purchase (float-adjusted), USD cents, and that ÷ the item's base value.</summary>
            public int AnchorCentsAtPurchase;
            public double AnchorFloatFactor = 1;
            public DateTime ListedOnCSFloatAtUtc;
            /// <summary>
            /// No-sale evidence at the current price: sales the model expected by now without one happening (Σ time ÷
            /// expected days). A re-price carries over only the part that bears on the new price.
            /// </summary>
            public double RelistModelExposure;
            /// <summary>The same, accumulated over the whole relist and never reduced (the track record calibrates on it).</summary>
            public double RelistTotalExposure;
            public DateTime RelistExposureUpdatedUtc;
            /// <summary>
            /// How much of <see cref="RelistTotalExposure"/> the listing had when CSFloat last showed it as live, and when
            /// that was. Unsold time after it is only assumed: a listing found gone goes back to this figure.
            /// </summary>
            public double RelistConfirmedExposure;
            public DateTime RelistConfirmedLiveUtc;
            /// <summary>Expected days to sell (base model) of the current listing price; exposure accrues against it.</summary>
            public double RelistBaseDaysToSell;
            public int RelistRepriceCount;
            public DateTime LastRelistChangeUtc;
            /// <summary>When a buyer bought the relisted item (the trade still has to be sent and verified).</summary>
            public DateTime ResaleSoldAtUtc;
            public DateTime NextExitReviewUtc;
            /// <summary>Sale decisions postponed because the market data to make them was unavailable.</summary>
            public int SaleDeferrals;
            public DateTime SaleDeferredUntilUtc;

            // ── v4 fields: sale failures (absent in old files → defaults) ──
            /// <summary>Why the last counted sale attempt failed ("" after a sale); shown when the position stops being sold automatically.</summary>
            public string LastSaleFailure = "";
            /// <summary>Since when the sale has been waiting for the bot's Steam login to work again (default when not waiting).</summary>
            public DateTime WaitingForSteamLoginSinceUtc;
            /// <summary>Since when CSFloat or Steam has failed (server error, no answer) instead of answering this sale; default once one answers.</summary>
            public DateTime SaleOutageSinceUtc;
            /// <summary>The last try that outage stopped. A long gap after it means the sale was waiting for something else since.</summary>
            public DateTime SaleOutageLastUtc;
            /// <summary>When Klives was told that outage goes on, so he is told once.</summary>
            public DateTime SaleOutageAlertedUtc;
            /// <summary>When Klives was told this position is no longer sold automatically — persisted, so a restart doesn't tell him again.</summary>
            public DateTime ManualAttentionAlertedUtc;
            /// <summary>When an inventory check first found no unit for this position (default while it is there); a second miss closes it.</summary>
            public DateTime MissingFromInventorySinceUtc;

            // ── v5 fields: the bot sends the sold item itself (absent in old files → defaults) ──
            /// <summary>The CSFloat sale <see cref="ResaleSoldAtUtc"/> belongs to: the same listing can be sold again after a cancelled sale.</summary>
            public string ResaleTradeId = "";
            /// <summary>The CSFloat sale the bot is delivering, its item and its buyer; saved before anything is sent, so a restart can't send twice.</summary>
            public string DeliveryTradeId = "";
            public string DeliveryAssetId = "";
            public string DeliveryBuyerSteamId = "";
            /// <summary>The Steam trade offer for it ("" until Steam has given one).</summary>
            public string DeliveryOfferId = "";
            /// <summary>False for an offer the bot found rather than made: it may be one Klives sent by hand.</summary>
            public bool DeliveryOfferMadeByBot;
            /// <summary>The bot has asked Steam itself to confirm the offer (Klives is told of each).</summary>
            public bool DeliveryConfirmedByBot;
            /// <summary>The last message Klives got about the confirmation: "" (none), "asked" or "done".</summary>
            public string DeliveryTold = "";
            public int DeliveryAttempts;
            public DateTime DeliveryLastAttemptUtc;
            /// <summary>When the offer was confirmed (it is with the buyer), and when the buyer accepted it.</summary>
            public DateTime DeliveryConfirmedUtc;
            public DateTime DeliveryAcceptedUtc;
            public DateTime DeliveryReportedUtc;
            /// <summary>Since when Steam has shown nothing of a cancelled sale's offer although its id is known.</summary>
            public DateTime DeliveryUnseenSinceUtc;
            /// <summary>What is stopping the delivery right now ("" when nothing is).</summary>
            public string DeliveryProblem = "";
            /// <summary>The CSFloat sale that problem belongs to: it says nothing about the next one.</summary>
            public string DeliveryProblemSaleId = "";
            /// <summary>The last sale the bot agreed to cancel; its trade offer was taken back before that.</summary>
            public string DeliveryCancelledSaleId = "";
            /// <summary>What a person can do about it.</summary>
            public Engine.DeliveryHelp DeliveryHelp;
            /// <summary>The cancelled sale after which CSFloat was asked whether the listing is still up.</summary>
            public string RelistCheckedAfterTradeId = "";
            /// <summary>CSFloat showed the relist as sold without a trade; Klives hears if the next look finds the same.</summary>
            public bool RelistSoldUnseenAlertDue;

            public void RecordExitDecision(ExitDecision decision)
            {
                ExitHistory ??= new List<ExitDecision>();
                ExitHistory.Add(decision);
                if (ExitHistory.Count > 40) ExitHistory.RemoveRange(1, ExitHistory.Count - 40); // keep the first (the sale decision) for calibration
            }
        }

        /// <summary>A CSFloat listing paired with Steam data at evaluation time (persisted inside purchases).</summary>
        public class ScannedComparison
        {
            public string ItemMarketHashName = "";
            public string PriceTextCSFloat = "";
            public string PriceTextSteamMarket = "";
            public double RawArbitrageGain;
            public double ArbitrageGainAfterSteamTax;
            public double PredictedOverallArbitrageGain;
            public string CSFloatURL = "";
            public string SteamListingURL = "";
            public CSFloatWrapper.ItemListing CSFloatListing;
            public SteamAPIWrapper.ItemListing SteamListing;
            public DateTime LastUpdate;

            [JsonConstructor]
            public ScannedComparison() { }

            public ScannedComparison(CSFloatWrapper.ItemListing csfloatListing, SteamAPIWrapper.ItemListing steamListing, DateTime lastUpdate, double expectedConversionCoeff)
            {
                ItemMarketHashName = csfloatListing.ItemMarketHashName;
                PriceTextCSFloat = csfloatListing.PriceText;
                PriceTextSteamMarket = steamListing.PriceText;
                double cost = Math.Max(0.01, csfloatListing.PriceInPounds);
                double receives = ArbitrageMath.SteamSellerReceives(steamListing.HighestBuyOrderPriceInPence) / 100.0;
                RawArbitrageGain = steamListing.HighestBuyOrderPriceInPounds / cost;
                ArbitrageGainAfterSteamTax = receives / cost;
                PredictedOverallArbitrageGain = receives * expectedConversionCoeff / cost;
                CSFloatURL = csfloatListing.ListingURL;
                SteamListingURL = steamListing.ListingURL;
                CSFloatListing = csfloatListing;
                SteamListing = steamListing;
                LastUpdate = lastUpdate;
            }

            public static ScannedComparison FromEvaluation(CSFloatListing listing, SteamOrderBook? book, OpportunityEvaluation evaluation, double gbpPerUsd)
            {
                var csfloat = CSFloatWrapper.ToLegacyItemListing(listing, gbpPerUsd);
                var steam = SteamAPIWrapper.ItemListing.FromOrderBook(book, listing.MarketHashName, listing.ImageUrl);
                var comparison = new ScannedComparison(csfloat, steam, evaluation.EvaluatedAtUtc, evaluation.ConversionCoefficient);
                comparison.PredictedOverallArbitrageGain = 1 + evaluation.BestRoi;
                return comparison;
            }
        }

        /// <summary>One feed poll / sweep / structural pass, for the scanresults route.</summary>
        public class ScanCycleSummary
        {
            public DateTime StartedUtc { get; set; }
            public double DurationMs { get; set; }
            public string Strategy { get; set; } = "";
            public int ListingsReturned { get; set; }
            public int NewListings { get; set; }
            public int Evaluated { get; set; }
            public int SteamLookups { get; set; }
            public int Prefiltered { get; set; }
            /// <summary>Skipped because the exit model already rejected the listing at this price.</summary>
            public int AlreadyRejected { get; set; }
            public int Opportunities { get; set; }
            public int Purchased { get; set; }
            public int Errors { get; set; }
            public bool CoverageGap { get; set; }
            public double BestRoi { get; set; }
            public string? BestItem { get; set; }
            public string? Note { get; set; }
        }

        /// <summary>Running totals behind the KM analytics page. O(1) memory regardless of history length.</summary>
        public class ScanAggregate
        {
            public int Version { get; set; } = 2;
            public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
            public long TotalEvaluated { get; set; }
            public long[] BucketCounts { get; set; } = new long[5];
            public double[] BucketSteamPriceSums { get; set; } = new double[5];
            public long PositiveCount { get; set; }
            public long NegativeCount { get; set; }
            public double ProfitableFloatSum { get; set; }
            public long ProfitableFloatCount { get; set; }
            public double ProfitablePriceSum { get; set; }
            public double ProfitableGainSum { get; set; }
            public double UnprofitableFloatSum { get; set; }
            public long UnprofitableFloatCount { get; set; }
            public double UnprofitablePriceSum { get; set; }
            public double? HighestRoi { get; set; }
            public string HighestRoiItem { get; set; } = "None";
            public DateTime? HighestRoiAtUtc { get; set; }
            public long QualifiedOpportunities { get; set; }
            /// <summary>Sum of ln(1+ROI) over qualified opportunities (compounded expected return).</summary>
            public double QualifiedLogReturnSum { get; set; }
            public long PurchaseAttempts { get; set; }
            public long Purchases { get; set; }
            public long SteamExitBest { get; set; }
            public long RelistExitBest { get; set; }
            // ── The exit model's verdicts (counted from 2026-11-13) ──
            // "Qualified" is the quick screen's verdict, taken before the exit model looks: live, 4,543 "qualified" and
            // 174 on 13 Nov alone, with nothing bought since 9 Oct, because the model rejected every one. These count
            // what happened next, so the page can show the whole funnel.
            public long ModelChecked { get; set; }
            public long ModelConfirmed { get; set; }
            /// <summary>Confirmed by the model but not bought (purchasing off, balance, limits…).</summary>
            public long Blocked { get; set; }
            public Dictionary<string, long> BlockReasons { get; set; } = new();
            /// <summary>When the exit-model counters started (absent on aggregates written before then).</summary>
            public DateTime? FunnelSinceUtc { get; set; }
            public Dictionary<string, DailyCounts> Daily { get; set; } = new();

            public class DailyCounts
            {
                public long Evaluated { get; set; }
                /// <summary>Passed the quick screen (before the exit model).</summary>
                public long Qualified { get; set; }
                public long Purchased { get; set; }
                public double BestRoi { get; set; } = -1;
                public long ModelChecked { get; set; }
                public long ModelConfirmed { get; set; }
                public long Blocked { get; set; }
                /// <summary>Best value the exit model gave any listing that day (null before it ran that day).</summary>
                public double? BestModelRoi { get; set; }
            }

            /// <summary>Short, countable key for why a confirmed opportunity was not bought.</summary>
            public static string BlockReasonKey(string reason)
            {
                if (string.IsNullOrWhiteSpace(reason)) return "other";
                string r = reason.ToLowerInvariant();
                if (r.StartsWith("purchasing is disabled")) return "buying off";
                if (r.StartsWith("already holding")) return "holding the limit";
                if (r.StartsWith("daily spend limit")) return "daily limit";
                if (r.Contains("balance unknown")) return "balance unknown";
                if (r.StartsWith("insufficient csfloat balance")) return "not enough balance";
                if (r.StartsWith("above the per-item cap")) return "per-item cap";
                if (r.StartsWith("purchase rejected")) return "CSFloat refused";
                return "other";
            }

            /// <summary>The exit model ran on a screen-passer: confirmed (worth buying) or not.</summary>
            public void RecordModelVerdict(bool confirmed, double modelRoi, DateTime atUtc)
            {
                FunnelSinceUtc ??= atUtc;
                ModelChecked++;
                var day = Day(atUtc);
                day.ModelChecked++;
                if (double.IsFinite(modelRoi) && (day.BestModelRoi == null || modelRoi > day.BestModelRoi)) day.BestModelRoi = modelRoi;
                if (!confirmed) return;
                ModelConfirmed++;
                day.ModelConfirmed++;
            }

            /// <summary>A model-confirmed opportunity that was not bought, and why.</summary>
            public void RecordBlocked(string reason, DateTime atUtc)
            {
                FunnelSinceUtc ??= atUtc;
                Blocked++;
                Day(atUtc).Blocked++;
                string key = BlockReasonKey(reason);
                BlockReasons[key] = (BlockReasons.TryGetValue(key, out long n) ? n : 0) + 1;
            }

            public static int BucketOf(double roi) => roi < 0 ? 0 : roi < 0.05 ? 1 : roi < 0.10 ? 2 : roi < 0.20 ? 3 : 4;

            public void Record(OpportunityEvaluation e)
            {
                bool available = e.Steam.Available || e.Relist.Available;
                double roi = available ? e.BestRoi : -1;
                TotalEvaluated++;
                int bucket = BucketOf(roi);
                BucketCounts[bucket]++;
                BucketSteamPriceSums[bucket] += e.SteamHighestBuyOrderPence / 100.0;
                double pricePounds = e.CostPence / 100.0;
                if (roi > 0)
                {
                    PositiveCount++;
                    ProfitablePriceSum += pricePounds;
                    ProfitableGainSum += 1 + roi;
                    if (e.FloatValue is double f) { ProfitableFloatSum += f; ProfitableFloatCount++; }
                }
                else
                {
                    NegativeCount++;
                    UnprofitablePriceSum += pricePounds;
                    if (e.FloatValue is double f) { UnprofitableFloatSum += f; UnprofitableFloatCount++; }
                }
                if (available && (HighestRoi == null || roi > HighestRoi))
                {
                    HighestRoi = roi;
                    HighestRoiItem = e.MarketHashName;
                    HighestRoiAtUtc = e.EvaluatedAtUtc;
                }
                if (e.ShouldBuy)
                {
                    QualifiedOpportunities++;
                    QualifiedLogReturnSum += Math.Log(1 + Math.Max(-0.99, roi));
                    if (e.BestRoute == ExitRoute.SteamMarket) SteamExitBest++;
                    if (e.BestRoute == ExitRoute.CSFloatRelist) RelistExitBest++;
                }
                var day = Day(e.EvaluatedAtUtc);
                day.Evaluated++;
                if (e.ShouldBuy) day.Qualified++;
                if (available && roi > day.BestRoi) day.BestRoi = roi;
            }

            public void RecordPurchaseAttempt(bool purchased)
            {
                PurchaseAttempts++;
                if (purchased)
                {
                    Purchases++;
                    Day(DateTime.UtcNow).Purchased++;
                }
            }

            private DailyCounts Day(DateTime utc)
            {
                string key = utc.ToString("yyyy-MM-dd");
                if (!Daily.TryGetValue(key, out var counts))
                {
                    counts = new DailyCounts();
                    Daily[key] = counts;
                    if (Daily.Count > 90)
                        foreach (var old in Daily.Keys.OrderBy(k => k).Take(Daily.Count - 90).ToList()) Daily.Remove(old);
                }
                return counts;
            }
        }

        /// <summary>The KM website's analytics DTO (field names are its contract).</summary>
        public class ScannedComparisonAnalytics
        {
            public int NumberOfListingsBelow0PercentGain { get; set; }
            public double MeanPriceOfListingsBelow0PercentGain { get; set; }
            public int NumberOfListingsBetween0And5PercentGain { get; set; }
            public double MeanPriceOfListingsBetween0And5PercentGain { get; set; }
            public int NumberOfListingsBetween5And10PercentGain { get; set; }
            public double MeanPriceOfListingsBetween5And10PercentGain { get; set; }
            public int NumberOfListingsBetween10And20PercentGain { get; set; }
            public double MeanPriceOfListingsBetween10And20PercentGain { get; set; }
            public int NumberOfListingsAbove20PercentGain { get; set; }
            public double MeanPriceOfListingsAbove20PercentGain { get; set; }
            public int TotalListingsScanned { get; set; }

            public double HighestPredictedGainFoundSoFar { get; set; }
            public string NameOfItemWithHighestPredictedGain { get; set; } = "None";
            public int CountListingsWithPositiveGain { get; set; }
            public int CountListingsWithNegativeGain { get; set; }
            public double PercentageChanceOfFindingPositiveGainListing { get; set; }
            public double MeanFloatValueOfProfitableListings { get; set; }
            public double MeanPriceOfProfitableListings { get; set; }
            public double MeanPriceOfUnprofitableListings { get; set; }
            public double MeanFloatValueOfUnprofitableListings { get; set; }

            public double MeanGainOfProfitableListings;

            /// <summary>Compounded expected return of every qualifying opportunity, in percent.</summary>
            public float TotalExpectedProfitPercent { get; set; }

            public DateTime FirstListingDateRecorded { get; set; }

            public DateTime AnalyticsGeneratedAt;

            public List<PurchasedListing> AllPurchasedItems = new();
            public List<TimeSpan> TimeTakenToPurchaseAllPurchasedItems = new();

            public double CurrentExpectedReturnCoefficientOfSteamToCSFloat;

            // v2 additions
            public long QualifiedOpportunities { get; set; }
            public long PurchaseAttempts { get; set; }
            public long Purchases { get; set; }
            public Dictionary<string, ScanAggregate.DailyCounts> Daily { get; set; } = new();
            // v3: what the exit model said about screen-passers, and why confirmed ones were not bought
            public long ModelChecked { get; set; }
            public long ModelConfirmed { get; set; }
            public long Blocked { get; set; }
            public Dictionary<string, long> BlockReasons { get; set; } = new();
            public DateTime? FunnelSinceUtc { get; set; }

            [JsonConstructor]
            public ScannedComparisonAnalytics() { }

            /// <summary>Legacy constructor (tests and old callers) over raw comparisons.</summary>
            public ScannedComparisonAnalytics(List<ScannedComparison> data, List<PurchasedListing> purchasedListings, double currentExpectedReturnCoefficientOfSteamToCSFloat)
            {
                var aggregate = new ScanAggregate();
                foreach (var c in data)
                {
                    aggregate.Record(new OpportunityEvaluation
                    {
                        MarketHashName = c.ItemMarketHashName,
                        BestRoi = c.PredictedOverallArbitrageGain - 1,
                        CostPence = c.CSFloatListing.PriceInPence,
                        FloatValue = c.CSFloatListing.FloatValue,
                        SteamHighestBuyOrderPence = c.SteamListing.HighestBuyOrderPriceInPence,
                        EvaluatedAtUtc = c.LastUpdate,
                        Steam = new ExitEstimate { Available = true, Route = ExitRoute.SteamMarket, Roi = c.PredictedOverallArbitrageGain - 1 },
                    });
                }
                if (data.Count > 0) aggregate.StartedUtc = data.Min(c => c.LastUpdate);
                Fill(aggregate, purchasedListings, currentExpectedReturnCoefficientOfSteamToCSFloat, data.Count == 0);
            }

            public ScannedComparisonAnalytics(ScanAggregate aggregate, List<PurchasedListing> purchasedListings, double currentExpectedReturnCoefficientOfSteamToCSFloat)
            {
                Fill(aggregate, purchasedListings, currentExpectedReturnCoefficientOfSteamToCSFloat, aggregate.TotalEvaluated == 0);
            }

            private void Fill(ScanAggregate a, List<PurchasedListing> purchasedListings, double coefficient, bool empty)
            {
                double Mean(double sum, long count) => count > 0 ? sum / count : 0;
                NumberOfListingsBelow0PercentGain = (int)a.BucketCounts[0];
                NumberOfListingsBetween0And5PercentGain = (int)a.BucketCounts[1];
                NumberOfListingsBetween5And10PercentGain = (int)a.BucketCounts[2];
                NumberOfListingsBetween10And20PercentGain = (int)a.BucketCounts[3];
                NumberOfListingsAbove20PercentGain = (int)a.BucketCounts[4];
                MeanPriceOfListingsBelow0PercentGain = Mean(a.BucketSteamPriceSums[0], a.BucketCounts[0]);
                MeanPriceOfListingsBetween0And5PercentGain = Mean(a.BucketSteamPriceSums[1], a.BucketCounts[1]);
                MeanPriceOfListingsBetween5And10PercentGain = Mean(a.BucketSteamPriceSums[2], a.BucketCounts[2]);
                MeanPriceOfListingsBetween10And20PercentGain = Mean(a.BucketSteamPriceSums[3], a.BucketCounts[3]);
                MeanPriceOfListingsAbove20PercentGain = Mean(a.BucketSteamPriceSums[4], a.BucketCounts[4]);
                TotalListingsScanned = (int)Math.Min(int.MaxValue, a.TotalEvaluated);

                if (empty)
                {
                    HighestPredictedGainFoundSoFar = 0;
                    NameOfItemWithHighestPredictedGain = "None";
                    FirstListingDateRecorded = default;
                }
                else
                {
                    HighestPredictedGainFoundSoFar = a.HighestRoi is double best ? 1 + best : 0;
                    NameOfItemWithHighestPredictedGain = a.HighestRoiItem;
                    FirstListingDateRecorded = a.StartedUtc;
                }
                CountListingsWithPositiveGain = (int)Math.Min(int.MaxValue, a.PositiveCount);
                CountListingsWithNegativeGain = (int)Math.Min(int.MaxValue, a.NegativeCount);
                PercentageChanceOfFindingPositiveGainListing = a.TotalEvaluated > 0 ? a.PositiveCount * 100.0 / a.TotalEvaluated : 0;
                MeanFloatValueOfProfitableListings = Mean(a.ProfitableFloatSum, a.ProfitableFloatCount);
                MeanPriceOfProfitableListings = Mean(a.ProfitablePriceSum, a.PositiveCount);
                MeanGainOfProfitableListings = Mean(a.ProfitableGainSum, a.PositiveCount);
                MeanFloatValueOfUnprofitableListings = Mean(a.UnprofitableFloatSum, a.UnprofitableFloatCount);
                MeanPriceOfUnprofitableListings = Mean(a.UnprofitablePriceSum, a.NegativeCount);
                TotalExpectedProfitPercent = (float)((Math.Exp(Math.Min(50, a.QualifiedLogReturnSum)) - 1) * 100);
                AnalyticsGeneratedAt = DateTime.Now;
                AllPurchasedItems = purchasedListings;
                CurrentExpectedReturnCoefficientOfSteamToCSFloat = coefficient;
                QualifiedOpportunities = a.QualifiedOpportunities;
                PurchaseAttempts = a.PurchaseAttempts;
                Purchases = a.Purchases;
                Daily = a.Daily;
                ModelChecked = a.ModelChecked;
                ModelConfirmed = a.ModelConfirmed;
                Blocked = a.Blocked;
                BlockReasons = a.BlockReasons;
                FunnelSinceUtc = a.FunnelSinceUtc;
                TimeTakenToPurchaseAllPurchasedItems = purchasedListings
                    .Where(p => p.comparison != null && p.comparison.CSFloatListing.DateTimeListingCreated != default && p.TimeOfPurchase != default)
                    .Select(p => p.TimeOfPurchase.ToUniversalTime() - p.comparison.CSFloatListing.DateTimeListingCreated.ToUniversalTime())
                    .ToList();
            }
        }
    }
}
