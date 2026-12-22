using Newtonsoft.Json;

namespace Omnipotent.Services.KliveLLM.Telemetry
{
    /// <summary>
    /// Stands in for the ledger while there is none: during a start, and for as long as klivellm.db cannot
    /// be opened. Without it every budget read as unspent and the calls made meanwhile were never recorded.
    ///
    /// It answers budgets from the totals the ledger last saved plus what has been called since, so a
    /// budget stops at its limit and not before. Each call goes to a file, one JSON line each, which is
    /// handed to the ledger once that is up.
    /// </summary>
    internal sealed class LlmLedgerStandby
    {
        private const long MaxFileBytes = 256L * 1024 * 1024;

        private sealed class Totals
        {
            public DateTime Day { get; set; }
            public Dictionary<string, LlmUsageSnapshot> Usage { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private readonly object sync = new();
        private readonly string callsPath;
        private readonly string handoverPath;
        private readonly string totalsPath;
        private readonly Action<string> log;
        private readonly Dictionary<string, LlmUsageSnapshot> since = new(StringComparer.OrdinalIgnoreCase);
        private DateTime sinceDay;
        private Totals saved = new();
        private List<long>? handedOver;
        private long lastId;
        private bool fileTrouble;

        /// <summary>What a token without a reported cost or a price counts at, as in <see cref="LlmTelemetry.AssumedPrice"/>.
        /// For budgets only: the call is still kept, and handed over, as unpriced.</summary>
        public LlmPriceEntry AssumedPrice { get; set; } = new() { InputPerMTok = 3, OutputPerMTok = 15 };

        public LlmLedgerStandby(string directory, Action<string>? log = null)
        {
            this.log = log ?? (_ => { });
            Directory.CreateDirectory(directory);
            callsPath = Path.Combine(directory, "unrecorded-calls.jsonl");
            handoverPath = Path.Combine(directory, "unrecorded-calls.handover.jsonl");
            totalsPath = Path.Combine(directory, "budget-totals.json");
            try
            {
                if (File.Exists(totalsPath))
                {
                    var read = JsonConvert.DeserializeObject<Totals>(File.ReadAllText(totalsPath));
                    if (read?.Usage != null)
                        saved = new Totals { Day = read.Day, Usage = new(read.Usage, StringComparer.OrdinalIgnoreCase) };
                }
            }
            catch (Exception ex) { this.log($"KliveLLM: the saved budget totals could not be read ({ex.Message})."); }
            // A run whose ledger never started left its calls here: they are spent all the same.
            foreach (string path in new[] { handoverPath, callsPath })
                try { foreach (var record in Read(path)) Count(record); }
                catch (Exception ex) { this.log($"KliveLLM: {Path.GetFileName(path)} could not be read ({ex.Message})."); }
        }

        /// <summary>What a service or lane has spent today and this month, as far as can be known without the ledger.</summary>
        public LlmUsageSnapshot Usage(string key)
        {
            lock (sync)
            {
                var today = DateTime.UtcNow.Date;
                var before = saved.Usage.TryGetValue(key, out var a) ? AsOf(a, saved.Day, today) : LlmUsageSnapshot.Zero;
                var after = since.TryGetValue(key, out var b) ? AsOf(b, sinceDay, today) : LlmUsageSnapshot.Zero;
                return Sum(before, after);
            }
        }

        public void Record(LlmCallRecord record, LlmPriceBook? book)
        {
            lock (sync)
            {
                // Negative, so it can never be an id the ledger hands out: that is how a hand-over knows its own calls.
                if (record.Id == 0) record.Id = -(lastId = Math.Max(lastId + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 10));
                record.EstimatedCostUsd ??= LlmCosting.CallCost(record, book);
                Count(record);
                try
                {
                    if (new FileInfo(callsPath) is { Exists: true, Length: > MaxFileBytes }) throw new IOException("the file is full");
                    File.AppendAllText(callsPath, JsonConvert.SerializeObject(record, Formatting.None) + "\n");
                }
                catch (Exception ex)
                {
                    if (!fileTrouble) log($"KliveLLM: calls made without the ledger could not be written down ({ex.Message}); budgets still count them.");
                    fileTrouble = true;
                }
            }
        }

        /// <summary>Saves the ledger's totals for the keys that have a budget, for the next time there is no ledger.</summary>
        public void SaveTotals(IEnumerable<string> keys, Func<string, LlmUsageSnapshot> usage)
        {
            lock (sync)
            {
                var next = new Totals { Day = DateTime.UtcNow.Date };
                foreach (string key in keys) next.Usage[key] = usage(key);
                if (next.Day == saved.Day && next.Usage.Count == saved.Usage.Count
                    && next.Usage.All(kv => saved.Usage.TryGetValue(kv.Key, out var old) && old == kv.Value)) return;
                string temp = totalsPath + ".tmp";
                File.WriteAllText(temp, JsonConvert.SerializeObject(next));
                File.Move(temp, totalsPath, overwrite: true);
                saved = next;
            }
        }

        /// <summary>
        /// Hands the calls kept meanwhile to the ledger. The file goes only once every one of them is in the
        /// database, so call it again (the monitor loop does); a hand-over cut off by a restart is finished
        /// by the next one, without booking a call twice. True when nothing is waiting any more.
        /// </summary>
        public bool HandOver(LlmTelemetry ledger)
        {
            lock (sync)
            {
                if (handedOver != null)
                {
                    if (!handedOver.All(id => ledger.Db.GetCall(id) != null)) return false;
                    File.Delete(handoverPath);
                    handedOver = null;
                }
                if (!File.Exists(handoverPath))
                {
                    if (!File.Exists(callsPath)) return true;
                    File.Move(callsPath, handoverPath);
                }
                var records = Read(handoverPath).ToList();
                foreach (var record in records.Where(r => ledger.Db.GetCall(r.Id) == null)) ledger.Enqueue(record);
                handedOver = records.Select(r => r.Id).ToList();
                since.Clear();
                return false;
            }
        }

        private static IEnumerable<LlmCallRecord> Read(string path)
        {
            if (!File.Exists(path)) yield break;
            foreach (string line in File.ReadLines(path))
            {
                LlmCallRecord? record = null;
                // A line cut short by a kill is not a call that can be booked.
                try { record = JsonConvert.DeserializeObject<LlmCallRecord>(line); } catch (JsonException) { }
                if (record is { Id: < 0 }) yield return record;
            }
        }

        private void Count(LlmCallRecord record)
        {
            var today = DateTime.UtcNow.Date;
            if (sinceDay != today)
            {
                foreach (string key in since.Keys.ToList()) since[key] = AsOf(since[key], sinceDay, today);
                sinceDay = today;
            }
            double cost = record.EstimatedCostUsd ?? record.CostUsd
                ?? AssumedPrice.Cost(record.PromptTokens, record.CachedTokens, record.CacheWriteTokens, record.CompletionTokens);
            long tokens = record.PromptTokens + record.CompletionTokens;
            var at = DateTimeOffset.FromUnixTimeMilliseconds(record.EndedMs).UtcDateTime.Date;
            var spent = AsOf(new LlmUsageSnapshot(cost, cost, tokens, tokens), at, today);
            foreach (string key in new[] { record.Service, record.Service + "/" + record.Lane })
                since[key] = Sum(since.TryGetValue(key, out var had) ? had : LlmUsageSnapshot.Zero, spent);
        }

        /// <summary>Totals taken on one day as they stand on another: the day and the month start again from zero.</summary>
        private static LlmUsageSnapshot AsOf(LlmUsageSnapshot totals, DateTime taken, DateTime today)
        {
            if (taken == today) return totals;
            bool sameMonth = taken.Year == today.Year && taken.Month == today.Month;
            return new LlmUsageSnapshot(0, sameMonth ? totals.MonthCostUsd : 0, 0, sameMonth ? totals.MonthTokens : 0);
        }

        private static LlmUsageSnapshot Sum(LlmUsageSnapshot a, LlmUsageSnapshot b)
            => new(a.DayCostUsd + b.DayCostUsd, a.MonthCostUsd + b.MonthCostUsd, a.DayTokens + b.DayTokens, a.MonthTokens + b.MonthTokens);
    }
}
