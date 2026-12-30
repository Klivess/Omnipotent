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
    /// which presses do not seem to have placed their order yet and so are not charged, which pages
    /// already had a notice about a purchase of unknown amount, and which purchases Klives approved. Every
    /// press has an ID, so an agent can say which one its record is for.
    /// Layout: Demiurge/&lt;stewardID&gt;.purchases.json, so a restart during the press, or between it and the
    /// record, is covered.
    /// </summary>
    internal sealed class StewardPurchaseLedger
    {
        internal static readonly TimeSpan SameOrderWindow = TimeSpan.FromMinutes(30);
        internal static readonly TimeSpan RecordedAheadWindow = TimeSpan.FromHours(2);
        internal static readonly TimeSpan RecordLaterWindow = TimeSpan.FromHours(24);
        internal static readonly TimeSpan NoticeWindow = TimeSpan.FromHours(12);
        internal static readonly TimeSpan ApprovalWindow = TimeSpan.FromHours(24);
        private static readonly TimeSpan PressRetention = TimeSpan.FromDays(14);

        internal sealed class Entry
        {
            public string ID { get; set; } = "p" + Guid.NewGuid().ToString("N")[..6];
            /// <summary>IDs of earlier tries at this order that were given to an agent.</summary>
            public List<string> FormerIDs { get; set; } = new();
            public string AgentID { get; set; } = "";
            /// <summary>For an API call: what was asked for, at what price (see <see cref="StewardApiRequest.Order"/>).</summary>
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public string? Order { get; set; }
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
            /// <summary>The part of that charged by the harness itself, which the Commander may correct once.</summary>
            public double AutoUsd { get; set; }
            public bool Corrected { get; set; }
            /// <summary>It looks to have been placed, but its price could not be read: the agent has to record it.</summary>
            public bool Unpriced { get; set; }
            /// <summary>A press that bought nothing as far as could be told. It is no part of any order; it is kept
            /// only so that the agent can record it if it did buy something.</summary>
            public bool Aside { get; set; }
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
            /// <summary>For a bare record: the presses the agent said it is not about, by passing "new" while they
            /// waited. Should one of them turn out to have bought something, that is charged besides.</summary>
            public List<string> NotFor { get; set; } = new();
            /// <summary>Set while the page may still show that this press placed the order after all, or, when it is
            /// charged already, that the order is confirmed.</summary>
            public Watch? Watch { get; set; }
            /// <summary>The press that was still on the way when the service stopped, until its agent has been told.</summary>
            public PendingPress? Interrupted { get; set; }
            /// <summary>The budget holds all this order came to when it was last pressed.</summary>
            [JsonIgnore]
            public bool Settled => ChargedUsd > 0 && (ChargedUsd >= Usd || SameAmount(ChargedUsd, Usd, Approximate));
        }

        /// <summary>One press: who made it, on which host and tab, the tabs open before it, and those after.</summary>
        internal sealed record Press(string AgentID, string Site, string TabID,
            IReadOnlyList<BrowserTab>? Before = null, IReadOnlyList<BrowserTab>? After = null)
        {
            /// <summary>What was written down when it was sent.</summary>
            public PendingPress? Pending { get; init; }
            /// <summary>For an API call: what it asks for. Two such calls are the same order only when this is the same;
            /// nothing a page shows can tell them apart, or join them to a press.</summary>
            public string? Order { get; init; }
        }

        /// <summary>A press of an order button that was sent and is not settled yet. It is no part of any order
        /// until then; one still on file at a start was cut off, and may have placed its order.</summary>
        internal sealed class PendingPress
        {
            public string AgentID { get; set; } = "";
            public string Site { get; set; } = "";
            public string TabID { get; set; } = "";
            public string Url { get; set; } = "";
            public string Label { get; set; } = "";
            /// <summary>What the page came to before the press, in dollars and as it is worded; 0 and null when unread.</summary>
            public double Usd { get; set; }
            public bool Approximate { get; set; }
            public string? Amount { get; set; }
            public string Description { get; set; } = "";
            public DateTime AtUtc { get; set; }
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

        /// <summary>A purchase Klives approved on a card. It lets one purchase of up to that amount past the budget.</summary>
        internal sealed class Approval
        {
            public string Title { get; set; } = "";
            public double Usd { get; set; }
            public bool Approximate { get; set; }
            public DateTime AtUtc { get; set; }
            /// <summary>Who is using it, and for what amount: it is used up only when that purchase is charged, so a
            /// press the page sends back does not waste it.</summary>
            public string? UsedBy { get; set; }
            public double UsedUsd { get; set; }
            public DateTime UsedAtUtc { get; set; }
        }

        private sealed class Document
        {
            public List<Entry> Entries { get; set; } = new();
            public List<PendingPress> Pending { get; set; } = new();
            public List<Approval> Approvals { get; set; } = new();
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

        /// <summary>The same for a whole order: holds only what the budget does not have for it yet, so trying again after an
        /// unknown outcome needs no second room.</summary>
        public bool TryReserve(string stewardID, Press press, double usd, Func<double> remaining, DateTime nowUtc, out double due, out double available)
        {
            lock (gate)
            {
                due = Outstanding(stewardID, press, usd, false, nowUtc);
                return TryReserve(stewardID, due, remaining, out available);
            }
        }

        /// <summary>Lets go of what was held once <paramref name="book"/> has put it on the budget. Nobody can reserve in
        /// between, when it would be neither held nor spent.</summary>
        public T Settle<T>(string stewardID, double held, Func<T> book)
        {
            lock (gate)
            {
                try { return book(); }
                finally { Release(stewardID, held); }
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
        /// <paramref name="known"/> is the entry when the caller already has it. Pressed is the order the press goes
        /// on with, also when the entry is a spend that was recorded before it.</summary>
        private static (Entry? Entry, double Due, Entry? Pressed) Match(Document document, Press press, double usd, bool approximate, DateTime now, Entry? known = null)
        {
            bool Holds(Entry e) => e.ChargedUsd > 0 && SameAmount(e.ChargedUsd, usd, approximate || e.Approximate);
            bool Open(Entry e) => e.Pressed && !e.Aside && !e.Confirmed && e.Order == press.Order && now - e.AtUtc <= SameOrderWindow && SameAgent(e, press.AgentID);
            bool provider = IsPaymentProvider(press.Site);
            bool OnItsSite(Entry e) => e.Sites.Contains(press.Site)
                && (!provider || e.Tabs.TryGetValue(press.TabID, out bool wentElsewhere) && !wentElsewhere
                    || usd > 0 && SameAmount(e.Usd, usd, approximate || e.Approximate));
            var pressed = known
                ?? (press.Order != null ? document.Entries.LastOrDefault(Open)
                    : document.Entries.LastOrDefault(e => Open(e) && Continues(e, press, usd, approximate))
                        ?? document.Entries.LastOrDefault(e => Open(e) && OnItsSite(e)));
            if (pressed != null && Holds(pressed)) return (pressed, 0, pressed);
            var recorded = document.Entries.LastOrDefault(e => !e.Pressed && now - e.AtUtc <= RecordedAheadWindow && Holds(e)
                && (pressed == null || !IsNotFor(e, pressed)));
            if (recorded != null) return (recorded, 0, pressed);
            return (pressed, Math.Max(0, Math.Round(usd - (pressed?.ChargedUsd ?? 0), 2)), pressed);
        }

        private static bool IsNotFor(Entry record, Entry pressed) => record.NotFor.Any(id => id == pressed.ID || pressed.FormerIDs.Contains(id));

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

        /// <summary>Whether this press goes on with an order that was already pressed.</summary>
        public bool HasOpenOrder(string stewardID, Press press, DateTime nowUtc)
        {
            lock (gate) return Match(LoadLocked(stewardID), press, 0, false, nowUtc).Entry != null;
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
        /// for this purchase, if anything. Returns that amount and the purchase. <paramref name="watch"/> is the page an
        /// unconfirmed press left, so that a later confirmation there still closes the order.
        /// </summary>
        public (double Charged, Entry Entry) Book(string stewardID, Press press, double usd, bool approximate, bool confirmed,
            string description, DateTime nowUtc, Action<double> charge, Watch? watch = null, Entry? known = null)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var (entry, due, pressed) = Match(document, press, usd, approximate, nowUtc, known);
                if (due > 0) charge(due);
                if (known != null) known.Watch = null; // the order may turn out to be one the agent recorded
                if (entry == null) document.Entries.Add(entry = new Entry());
                JoinRecorded(document, entry, pressed);
                Track(document, entry, press);
                entry.AtUtc = nowUtc;
                entry.Pressed = true;
                entry.Confirmed = confirmed;
                entry.Watch = confirmed ? null : watch;
                entry.Unpriced = false;
                entry.Interrupted = null;
                DropOtherPresses(document, entry);
                if (due > 0)
                {
                    UseUpApproval(document, press.AgentID, usd, approximate, nowUtc);
                    entry.AutoUsd = Math.Round(entry.AutoUsd + due, 2);
                    entry.Usd = usd;
                    entry.ChargedUsd = Math.Round(entry.ChargedUsd + due, 2);
                    entry.Approximate = approximate;
                    entry.Description = description;
                    entry.Recorded = false;
                }
                SaveLocked(stewardID, document);
                return (due, entry);
            }
        }

        private static void Track(Document document, Entry entry, Press press)
        {
            // In the same save as what the press came to, so that a stop right after it is not a second order.
            if (press.Pending != null) document.Pending.Remove(press.Pending);
            entry.AgentID = press.AgentID;
            entry.Order = press.Order;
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
            if (kept.Order != null) return;
            foreach (var other in document.Entries.Where(e => e != kept && e.Pressed && e.ChargedUsd <= 0 && !e.Unpriced && !e.Aside && e.Order == null && SameAgent(e, kept.AgentID)
                && (e.Tabs.Any(t => !t.Value && kept.Tabs.TryGetValue(t.Key, out bool wentElsewhere) && !wentElsewhere)
                    || BeganOn(e, kept) || BeganOn(kept, e))).ToList())
                Join(document, kept, other);
        }

        /// <summary>The spend an agent recorded beforehand turns out to be for an order pressed before without a charge.
        /// They become one, so a record by that press's ID does not count it again.</summary>
        private static void JoinRecorded(Document document, Entry recorded, Entry? pressed)
        {
            if (pressed != null && pressed != recorded && pressed.ChargedUsd <= 0) Join(document, recorded, pressed);
        }

        private static void Join(Document document, Entry kept, Entry other)
        {
            other.Watch = null; // the caller may still hold it
            kept.FormerIDs.AddRange(other.FormerIDs.Append(other.ID));
            kept.Sites = other.Sites.Union(kept.Sites).ToList();
            kept.LedTo = other.LedTo.Union(kept.LedTo).ToList();
            foreach (var (tab, wentElsewhere) in other.Tabs) kept.Tabs.TryAdd(tab, wentElsewhere);
            document.Entries.Remove(other);
        }

        // ── presses on the way ──

        /// <summary>Writes down a press of an order button just before it is sent.</summary>
        public PendingPress Begin(string stewardID, PendingPress press)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                document.Pending.Add(press);
                SaveLocked(stewardID, document);
                return press;
            }
        }

        /// <summary>The press is settled, whatever it came to.</summary>
        public void End(string stewardID, PendingPress press)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                if (document.Pending.Remove(press)) SaveLocked(stewardID, document);
            }
        }

        /// <summary>A press the service stopped in the middle of: its order may have been placed. The agent records it
        /// by its ID, or by that of the order it went on with. Nothing is left open when the budget already holds that order.</summary>
        private static void Restore(Document document, PendingPress cut)
        {
            var press = new Press(cut.AgentID, cut.Site, cut.TabID);
            var (_, due, entry) = Match(document, press, cut.Usd, cut.Approximate, cut.AtUtc);
            if (entry?.ChargedUsd > 0 && due <= 0) return;
            if (entry == null) document.Entries.Add(entry = new Entry());
            Track(document, entry, press);
            entry.AtUtc = cut.AtUtc;
            entry.Pressed = true;
            entry.Interrupted = cut;
            if (entry.ChargedUsd > 0) return;
            entry.Unpriced = true;
            entry.Description = cut.Description;
            if (cut.Usd > 0) (entry.Usd, entry.Approximate) = (cut.Usd, cut.Approximate);
        }

        /// <summary>The agent's presses that were cut off and not told of yet, with the ID to record each by. Each is returned once.</summary>
        public List<(string ID, PendingPress Press)> TakeInterrupted(string stewardID, string agentID)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var cut = document.Entries.Where(e => e.Interrupted != null && SameAgent(e, agentID)).ToList();
                var told = cut.Select(e => (e.ID, e.Interrupted!)).ToList();
                foreach (var entry in cut) entry.Interrupted = null;
                if (cut.Count > 0) SaveLocked(stewardID, document);
                return told;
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

        /// <summary>Remembers a press that does not seem to have placed its order, without charging it. Returns its ID.</summary>
        public string Hold(string stewardID, Press press, double usd, bool approximate, string description, Watch watch, DateTime nowUtc)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var (entry, _, pressed) = Match(document, press, usd, approximate, nowUtc);
                if (entry == null) document.Entries.Add(entry = new Entry());
                JoinRecorded(document, entry, pressed);
                Track(document, entry, press);
                entry.Pressed = true;
                if (usd > 0) (entry.Usd, entry.Approximate) = (usd, approximate);
                if (entry.ChargedUsd <= 0) entry.Description = description;
                entry.AtUtc = nowUtc;
                entry.Watch = watch;
                DropOtherPresses(document, entry);
                SaveLocked(stewardID, document);
                return entry.ID;
            }
        }

        /// <summary>Remembers a press that looks to have placed an order whose price is not known. Returns its ID.
        /// <paramref name="known"/> is its entry when the caller already has it.</summary>
        public string NoteUnpriced(string stewardID, Press press, bool confirmed, string description, DateTime nowUtc, Entry? known = null)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var entry = known ?? Match(document, press, 0, false, nowUtc).Entry;
                if (entry != null && confirmed) (entry.Confirmed, entry.Watch) = (true, null);
                // Next to an order that is charged already it may be that same order, so it must not stand in its place.
                bool besideCharged = entry?.ChargedUsd > 0;
                if (entry == null || besideCharged) document.Entries.Add(entry = new Entry { Confirmed = confirmed, Aside = besideCharged });
                if (known == null) Track(document, entry, press);
                entry.AtUtc = nowUtc;
                entry.Pressed = entry.Unpriced = true;
                entry.Description = description;
                SaveLocked(stewardID, document);
                return entry.ID;
            }
        }

        /// <summary>Remembers a press that bought nothing as far as could be told. Returns its ID.</summary>
        public string SetAside(string stewardID, Press press, string description, DateTime nowUtc)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var entry = document.Entries.LastOrDefault(e => e.Aside && !e.Unpriced && e.ChargedUsd <= 0 && SameAgent(e, press.AgentID)
                    && e.Sites.Contains(press.Site) && e.Description == description);
                if (entry == null) document.Entries.Add(entry = new Entry { AgentID = press.AgentID, Sites = { press.Site }, Pressed = true, Aside = true, Description = description });
                entry.AtUtc = nowUtc;
                SaveLocked(stewardID, document);
                return entry.ID;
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
                if (FindCharged(stewardID, usd, nowUtc) is not { } entry) return null;
                double charged = entry.ChargedUsd;
                entry.Recorded = true;
                entry.ChargedUsd = Math.Max(charged, usd);
                SaveLocked(stewardID, document);
                return (charged, entry.Description);
            }
        }

        /// <summary>The last automatic charge of about this amount that no agent has recorded yet.</summary>
        public Entry? FindCharged(string stewardID, double usd, DateTime nowUtc)
        {
            lock (gate)
                return LoadLocked(stewardID).Entries.LastOrDefault(e => e.Pressed && !e.Recorded && e.ChargedUsd > 0
                    && nowUtc - e.AtUtc <= RecordLaterWindow && SameAmount(e.ChargedUsd, usd, e.Approximate));
        }

        /// <summary>Remembers a spend the agent recorded itself: for a press of that amount that was not charged
        /// because the order did not look placed, or in case it records before it presses. A press that is settled,
        /// or whose amount is not known, is never taken for it. <paramref name="separate"/>: the agent said it is
        /// for none of its presses.</summary>
        public void RememberRecorded(string stewardID, string agentID, double usd, string description, DateTime nowUtc, bool separate = false)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                UseUpApproval(document, agentID, usd, false, nowUtc);
                var held = document.Entries.Where(e => IsHeld(e, agentID, nowUtc)).ToList();
                var entry = separate ? null : held.LastOrDefault(e => e.Usd > 0 && SameAmount(e.Usd, usd, e.Approximate));
                if (entry == null) document.Entries.Add(entry = new Entry { AgentID = agentID, AtUtc = nowUtc });
                if (separate) entry.NotFor = held.Concat(document.Entries.Where(e => e.Unpriced && e.ChargedUsd <= 0 && SameAgent(e, agentID)))
                    .Select(e => e.ID).ToList();
                entry.Usd = entry.ChargedUsd = usd;
                entry.Approximate = false;
                entry.Description = description;
                entry.Recorded = true;
                entry.Watch = null;
                SaveLocked(stewardID, document);
            }
        }

        /// <summary>The purchase with this ID, or null.</summary>
        public Entry? Find(string stewardID, string purchaseID)
        {
            lock (gate)
                return LoadLocked(stewardID).Entries.LastOrDefault(e => e.Pressed
                    && (string.Equals(e.ID, purchaseID, StringComparison.OrdinalIgnoreCase) || e.FormerIDs.Contains(purchaseID, StringComparer.OrdinalIgnoreCase)));
        }

        /// <summary>The agent's own presses that look to have placed an order nobody has put a price on yet.</summary>
        public List<Entry> Unpriced(string stewardID, string agentID, DateTime nowUtc)
        {
            lock (gate)
                return LoadLocked(stewardID).Entries.Where(e => e.Unpriced && e.ChargedUsd <= 0 && SameAgent(e, agentID)
                    && nowUtc - e.AtUtc <= RecordLaterWindow).ToList();
        }

        /// <summary>A recent press of this agent that placed no order as far as its page showed, and is not charged.</summary>
        private static bool IsHeld(Entry e, string agentID, DateTime nowUtc) => e.Pressed && e.ChargedUsd <= 0 && !e.Unpriced && !e.Aside
            && !e.Confirmed && SameAgent(e, agentID) && nowUtc - e.AtUtc <= SameOrderWindow;

        /// <summary>The agent's last press that placed no order as far as its page showed, if this amount could be its.</summary>
        public Entry? HeldFor(string stewardID, string agentID, double usd, DateTime nowUtc)
        {
            lock (gate)
                return LoadLocked(stewardID).Entries.LastOrDefault(e => IsHeld(e, agentID, nowUtc) && (e.Usd <= 0 || SameAmount(e.Usd, usd, true)));
        }

        /// <summary>
        /// Puts the exact price of a purchase already made on the budget: runs <paramref name="charge"/> with what the
        /// budget still lacks for it, and returns that. The order counts as placed from then on, so pressing again is
        /// another purchase: a record made this way never pays for a later press. When the agent recorded the spend
        /// before that press already, the two are one purchase; Ahead is what the budget held for it.
        /// </summary>
        public (double Added, double Ahead) RecordMade(string stewardID, Entry entry, double usd, string description, DateTime nowUtc, Action<double> charge)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var recorded = entry.ChargedUsd > 0 ? null : document.Entries.LastOrDefault(e => !e.Pressed && SameAmount(e.ChargedUsd, usd, false)
                    && e.AtUtc <= entry.AtUtc && entry.AtUtc - e.AtUtc <= RecordedAheadWindow && !IsNotFor(e, entry));
                double ahead = recorded?.ChargedUsd ?? 0, held = entry.ChargedUsd + ahead;
                double due = Math.Max(0, Math.Round(usd - held, 2));
                if (due > 0) charge(due);
                if (recorded != null) document.Entries.Remove(recorded);
                if (entry.ChargedUsd <= 0) entry.Description = description;
                entry.Usd = entry.ChargedUsd = Math.Round(held + due, 2);
                entry.Approximate = entry.Unpriced = false;
                entry.Recorded = entry.Confirmed = true;
                entry.Watch = null;
                entry.Interrupted = null;
                if (due > 0) UseUpApproval(document, entry.AgentID, usd, false, nowUtc);
                SaveLocked(stewardID, document);
                return (due, ahead);
            }
        }

        /// <summary>
        /// Lowers an automatic charge to what the purchase really cost (nothing for a test order), once per purchase
        /// and never by more than was charged automatically. Runs <paramref name="giveBack"/> with the difference and
        /// returns it; 0 when there is nothing to correct.
        /// </summary>
        public double Correct(string stewardID, Entry entry, double usd, Action<double> giveBack)
        {
            lock (gate)
            {
                double back = entry.Corrected ? 0 : Math.Round(Math.Min(entry.AutoUsd, entry.ChargedUsd - usd), 2);
                if (back < 0.01) return 0;
                giveBack(back);
                entry.ChargedUsd = Math.Round(entry.ChargedUsd - back, 2);
                entry.Usd = entry.ChargedUsd;
                entry.AutoUsd = 0;
                entry.Corrected = entry.Recorded = entry.Confirmed = true;
                entry.Watch = null;
                SaveLocked(stewardID, LoadLocked(stewardID));
                return back;
            }
        }

        // ── purchases Klives approved ──

        /// <summary>How much more a purchase may come to than was approved: the rounding, or the exchange rate.</summary>
        private static double Cap(Approval approval, bool approximate) =>
            Math.Max(approval.Usd + 0.01, approval.Usd * (approval.Approximate || approximate ? 1.12 : 1.01));

        /// <summary>Remembers that Klives approved a purchase of this amount. <paramref name="alsoRecords"/>: the card
        /// was the one that records the spend, which may have been done by now.</summary>
        public void RememberApproval(string stewardID, string title, double usd, bool approximate, bool alsoRecords, DateTime nowUtc)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                if (alsoRecords && document.Entries.Any(e => e.Recorded && nowUtc - e.AtUtc <= TimeSpan.FromMinutes(2) && SameAmount(e.ChargedUsd, usd, approximate))) return;
                document.Approvals.Add(new Approval { Title = title, Usd = usd, Approximate = approximate, AtUtc = nowUtc });
                SaveLocked(stewardID, document);
            }
        }

        /// <summary>Whether Klives approved a purchase of up to this amount that has not been made yet. One agent
        /// uses an approval at a time.</summary>
        public bool TakeApproval(string stewardID, string agentID, double usd, bool approximate, DateTime nowUtc)
        {
            lock (gate)
            {
                var document = LoadLocked(stewardID);
                var approval = document.Approvals.Where(a => nowUtc - a.AtUtc <= ApprovalWindow && usd <= Cap(a, approximate)
                    && (a.UsedBy == null || string.Equals(a.UsedBy, agentID, StringComparison.OrdinalIgnoreCase) || nowUtc - a.UsedAtUtc > SameOrderWindow))
                    .MinBy(a => a.Usd);
                if (approval == null) return false;
                (approval.UsedBy, approval.UsedUsd, approval.UsedAtUtc) = (agentID, usd, nowUtc);
                SaveLocked(stewardID, document);
                return true;
            }
        }

        /// <summary>A purchase of this amount is on the budget now: the approval it was made under, or one for the same
        /// amount, is spent.</summary>
        private static void UseUpApproval(Document document, string agentID, double usd, bool approximate, DateTime nowUtc)
        {
            var spent = document.Approvals.FirstOrDefault(a => string.Equals(a.UsedBy, agentID, StringComparison.OrdinalIgnoreCase) && SameAmount(a.UsedUsd, usd, true))
                ?? document.Approvals.FirstOrDefault(a => nowUtc - a.AtUtc <= ApprovalWindow && SameAmount(a.Usd, usd, a.Approximate || approximate));
            if (spent != null) document.Approvals.Remove(spent);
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
            loaded[stewardID] = document;
            if (document.Pending.Count > 0)
            {
                foreach (var cut in document.Pending.ToList()) Restore(document, cut);
                document.Pending.Clear();
                SaveLocked(stewardID, document);
            }
            return document;
        }

        private void SaveLocked(string stewardID, Document document)
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromDays(2);
            document.Entries.RemoveAll(e => e.AtUtc < (e.Pressed ? DateTime.UtcNow - PressRetention : cutoff));
            document.Approvals.RemoveAll(a => a.AtUtc < cutoff);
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
