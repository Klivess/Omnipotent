using System.Collections.Concurrent;
using Newtonsoft.Json;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Keeps one purchase from being counted twice against a Steward's money budget. The same order can
    /// reach the budget by three routes: the press that placed it (charged in code), a repeated press of
    /// the same button, and the agent's own record_money_spend before or after. Amounts themselves live
    /// in <see cref="StewardBudgetLedger"/>; this only remembers which of them are the same purchase,
    /// and which pages already had a notice about a purchase of unknown amount.
    /// Layout: Demiurge/&lt;stewardID&gt;.purchases.json, so a restart between the press and the record is covered.
    /// </summary>
    internal sealed class StewardPurchaseLedger
    {
        internal static readonly TimeSpan SameOrderWindow = TimeSpan.FromMinutes(30);
        internal static readonly TimeSpan RecordedAheadWindow = TimeSpan.FromHours(2);
        internal static readonly TimeSpan RecordLaterWindow = TimeSpan.FromHours(24);
        internal static readonly TimeSpan NoticeWindow = TimeSpan.FromHours(12);

        internal sealed class Entry
        {
            public string AgentID { get; set; } = "";
            /// <summary>Host the press was made on; "" for a bare record_money_spend.</summary>
            public string Site { get; set; } = "";
            public double Usd { get; set; }
            /// <summary>The amount was converted from another currency, so another reading of it may differ.</summary>
            public bool Approximate { get; set; }
            public string Description { get; set; } = "";
            public DateTime AtUtc { get; set; }
            /// <summary>A press on a page was charged or matched; false for a bare record_money_spend.</summary>
            public bool Pressed { get; set; }
            /// <summary>The page confirmed the order, so another press is another purchase.</summary>
            public bool Confirmed { get; set; }
            /// <summary>The agent's own record_money_spend for it has been seen.</summary>
            public bool Recorded { get; set; }
        }

        private sealed class Document
        {
            public List<Entry> Entries { get; set; } = new();
            public Dictionary<string, DateTime> Notices { get; set; } = new(StringComparer.Ordinal);
        }

        private readonly string root;
        private readonly Action<string> log;
        private readonly object gate = new();
        private readonly Dictionary<string, Document> loaded = new(StringComparer.Ordinal);
        private readonly Dictionary<string, double> reserved = new(StringComparer.Ordinal);

        public StewardPurchaseLedger(string root, Action<string> log)
        {
            this.root = root;
            this.log = log;
        }

        private string PathOf(string stewardID) => Path.Combine(root, stewardID + ".purchases.json");

        // ── budget headroom ──

        /// <summary>
        /// Holds an amount against the budget while its press is on the way, so two agents cannot both
        /// spend the last of it. False when it does not fit. The caller releases what it reserved.
        /// </summary>
        public bool TryReserve(string stewardID, double usd, Func<double> remaining, out double available)
        {
            lock (gate)
            {
                double held = reserved.GetValueOrDefault(stewardID);
                available = Math.Max(0, remaining() - held);
                if (usd > available + 0.005) return false;
                reserved[stewardID] = held + usd;
                return true;
            }
        }

        public void Release(string stewardID, double usd)
        {
            lock (gate) reserved[stewardID] = Math.Max(0, reserved.GetValueOrDefault(stewardID) - usd);
        }

        // ── one purchase, one charge ──

        private static bool SameAmount(Entry entry, double usd, bool approximate) =>
            Math.Abs(entry.Usd - usd) <= Math.Max(0.01, (entry.Approximate || approximate ? 0.12 : 0.01) * Math.Max(entry.Usd, usd));

        private static Entry? CountedPress(Document document, string agentID, string site, double usd, bool approximate, DateTime now) =>
            document.Entries.LastOrDefault(e => SameAmount(e, usd, approximate) && (e.Pressed
                ? !e.Confirmed && now - e.AtUtc <= SameOrderWindow && e.Site == site && string.Equals(e.AgentID, agentID, StringComparison.OrdinalIgnoreCase)
                : now - e.AtUtc <= RecordedAheadWindow));

        /// <summary>Whether a press of this amount is already in the budget: a repeat of an order not yet
        /// confirmed, on that site, or one the agent recorded just before placing it.</summary>
        public bool IsCounted(string stewardID, string agentID, string site, double usd, bool approximate, DateTime nowUtc)
        {
            lock (gate) return CountedPress(LoadLocked(stewardID), agentID, site, usd, approximate, nowUtc) != null;
        }

        /// <summary>
        /// Books a press that spent money: runs <paramref name="charge"/> once unless the purchase is
        /// already counted. Returns whether it charged.
        /// </summary>
        public bool Book(string stewardID, string agentID, string site, double usd, bool approximate, bool confirmed,
            string description, DateTime nowUtc, Action charge)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var counted = CountedPress(document, agentID, site, usd, approximate, nowUtc);
                if (counted != null)
                {
                    if (!counted.Pressed)
                    {
                        counted.Pressed = true;
                        counted.Recorded = true;
                        counted.AgentID = agentID;
                        counted.Site = site;
                        counted.AtUtc = nowUtc;
                    }
                    counted.Confirmed |= confirmed;
                    SaveLocked(stewardID, document);
                    return false;
                }
                charge();
                document.Entries.Add(new Entry
                {
                    AgentID = agentID, Site = site, Usd = usd, Approximate = approximate, Description = description,
                    AtUtc = nowUtc, Pressed = true, Confirmed = confirmed,
                });
                SaveLocked(stewardID, document);
                return true;
            }
        }

        /// <summary>The automatic charge an agent's record_money_spend repeats, marked as recorded so a
        /// second record of the same amount is a new purchase; null when there is none.</summary>
        public Entry? ClaimRecorded(string stewardID, double usd, DateTime nowUtc)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var entry = document.Entries.LastOrDefault(e => e.Pressed && !e.Recorded
                    && nowUtc - e.AtUtc <= RecordLaterWindow && SameAmount(e, usd, false));
                if (entry == null) return null;
                entry.Recorded = true;
                SaveLocked(stewardID, document);
                return entry;
            }
        }

        /// <summary>Remembers a spend the agent recorded itself, in case it records before it presses.</summary>
        public void RememberRecorded(string stewardID, string agentID, double usd, string description, DateTime nowUtc)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                document.Entries.Add(new Entry { AgentID = agentID, Usd = usd, Description = description, AtUtc = nowUtc, Recorded = true });
                SaveLocked(stewardID, document);
            }
        }

        /// <summary>True the first time a page is reported in <see cref="NoticeWindow"/>.</summary>
        public bool ShouldNotify(string stewardID, string pageKey, DateTime nowUtc)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                if (document.Notices.TryGetValue(pageKey, out var last) && nowUtc - last < NoticeWindow) return false;
                document.Notices[pageKey] = nowUtc;
                SaveLocked(stewardID, document);
                return true;
            }
        }

        // ── persistence ──

        private Document LoadLocked(string stewardID)
        {
            if (loaded.TryGetValue(stewardID, out var document)) return document;
            string path = PathOf(stewardID);
            document = new Document();
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path); // a locked file throws: it is not an empty one
                try { document = JsonConvert.DeserializeObject<Document>(json) ?? new Document(); }
                catch (JsonException ex)
                {
                    string aside = path + "." + Guid.NewGuid().ToString("N") + ".corrupt";
                    File.Move(path, aside);
                    log($"StewardPurchaseLedger: {path} is unreadable ({ex.Message}); kept as {Path.GetFileName(aside)} and started again.");
                }
            }
            return loaded[stewardID] = document;
        }

        private void SaveLocked(string stewardID, Document document)
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromDays(2);
            document.Entries.RemoveAll(e => e.AtUtc < cutoff);
            foreach (string key in document.Notices.Where(n => n.Value < cutoff).Select(n => n.Key).ToList()) document.Notices.Remove(key);
            string path = PathOf(stewardID);
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(tmp, JsonConvert.SerializeObject(document, Formatting.Indented));
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Memory stays right for this run; only a restart could count a purchase twice.
                log($"StewardPurchaseLedger: could not save {path}: {ex.Message}");
                try { File.Delete(tmp); } catch { }
            }
        }
    }
}
