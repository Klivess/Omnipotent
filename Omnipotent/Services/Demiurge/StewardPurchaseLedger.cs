using System.Collections.Concurrent;
using Newtonsoft.Json;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Keeps one purchase from being counted twice against a Steward's money budget. The same order can
    /// reach the budget by three routes: the press that placed it (charged in code), a repeated press of
    /// the same button, and the agent's own record_money_spend before or after. Amounts themselves live
    /// in <see cref="StewardBudgetLedger"/>; this only remembers which of them are the same purchase,
    /// which presses do not seem to have placed their order yet and so are not charged, and which pages
    /// already had a notice about a purchase of unknown amount. A charge cannot be taken back.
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
            /// <summary>What the order came to when it was last pressed; 0 when that could not be read.</summary>
            public double Usd { get; set; }
            /// <summary>How much of it the budget holds: 0 while the order does not look placed.</summary>
            public double ChargedUsd { get; set; }
            /// <summary>The amount was converted from another currency, so another reading of it may differ.</summary>
            public bool Approximate { get; set; }
            public string Description { get; set; } = "";
            public DateTime AtUtc { get; set; }
            /// <summary>It was pressed on a page; false for a bare record_money_spend.</summary>
            public bool Pressed { get; set; }
            /// <summary>The page confirmed the order, so another press is another purchase.</summary>
            public bool Confirmed { get; set; }
            /// <summary>The agent's own record_money_spend for it has been seen.</summary>
            public bool Recorded { get; set; }
            /// <summary>Set while the page may still show that this press placed the order after all.</summary>
            public Watch? Watch { get; set; }
        }

        /// <summary>The page as the press left it.</summary>
        internal sealed class Watch
        {
            public string TabID { get; set; } = "";
            public string Url { get; set; } = "";
            public string Label { get; set; } = "";
            /// <summary>The page read like a confirmation before the press already.</summary>
            public bool SaidConfirmed { get; set; }
            /// <summary>The pay button is inside a payment provider's frame, where its label cannot be read.</summary>
            public bool InFrame { get; set; }
            /// <summary>The agent has pressed something else since, so only a confirmation still counts.</summary>
            public bool Acted { get; set; }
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

        private static bool SameAmount(double one, double other, bool approximate) =>
            Math.Abs(one - other) <= Math.Max(0.01, (approximate ? 0.12 : 0.01) * Math.Max(one, other));

        /// <summary>The entry a press of this amount belongs to, if any, and what the budget still lacks for it.
        /// Until a page confirms an order, another press by the agent on that site is the same order, whatever
        /// it comes to by then: shipping or tax may have been added in between.</summary>
        private static (Entry? Entry, double Due) Match(Document document, string agentID, string site, double usd, bool approximate, DateTime now)
        {
            bool Holds(Entry e) => e.ChargedUsd > 0 && SameAmount(e.ChargedUsd, usd, approximate || e.Approximate);
            var pressed = document.Entries.LastOrDefault(e => e.Pressed && !e.Confirmed && now - e.AtUtc <= SameOrderWindow
                && e.Site == site && string.Equals(e.AgentID, agentID, StringComparison.OrdinalIgnoreCase));
            if (pressed != null && Holds(pressed)) return (pressed, 0);
            var recorded = document.Entries.LastOrDefault(e => !e.Pressed && now - e.AtUtc <= RecordedAheadWindow && Holds(e));
            if (recorded != null) return (recorded, 0);
            return (pressed, Math.Max(0, Math.Round(usd - (pressed?.ChargedUsd ?? 0), 2)));
        }

        /// <summary>What a press of this amount would add to the budget: nothing for a repeat of an order
        /// not yet confirmed or for one the agent recorded just before placing it, and only the difference
        /// when such an order has become dearer.</summary>
        public double Outstanding(string stewardID, string agentID, string site, double usd, bool approximate, DateTime nowUtc)
        {
            lock (gate) return Match(LoadLocked(stewardID), agentID, site, usd, approximate, nowUtc).Due;
        }

        /// <summary>
        /// Books a press that spent money: runs <paramref name="charge"/> with what the budget still lacks
        /// for this purchase, if anything. Returns that amount.
        /// </summary>
        public double Book(string stewardID, string agentID, string site, double usd, bool approximate, bool confirmed,
            string description, DateTime nowUtc, Action<double> charge)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var (entry, due) = Match(document, agentID, site, usd, approximate, nowUtc);
                if (due > 0) charge(due);
                if (entry == null) document.Entries.Add(entry = new Entry());
                entry.AgentID = agentID;
                entry.Site = site;
                entry.AtUtc = nowUtc;
                entry.Pressed = true;
                entry.Confirmed = confirmed;
                entry.Watch = null;
                DropOtherPresses(document, entry);
                if (due > 0)
                {
                    entry.Usd = usd;
                    entry.ChargedUsd = Math.Round(entry.ChargedUsd + due, 2);
                    entry.Approximate = approximate;
                    entry.Description = description;
                    entry.Recorded = false;
                }
                SaveLocked(stewardID, document);
                return due;
            }
        }

        /// <summary>An uncharged press on the same site was an earlier try at this order.</summary>
        private static void DropOtherPresses(Document document, Entry kept) =>
            document.Entries.RemoveAll(e => e != kept && e.Pressed && e.ChargedUsd <= 0 && e.Site == kept.Site
                && string.Equals(e.AgentID, kept.AgentID, StringComparison.OrdinalIgnoreCase));

        /// <summary>Remembers a press that does not seem to have placed its order, without charging it.</summary>
        public void Hold(string stewardID, string agentID, string site, double usd, bool approximate, string description, Watch watch, DateTime nowUtc)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var entry = Match(document, agentID, site, usd, approximate, nowUtc).Entry;
                if (entry == null) document.Entries.Add(entry = new Entry());
                entry.AgentID = agentID;
                entry.Site = site;
                entry.Pressed = true;
                if (usd > 0) (entry.Usd, entry.Approximate) = (usd, approximate);
                if (entry.ChargedUsd <= 0) entry.Description = description;
                entry.AtUtc = nowUtc;
                entry.Watch = watch;
                DropOtherPresses(document, entry);
                SaveLocked(stewardID, document);
            }
        }

        /// <summary>The agent's presses whose page may still show that the order was placed.</summary>
        public List<Entry> Waiting(string stewardID, string agentID, DateTime nowUtc)
        {
            lock (gate)
                return LoadLocked(stewardID).Entries.Where(e => e.Watch != null && nowUtc - e.AtUtc <= SameOrderWindow
                    && string.Equals(e.AgentID, agentID, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        /// <summary>The agent pressed something else, or left the page (<paramref name="left"/>).</summary>
        public void MovedOn(string stewardID, Entry entry, bool left)
        {
            lock (gate)
            {
                if (entry.Watch == null || !left && entry.Watch.Acted) return;
                if (left) entry.Watch = null;
                else entry.Watch.Acted = true;
                SaveLocked(stewardID, LoadLocked(stewardID));
            }
        }

        /// <summary>The automatic charge an agent's record_money_spend repeats, marked as recorded so a
        /// second record of the same amount is a new purchase; null when there is none. The caller adds what
        /// the recorded amount has over the charge.</summary>
        public (double ChargedUsd, string Description)? ClaimRecorded(string stewardID, double usd, DateTime nowUtc)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var entry = document.Entries.LastOrDefault(e => e.Pressed && !e.Recorded && e.ChargedUsd > 0
                    && nowUtc - e.AtUtc <= RecordLaterWindow && SameAmount(e.ChargedUsd, usd, e.Approximate));
                if (entry == null) return null;
                double charged = entry.ChargedUsd;
                entry.Recorded = true;
                entry.ChargedUsd = Math.Max(charged, usd);
                SaveLocked(stewardID, document);
                return (charged, entry.Description);
            }
        }

        /// <summary>Remembers a spend the agent recorded itself: for a press that was not charged because
        /// the order did not look placed, or in case it records before it presses.</summary>
        public void RememberRecorded(string stewardID, string agentID, double usd, string description, DateTime nowUtc)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var entry = document.Entries.LastOrDefault(e => e.Pressed && e.ChargedUsd <= 0 && nowUtc - e.AtUtc <= SameOrderWindow
                    && string.Equals(e.AgentID, agentID, StringComparison.OrdinalIgnoreCase)
                    && (e.Usd <= 0 || SameAmount(e.Usd, usd, e.Approximate)));
                if (entry == null) document.Entries.Add(entry = new Entry { AgentID = agentID, AtUtc = nowUtc });
                entry.Usd = entry.ChargedUsd = usd;
                entry.Approximate = false;
                entry.Description = description;
                entry.Recorded = true;
                entry.Watch = null;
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
