using System.Collections.Concurrent;
using Newtonsoft.Json;
using static Omnipotent.Services.Demiurge.StewardSensitiveInputPolicy;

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
            /// <summary>Hosts its order was pressed on, first the one it began on; empty for a bare
            /// record_money_spend. A shop that pays on a hosted page gives an order two.</summary>
            public List<string> Sites { get; set; } = new();
            /// <summary>The tabs the order runs in: the ones pressed in, and any those presses opened. True once
            /// the agent has gone to another address there, after which that tab alone says little.</summary>
            public Dictionary<string, bool> Tabs { get; set; } = new(StringComparer.Ordinal);
            /// <summary>Hosts its presses led to in those tabs.</summary>
            public List<string> LedTo { get; set; } = new();
            /// <summary>Tabs that were open before the last press, until the agent's next desktop call: any
            /// other tab there is by then was opened by the press.</summary>
            public List<string>? OpenBefore { get; set; }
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
            /// <summary>Set while the page may still show that this press placed the order after all, or, when it is
            /// charged already, that the order is confirmed.</summary>
            public Watch? Watch { get; set; }
            /// <summary>The budget holds all this order came to when it was last pressed.</summary>
            [JsonIgnore]
            public bool Settled => ChargedUsd > 0 && (ChargedUsd >= Usd || SameAmount(ChargedUsd, Usd, Approximate));
        }

        /// <summary>One press: who made it, on which host and tab, the tabs open before it, and those after.</summary>
        internal sealed record Press(string AgentID, string Site, string TabID,
            IReadOnlyList<BrowserTab>? Before = null, IReadOnlyList<BrowserTab>? After = null);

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

        private static bool SameAgent(Entry entry, string agentID) => string.Equals(entry.AgentID, agentID, StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether a press on another host is the payment step of this order: it is made in a tab the
        /// order runs in, on the host the order led to or for the same amount. After the agent has gone to
        /// another address in that tab it takes both, and for an order already charged an amount that can be read:
        /// another shop's order may be paid there by then.</summary>
        private static bool Continues(Entry entry, Press press, double usd, bool approximate)
        {
            if (!entry.Tabs.TryGetValue(press.TabID, out bool wentElsewhere)) return false;
            bool ledHere = entry.LedTo.Contains(press.Site);
            bool sameAmount = usd <= 0 ? !wentElsewhere || entry.ChargedUsd <= 0
                : entry.Usd <= 0 || SameAmount(entry.Usd, usd, approximate || entry.Approximate);
            return wentElsewhere ? ledHere && sameAmount : ledHere || sameAmount;
        }

        /// <summary>The entry a press of this amount belongs to, if any, and what the budget still lacks for it.
        /// Until a page confirms an order, another press by the agent on that site is the same order, whatever
        /// it comes to by then: shipping or tax may have been added in between. So is a press on the payment
        /// page the order went on to. A payment provider serves many shops, so there a press outside the order's
        /// own tabs, or after the agent went elsewhere in them, must also be for the same amount.
        /// <paramref name="known"/> is the entry when the caller already has it.</summary>
        private static (Entry? Entry, double Due) Match(Document document, Press press, double usd, bool approximate, DateTime now, Entry? known = null)
        {
            bool Holds(Entry e) => e.ChargedUsd > 0 && SameAmount(e.ChargedUsd, usd, approximate || e.Approximate);
            bool Open(Entry e) => e.Pressed && !e.Confirmed && now - e.AtUtc <= SameOrderWindow && SameAgent(e, press.AgentID);
            bool provider = IsPaymentProvider(press.Site);
            bool OnItsSite(Entry e) => e.Sites.Contains(press.Site)
                && (!provider || e.Tabs.TryGetValue(press.TabID, out bool wentElsewhere) && !wentElsewhere
                    || usd > 0 && SameAmount(e.Usd, usd, approximate || e.Approximate));
            var pressed = known
                ?? document.Entries.LastOrDefault(e => Open(e) && Continues(e, press, usd, approximate))
                ?? document.Entries.LastOrDefault(e => Open(e) && OnItsSite(e));
            if (pressed != null && Holds(pressed)) return (pressed, 0);
            var recorded = document.Entries.LastOrDefault(e => !e.Pressed && now - e.AtUtc <= RecordedAheadWindow && Holds(e));
            if (recorded != null) return (recorded, 0);
            return (pressed, Math.Max(0, Math.Round(usd - (pressed?.ChargedUsd ?? 0), 2)));
        }

        /// <summary>What a press of this amount would add to the budget: nothing for a repeat of an order
        /// not yet confirmed or for one the agent recorded just before placing it, and only the difference
        /// when such an order has become dearer.</summary>
        public double Outstanding(string stewardID, Press press, double usd, bool approximate, DateTime nowUtc)
        {
            lock (gate) return Match(LoadLocked(stewardID), press, usd, approximate, nowUtc).Due;
        }

        /// <summary>What the order this press goes on with came to on an earlier page, or null.</summary>
        public (double Usd, bool Approximate)? KnownAmount(string stewardID, Press press, DateTime nowUtc)
        {
            lock (gate)
                return Match(LoadLocked(stewardID), press, 0, false, nowUtc).Entry is { Usd: > 0 } entry ? (entry.Usd, entry.Approximate) : null;
        }

        /// <summary>The order this press goes on with turned out free, or was confirmed without any page having
        /// shown an amount: its earlier press needs no more looks.</summary>
        public void Close(string stewardID, Press press, bool confirmed, DateTime nowUtc)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                if (Match(document, press, 0, false, nowUtc).Entry is not { } entry) return;
                entry.Confirmed |= confirmed;
                entry.Watch = null;
                SaveLocked(stewardID, document);
            }
        }

        /// <summary>
        /// Books a press that spent money: runs <paramref name="charge"/> with what the budget still lacks
        /// for this purchase, if anything. Returns that amount. <paramref name="watch"/> is the page an
        /// unconfirmed press left, so that a later confirmation there still closes the order.
        /// </summary>
        public double Book(string stewardID, Press press, double usd, bool approximate, bool confirmed,
            string description, DateTime nowUtc, Action<double> charge, Watch? watch = null, Entry? known = null)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var (entry, due) = Match(document, press, usd, approximate, nowUtc, known);
                if (due > 0) charge(due);
                if (known != null) known.Watch = null; // the order may turn out to be one the agent recorded
                if (entry == null) document.Entries.Add(entry = new Entry());
                Track(entry, press);
                entry.AtUtc = nowUtc;
                entry.Pressed = true;
                entry.Confirmed = confirmed;
                entry.Watch = confirmed ? null : watch;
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

        private static void Track(Entry entry, Press press)
        {
            entry.AgentID = press.AgentID;
            if (!entry.Sites.Contains(press.Site)) entry.Sites.Add(press.Site);
            if (press.TabID.Length == 0) return;
            entry.Tabs[press.TabID] = false;
            entry.OpenBefore = press.Before?.Select(t => t.ID).ToList();
            FollowTabs(entry, press.After);
        }

        private static void FollowTabs(Entry entry, IReadOnlyList<BrowserTab>? tabs)
        {
            foreach (var tab in tabs ?? Array.Empty<BrowserTab>())
            {
                if (entry.OpenBefore?.Contains(tab.ID) == false) entry.Tabs.TryAdd(tab.ID, false);
                if (entry.Tabs.TryGetValue(tab.ID, out bool wentElsewhere) && !wentElsewhere
                    && HostOf(tab.Url) is { } host && !entry.LedTo.Contains(host)) entry.LedTo.Add(host);
            }
        }

        /// <summary>An uncharged press in the same tab, or on the site either order began on, was an earlier
        /// try at this order, or the shop's own button before its payment page. What it knew is kept. Having begun
        /// on the same payment provider says nothing.</summary>
        private static void DropOtherPresses(Document document, Entry kept)
        {
            static bool BeganOn(Entry order, Entry other) =>
                order.Sites.Count > 0 && !IsPaymentProvider(order.Sites[0]) && other.Sites.Contains(order.Sites[0]);
            foreach (var other in document.Entries.Where(e => e != kept && e.Pressed && e.ChargedUsd <= 0 && SameAgent(e, kept.AgentID)
                && (e.Tabs.Any(t => !t.Value && kept.Tabs.TryGetValue(t.Key, out bool wentElsewhere) && !wentElsewhere)
                    || BeganOn(e, kept) || BeganOn(kept, e))).ToList())
            {
                other.Watch = null; // the caller may still hold it
                kept.Sites = other.Sites.Union(kept.Sites).ToList();
                kept.LedTo = other.LedTo.Union(kept.LedTo).ToList();
                foreach (var (tab, wentElsewhere) in other.Tabs) kept.Tabs.TryAdd(tab, wentElsewhere);
                document.Entries.Remove(other);
            }
        }

        /// <summary>The agent's unconfirmed presses whose tabs are still to be followed: all of them when it is
        /// about to go to another address, else those it has made no desktop call since.</summary>
        public List<Entry> ToFollow(string stewardID, string agentID, bool goesElsewhere, DateTime nowUtc)
        {
            lock (gate)
                return LoadLocked(stewardID).Entries.Where(e => e.Pressed && !e.Confirmed && nowUtc - e.AtUtc <= SameOrderWindow
                    && SameAgent(e, agentID) && (e.OpenBefore != null || goesElsewhere && e.Tabs.Count > 0)).ToList();
        }

        /// <summary>Notes where a press led to, before the agent's next desktop call.</summary>
        public void Follow(string stewardID, Entry entry, IReadOnlyList<BrowserTab>? tabs)
        {
            lock (gate)
            {
                if (entry.OpenBefore == null) return;
                FollowTabs(entry, tabs);
                entry.OpenBefore = null;
                SaveLocked(stewardID, LoadLocked(stewardID));
            }
        }

        /// <summary>The agent goes to another address in this tab, or in one that cannot be told (null).</summary>
        public void WentElsewhere(string stewardID, Entry entry, string? tabID)
        {
            lock (gate)
            {
                foreach (string tab in entry.Tabs.Keys.Where(t => tabID == null || t == tabID).ToList()) entry.Tabs[tab] = true;
                SaveLocked(stewardID, LoadLocked(stewardID));
            }
        }

        /// <summary>Remembers a press that does not seem to have placed its order, without charging it.</summary>
        public void Hold(string stewardID, Press press, double usd, bool approximate, string description, Watch watch, DateTime nowUtc)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var entry = Match(document, press, usd, approximate, nowUtc).Entry;
                if (entry == null) document.Entries.Add(entry = new Entry());
                Track(entry, press);
                entry.Pressed = true;
                if (usd > 0) (entry.Usd, entry.Approximate) = (usd, approximate);
                if (entry.ChargedUsd <= 0) entry.Description = description;
                entry.AtUtc = nowUtc;
                entry.Watch = watch;
                DropOtherPresses(document, entry);
                SaveLocked(stewardID, document);
            }
        }

        /// <summary>A page showed that a charged order went through: the next press is another purchase.</summary>
        public void Confirm(string stewardID, Entry entry)
        {
            lock (gate)
            {
                entry.Confirmed = true;
                entry.Watch = null;
                SaveLocked(stewardID, LoadLocked(stewardID));
            }
        }

        /// <summary>The agent's presses whose page may still show that the order was placed or confirmed.</summary>
        public List<Entry> Waiting(string stewardID, string agentID, DateTime nowUtc)
        {
            lock (gate)
                return LoadLocked(stewardID).Entries.Where(e => e.Watch != null && nowUtc - e.AtUtc <= SameOrderWindow
                    && SameAgent(e, agentID)).ToList();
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
