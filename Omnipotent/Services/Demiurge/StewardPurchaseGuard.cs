using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.AccountRegistry;
using Omnipotent.Services.Demiurge.Containers;
using static Omnipotent.Services.Demiurge.StewardPurchaseReader;
using static Omnipotent.Services.Demiurge.StewardSensitiveInputPolicy;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Puts what an agent buys with its desktop on the Steward's money budget, whichever computer tool
    /// it presses with. Before the input: the amount is read from the button or the page, and only a
    /// purchase the budget cannot cover is refused. After it: the budget is charged, or, when no amount
    /// can be read, the purchase is noted for Klives. A press the page answers by offering the same button
    /// again placed no order: it is charged once a later look shows that it did. It never opens an approval
    /// and never waits for him. A shop under development or in a payment provider's test mode is left alone.
    /// </summary>
    internal sealed class StewardPurchaseGuard
    {
        private readonly StewardPurchaseLedger ledger;
        public StewardPurchaseGuard(StewardPurchaseLedger ledger) => this.ledger = ledger;

        /// <summary>One computer tool call and the Steward it spends for.</summary>
        internal sealed class Call
        {
            public required string StewardID { get; init; }
            public required string AgentID { get; init; }
            public required string ToolName { get; init; }
            /// <summary>The arguments with short control refs already expanded.</summary>
            public required JObject Args { get; init; }
            /// <summary>What Klives approved, when he approved this very click; the budget then never refuses it.</summary>
            public string? ApprovedSummary { get; init; }
            /// <summary>Uses up an approval he gave for the agent's next action (computer_confirm_action), if there is one.</summary>
            public Func<bool>? TakeApproval { get; init; }
            public required Func<Task<List<BrowserTab>?>> ReadTabs { get; init; }
            public required Func<BrowserTab, Task<PageView?>> ReadPage { get; init; }
            /// <summary>What the control this click targets is called, or null when it is not found. Must
            /// not bring the tab to the front: that re-orders the tabs the call's own tabIndex counts.</summary>
            public required Func<BrowserTab, Task<string?>> ReadLabel { get; init; }
            public required Func<(double Spent, double Budget)> ReadBudget { get; init; }
            public required Action<double, string> Charge { get; init; }
            /// <summary>(event text) of a purchase whose amount or outcome is not known.</summary>
            public required Action<string> Notify { get; init; }
            public Func<TimeSpan, Task> Delay { get; init; } = t => Task.Delay(t);
        }

        /// <summary>CheckoutStep: some other control on a checkout page ("Continue"), a purchase only if
        /// the page then says so.</summary>
        private enum Sureness { None, CheckoutStep, Unclear, Opener, Commit }

        internal sealed class Attempt
        {
            internal string? Label;
            /// <summary>What the call itself calls the control, for when nothing says what it pressed.</summary>
            internal string? Named;
            internal int Sure;
            internal BrowserTab? Tab;
            internal List<BrowserTab>? Tabs;
            internal PageView? Page;
            internal Money? Amount;
            internal double Reserved;
            internal StewardPurchaseLedger.PendingPress? Pending;
            /// <summary>The refusal to return instead of sending the input.</summary>
            public string? Refusal { get; internal set; }
        }

        private static Sureness SurenessOf(string? label, bool onCheckout) => LabelKind(label, onCheckout) switch
        {
            PurchaseLabel.Commit => Sureness.Commit,
            PurchaseLabel.Opener => Sureness.Opener,
            _ => onCheckout ? Sureness.CheckoutStep : Sureness.None,
        };

        /// <summary>Null when this call cannot buy anything.</summary>
        public async Task<Attempt?> BeforeAsync(Call call)
        {
            var attempt = await CheckAsync(call);
            // Settling takes some seconds after the input is sent. A stop in between must not lose the order.
            if (attempt is { Refusal: null, Sure: (int)Sureness.Commit, Amount: not { Usd: <= 0 } })
            {
                var press = PressOf(call, attempt);
                attempt.Pending = ledger.Begin(call.StewardID, new()
                {
                    AgentID = press.AgentID, Site = press.Site, TabID = press.TabID, Url = attempt.Tab?.Url ?? "", Label = attempt.Label ?? "",
                    Usd = attempt.Amount?.Usd ?? 0, Approximate = attempt.Amount is { Currency: not "USD" }, Amount = attempt.Amount?.ToString(),
                    Description = Pressed(call, attempt.Label, press.Site) + (attempt.Amount == null ? "" : $", where the page showed {attempt.Amount}"),
                    AtUtc = DateTime.UtcNow,
                });
            }
            return attempt;
        }

        private async Task<Attempt?> CheckAsync(Call call)
        {
            if (!IsCommitInput(call.ToolName, call.Args)) return null;
            var attempt = new Attempt { Label = PurchaseTarget(call.ToolName, call.Args), Named = NamedTarget(call.ToolName, call.Args) };
            attempt.Tabs = await call.ReadTabs();
            attempt.Tab = ActedTab(call.ToolName, call.Args, attempt.Tabs);
            if (IsTestShop(attempt.Tab?.Url)) return null;
            bool checkout = IsCheckoutUrl(attempt.Tab?.Url);
            var approvedAs = LabelKind(call.ApprovedSummary, checkout);
            bool approvedPurchase = approvedAs == PurchaseLabel.Commit
                || (approvedAs == PurchaseLabel.Opener || checkout) && ParseMoney(call.ApprovedSummary) != null;
            // A ref, role or selector does not say what it presses, and a shop can take the order on any
            // address, so the control is asked wherever it is.
            bool aimed = TargetsPageControl(call.ToolName, call.Args);
            if (aimed && attempt.Tab != null && LabelKind(attempt.Label) != PurchaseLabel.Commit && ParseMoney(attempt.Label) == null
                && await call.ReadLabel(attempt.Tab) is { } called && (attempt.Label == null || IsPurchaseText(called)))
                attempt.Label = called;
            if (attempt.Label != null && !IsPurchaseText(attempt.Label) && !checkout && !approvedPurchase)
            {
                // An ordinary click. What it landed on is still looked at afterwards.
                attempt.Label = null;
                return attempt;
            }

            if (attempt.Tab != null) attempt.Page = await call.ReadPage(attempt.Tab);
            if (ShowsTestMode(attempt.Page)) return null;
            if (attempt.Label == null && IsKeyInput(call.ToolName, call.Args)) attempt.Label = attempt.Page?.FocusLabel;
            if (!checkout && !approvedPurchase
                && !(attempt.Label != null ? IsPurchaseText(attempt.Label) : attempt.Page?.OffersCommit == true))
            {
                attempt.Label = null;
                return attempt;
            }
            var sure = attempt.Label != null ? SurenessOf(attempt.Label, checkout)
                : approvedPurchase ? Sureness.Commit : Sureness.Unclear;
            attempt.Sure = (int)sure;
            if (sure == Sureness.None) return attempt;
            attempt.Amount = ParseMoney(attempt.Label) ?? ParseMoney(call.ApprovedSummary) ?? FindTotal(attempt.Page?.Text);

            if (attempt.Amount is not { Usd: > 0 } amount || sure == Sureness.CheckoutStep) return attempt;
            // An opener leads to the page that does the spending; only a price on the button itself counts here.
            if (sure == Sureness.Opener && ParseMoney(attempt.Label) == null) return attempt;
            if (sure == Sureness.Unclear && (attempt.Page?.OffersPurchase != true || !TakesPayment(attempt))) return attempt;
            // A repeat of an order that is already on the budget needs room only for what it has grown by.
            double due = ledger.Outstanding(call.StewardID, PressOf(call, attempt), amount.Usd, amount.Currency != "USD", DateTime.UtcNow);
            if (due <= 0) return attempt;
            (double Spent, double Budget) budget = default;
            if (ledger.TryReserve(call.StewardID, due, () => { budget = call.ReadBudget(); return budget.Budget - budget.Spent; }, out double available))
            {
                attempt.Reserved = due;
                return attempt;
            }
            // Both are asked, so that one approval kept in two places cannot let two purchases through.
            bool approvedNext = call.TakeApproval?.Invoke() == true;
            if (ledger.TakeApproval(call.StewardID, call.AgentID, amount.Usd, amount.Currency != "USD", DateTime.UtcNow)
                || approvedNext || call.ApprovedSummary != null) return attempt;
            attempt.Refusal = $"MONEY_BUDGET: the input was not sent. "
                + (sure != Sureness.Unclear
                    ? $"'{Short(attempt.Label)}' on {HostOf(attempt.Tab?.Url) ?? "this page"} would spend {amount}"
                        + (due < amount.Usd - 0.005 ? $" (${due:0.00} more than is already charged for it)" : "")
                    : $"This checkout page comes to {amount} and this input could be the one that places the order")
                + $", but only ${available:0.00} of the ${budget.Budget:0.00} money budget is left. "
                + (sure != Sureness.Unclear
                    ? "Choose something the budget covers, or go on with work that needs no spending; " + (IsCommander(call)
                        ? "request_budget_increase kind=money is there if this purchase is essential."
                        : "tell the commander with send_agent_message if this purchase is essential.")
                    : aimed ? "The control this call names was not found on the page, so it could not be told apart from the pay button: "
                        + "run browser op:inspect mode=controls and use a ref it returns."
                    : "For anything else on this page, press the control by name or ref (browser op:click or op:physical_click), so it can be told apart from the pay button.");
            return attempt;
        }

        private static bool IsCommander(Call call) => string.Equals(call.AgentID, "commander", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Whether the press could have paid. Always true on a real checkout. An address like /payments or
        /// /billing also lists payments made long ago, so there the page itself has to ask for one. If it does and
        /// lists old ones too, only a control that reads like one of those is left out.
        /// </summary>
        private static bool TakesPayment(Attempt attempt, bool openOrder = false)
        {
            if (!MayOnlyListPayments(attempt.Tab?.Url)) return true;
            string? label = attempt.Label ?? attempt.Named;
            if (TellsOfPastPayments(label)) return false;
            bool listsPayments = TellsOfPastPayments(attempt.Page?.Text);
            return AsksForPayment(attempt, openOrder) ? !listsPayments || !OnlyLooks(label) : !listsPayments && IsPaymentStep(label);
        }

        private static bool AsksForPayment(Attempt attempt, bool openOrder) =>
            attempt.Page is { OffersCommit: true } or { PaymentFrame: true } || openOrder;

        private static StewardPurchaseLedger.Press PressOf(Call call, Attempt attempt, IReadOnlyList<BrowserTab>? after = null) =>
            new(call.AgentID, HostOf(attempt.Tab?.Url) ?? "", attempt.Tab?.ID ?? "", attempt.Tabs, after) { Pending = attempt.Pending };

        /// <summary>Settles a sent input and returns a line for the agent, or null when nothing was bought.</summary>
        public async Task<string?> AfterAsync(Call call, Attempt? attempt, bool succeeded,
            ContainerToolAdapter.ContainerToolFailureKind failure, string? resultText)
        {
            if (attempt == null || attempt.Refusal != null) return null;
            try { return await SettleAsync(call, attempt, succeeded, failure, resultText); }
            finally
            {
                if (attempt.Reserved > 0) ledger.Release(call.StewardID, attempt.Reserved);
                attempt.Reserved = 0;
                if (attempt.Pending != null) ledger.End(call.StewardID, attempt.Pending);
            }
        }

        private async Task<string?> SettleAsync(Call call, Attempt attempt, bool succeeded,
            ContainerToolAdapter.ContainerToolFailureKind failure, string? resultText)
        {
            var sure = (Sureness)attempt.Sure;
            bool beforeCheckout = IsCheckoutUrl(attempt.Tab?.Url);
            if (!succeeded)
            {
                // The desktop broke off mid-action: the press may have gone out. Neither charged nor forgotten.
                if (sure == Sureness.Commit && failure is ContainerToolAdapter.ContainerToolFailureKind.Infrastructure
                    or ContainerToolAdapter.ContainerToolFailureKind.Cancelled)
                    return Note(call, PressOf(call, attempt), attempt.Label, attempt.Tab?.Url, "may have been placed (the desktop stopped answering during the press)");
                return null;
            }
            if (attempt.Label == null)
            {
                string? landed = LandedLabel(resultText);
                if (landed != null)
                {
                    attempt.Label = landed;
                    // An approved purchase stays one, whatever the button turned out to be called.
                    if (sure != Sureness.Commit) sure = SurenessOf(landed, beforeCheckout);
                }
            }
            if (sure == Sureness.None) return null;

            string? before = attempt.Page?.Text;
            BrowserTab? tab = null;
            PageView? page = null;
            List<BrowserTab>? tabs = null;
            bool confirmed = false, failed = false, moved = false;
            for (int look = 0; look < sure switch { Sureness.Commit => 4, Sureness.CheckoutStep => 1, _ => 2 }; look++)
            {
                await call.Delay(TimeSpan.FromSeconds(1.2));
                tabs = await call.ReadTabs();
                tab = tabs?.FirstOrDefault(t => attempt.Tab != null && t.ID == attempt.Tab.ID)
                    ?? tabs?.FirstOrDefault(t => t.Active);
                page = tab == null ? null : await call.ReadPage(tab);
                if (page == null) continue;
                moved = attempt.Tab == null || !string.Equals(tab!.Url, attempt.Tab.Url, StringComparison.Ordinal);
                confirmed = SaysConfirmed(page.Text) && (moved || !SaysConfirmed(before));
                failed = !confirmed && SaysFailed(page.Text) && (moved || !SaysFailed(before));
                if (confirmed || failed || !beforeCheckout && IsCheckoutUrl(tab!.Url)) break;
            }

            // The shop's own button led to a payment in test mode, or the page of the press was not seen and this one is no real shop.
            if (IsTestPayment(tab?.Url) || ShowsTestMode(page) || attempt.Tab == null && IsTestShop(tab?.Url)) return null;
            bool nowCheckout = IsCheckoutUrl(tab?.Url);
            var press = PressOf(call, attempt, tabs);
            bool openOrder = ledger.HasOpenOrder(call.StewardID, press, DateTime.UtcNow);
            // Silent only when a control known to be no step of a payment was pressed on a page that asked for none.
            if (sure is Sureness.CheckoutStep or Sureness.Unclear && !TakesPayment(attempt, openOrder))
                return confirmed && ((attempt.Label ?? attempt.Named) is not { } pressed || IsPaymentStep(pressed) || AsksForPayment(attempt, openOrder))
                    ? "MONEY: nothing was charged to the money budget for that press, because it only seemed to open a payment made earlier. "
                        + IfItWasBought(ledger.SetAside(call.StewardID, press, Describe(call, attempt.Label ?? attempt.Named, press.Site, null, ""), DateTime.UtcNow))
                    : null;
            string? Free()
            {
                ledger.Close(call.StewardID, press, confirmed, DateTime.UtcNow);
                return null;
            }
            bool inFrame = attempt.Page is { PaymentFrame: true, OffersCommit: false };
            if (sure == Sureness.Commit && attempt.Tab != null && page != null && !confirmed && !failed
                && StillOffers(page, tab!.Url, attempt.Tab.Url, attempt.Label, inFrame))
            {
                var price = attempt.Amount ?? ParseMoney(attempt.Label) ?? FindTotal(page.Text);
                if (price is { Usd: <= 0 }) return Free();
                string held = ledger.Hold(call.StewardID, press, price?.Usd ?? 0, price != null && price.Currency != "USD",
                    Describe(call, attempt.Label, press.Site, price, ""), new StewardPurchaseLedger.Watch
                    {
                        TabID = tab.ID, Url = tab.Url, Label = attempt.Label ?? "", InFrame = inFrame,
                        SaidConfirmed = SaysConfirmed(page.Text),
                    }, DateTime.UtcNow);
                return $"MONEY: nothing was charged for that press. The page still offers {Quoted(attempt.Label)} and shows no confirmation, so the order does not look placed. "
                    + "Look for what the page wants first (a missing field, terms to accept) before pressing again. "
                    + "If the page confirms the order it is charged automatically; if you learn elsewhere that it was placed, "
                    + $"call record_money_spend with purchase={held} and the exact amount: that is recorded at once, without an approval.";
            }
            bool bought = confirmed || !failed && sure switch
            {
                // "Buy now" on a product page that opened the checkout has bought nothing yet.
                Sureness.Commit => page == null || beforeCheckout || !nowCheckout,
                Sureness.Opener => page == null,
                Sureness.CheckoutStep => false,
                _ => beforeCheckout && (page == null || moved && !nowCheckout),
            };
            if (!bought)
                return sure == Sureness.Opener && !failed && !beforeCheckout && !nowCheckout
                    ? "MONEY: nothing was charged to the money budget for that press. "
                        + IfItWasBought(ledger.SetAside(call.StewardID, press, Describe(call, attempt.Label, press.Site, null, ""), DateTime.UtcNow))
                    : null;

            var amount = attempt.Amount ?? ParseMoney(attempt.Label) ?? FindTotal(before) ?? FindTotal(confirmed || attempt.Page == null ? page?.Text : null);
            if (amount is { Usd: <= 0 }) return Free();
            bool approximate = amount != null && amount.Currency != "USD";
            // A payment page need not repeat what the shop's page said the order comes to.
            if (amount == null && (confirmed || sure == Sureness.Commit) && ledger.KnownAmount(call.StewardID, press, DateTime.UtcNow) is { } known)
                (amount, approximate) = (new Money(known.Usd, "USD", known.Usd), known.Approximate);
            if (amount == null || sure == Sureness.Unclear && !confirmed)
                return Note(call, press, attempt.Label, attempt.Tab?.Url ?? tab?.Url, "looks to have been placed", amount, confirmed);

            return Charge(call, press, amount, approximate, confirmed,
                Describe(call, attempt.Label, HostOf(attempt.Tab?.Url) ?? HostOf(tab?.Url), amount, confirmed ? ", order confirmed" : ""),
                (tab ?? attempt.Tab) is not { } left ? null : new StewardPurchaseLedger.Watch
                {
                    TabID = left.ID, Url = left.Url, Label = attempt.Label ?? "", InFrame = inFrame,
                    SaidConfirmed = SaysConfirmed(page?.Text ?? before),
                });
        }

        private static string Quoted(string? label) => string.IsNullOrWhiteSpace(label) ? "the order button" : $"'{Short(label)}'";

        private static string IfItWasBought(string purchase) =>
            $"If it did buy something, call record_money_spend with purchase={purchase} and the exact amount: that is recorded at once, without an approval.";

        private static string Describe(Call call, string? label, string? host, Money? amount, string outcome) =>
            "charged automatically when " + Pressed(call, label, host)
            + (amount == null ? "" : $" ({amount}{outcome})");

        private static string Pressed(Call call, string? label, string? host) =>
            $"{call.AgentID} pressed {Quoted(label)} on {(string.IsNullOrEmpty(host) ? "an unidentified page" : host)}";

        private string Charge(Call call, StewardPurchaseLedger.Press press, Money amount, bool approximate, bool confirmed, string description,
            StewardPurchaseLedger.Watch? watch, StewardPurchaseLedger.Entry? known = null)
        {
            var (charged, entry) = ledger.Book(call.StewardID, press, amount.Usd, approximate, confirmed,
                description, DateTime.UtcNow, due => call.Charge(due, description), watch, known);
            var (spent, budget) = call.ReadBudget();
            return charged <= 0
                ? $"MONEY: this purchase ({amount}) is already on the money budget; it was not charged again. If it was a separate order, "
                    + $"call record_money_spend with purchase={ledger.SetAside(call.StewardID, press, "a separate order: " + description, DateTime.UtcNow)} and the exact amount: that is recorded at once, without an approval."
                : (charged < amount.Usd - 0.005
                    ? $"MONEY: ${charged:0.00} more was charged to the money budget, because this purchase now comes to {amount}"
                    : $"MONEY: {amount} was charged to the money budget for this purchase")
                + $" (${spent:0.00} of ${budget:0.00} used). It is already recorded, so record_money_spend is not needed for it. "
                + $"If it cost less, or was only a test order, {(IsCommander(call) ? "correct it once" : "the commander can correct it once")}: record_money_spend with purchase={entry.ID} and the exact amount (0 for a test order).";
        }

        /// <summary>Whether the page left by a press still asks for it: the same button, or another that
        /// places an order, on the page of the press or on another step of the checkout.</summary>
        private static bool StillOffers(PageView page, string url, string pressedOn, string? label, bool inFrame)
        {
            static string Page(string u) => Uri.TryCreate(u, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Path) : u;
            bool checkout = IsCheckoutUrl(url);
            if (!checkout && Page(url) != Page(pressedOn)) return false;
            static string Start(string? text)
            {
                string clean = Regex.Replace(text ?? "", @"\s+", " ").Trim().ToLowerInvariant();
                return clean.Length <= 60 ? clean : clean[..60]; // as long as PageView keeps a button's label
            }
            string pressed = Start(label);
            return inFrame && page.PaymentFrame
                || page.Buttons.Any(b => LabelKind(b, checkout) == PurchaseLabel.Commit || pressed.Length > 0 && Start(b) == pressed);
        }

        /// <summary>
        /// Looks once more at the agent's presses that had not placed their order, before its next desktop
        /// call changes the page, and charges those that turn out to have. A press that was charged before its
        /// page confirmed anything is looked at too, but only to close its order, so the next one is not taken
        /// for it; that never charges. Returns a line for the agent, or null when there is nothing to say. Once
        /// the agent has pressed something else, only a confirmation on a site of that order counts; once it
        /// leaves the page itself, nothing does. It also notes which tabs a press led to, so the payment page it
        /// opened is known to be the same order. A press the service stopped in the middle of is told of here.
        /// </summary>
        public async Task<string?> LookAgainAsync(Call call)
        {
            var waiting = ledger.Waiting(call.StewardID, call.AgentID, DateTime.UtcNow);
            bool leaves = LeavesPage(call.ToolName, call.Args);
            bool goesElsewhere = GoesToAnotherAddress(call.ToolName, call.Args);
            var follow = ledger.ToFollow(call.StewardID, call.AgentID, goesElsewhere, DateTime.UtcNow);
            var lines = new List<string>();
            string? Answer()
            {
                foreach (var (purchase, cut) in ledger.TakeInterrupted(call.StewardID, call.AgentID))
                    lines.Add(Tell(call, purchase, cut.Label, cut.Url, "may have been placed (the service stopped during the press)", cut.Amount));
                return lines.Count == 0 ? null : string.Join("\n", lines);
            }
            if (waiting.Count == 0 && follow.Count == 0) return Answer();
            var tabs = await call.ReadTabs();
            // Null: it cannot be told which.
            string? actedOn = leaves || goesElsewhere ? ActedTab(call.ToolName, call.Args, tabs)?.ID : null;
            foreach (var press in follow)
            {
                ledger.Follow(call.StewardID, press, tabs);
                if (goesElsewhere) ledger.WentElsewhere(call.StewardID, press, actedOn);
            }
            foreach (var press in waiting)
            {
                if (press.Watch is not { } watch) continue;
                // The order went on to a payment window in test mode, or was held before such shops were left alone.
                if (IsTestShop(watch.Url) || tabs?.Any(t => press.Tabs.ContainsKey(t.ID) && IsTestPayment(t.Url)) == true)
                {
                    ledger.MovedOn(call.StewardID, press, left: true);
                    continue;
                }
                var tab = tabs?.FirstOrDefault(t => t.ID == watch.TabID);
                // A payment window that closed itself hands the order back to the shop's own tab.
                bool handedBack = tab == null;
                if (handedBack) tab = tabs?.LastOrDefault(t => press.Tabs.ContainsKey(t.ID));
                var page = tab == null ? null : await call.ReadPage(tab);
                if (page != null)
                {
                    bool moved = tab!.Url != watch.Url;
                    // A payment window can close onto a tab that is none of the order's.
                    bool acted = watch.Acted || handedBack || press.Settled && press.Tabs.Count > 0 && !press.Tabs.ContainsKey(tab.ID);
                    string site = LoginSitePolicy.SiteOf(HostOf(tab.Url) ?? "");
                    bool confirmed = SaysConfirmed(page.Text) && (moved || !watch.SaidConfirmed)
                        && (!acted || press.Sites.Concat(press.LedTo).Any(s => LoginSitePolicy.SiteOf(s) == site));
                    if (press.Settled)
                    {
                        if (confirmed || await ShowsConfirmationElsewhereAsync(call, press, tab.ID, tabs!)) ledger.Confirm(call.StewardID, press);
                    }
                    else if (confirmed || !acted && !SaysFailed(page.Text) && !StillOffers(page, tab.Url, watch.Url, watch.Label, watch.InFrame))
                    {
                        string pressedOn = press.Sites.LastOrDefault() ?? "";
                        var amount = press.Usd > 0 ? new Money(press.Usd, "USD", press.Usd) : FindTotal(page.Text);
                        if (amount is { Usd: > 0 })
                            lines.Add(Charge(call, new(call.AgentID, pressedOn, ""), amount, press.Approximate || amount.Currency != "USD", confirmed,
                                Describe(call, watch.Label, pressedOn, amount, confirmed ? ", order confirmed later" : ", the page moved on later"),
                                new StewardPurchaseLedger.Watch
                                {
                                    TabID = tab.ID, Url = tab.Url, Label = watch.Label, InFrame = watch.InFrame,
                                    SaidConfirmed = SaysConfirmed(page.Text), Acted = watch.Acted,
                                }, press));
                        else
                        {
                            ledger.MovedOn(call.StewardID, press, left: true);
                            if (amount == null) lines.Add(Note(call, new(call.AgentID, pressedOn, ""), watch.Label, "https://" + pressedOn, "looks to have been placed", null, confirmed, press));
                        }
                    }
                }
                if (leaves && !OpensOwnTab(call.ToolName, call.Args) && (actedOn == null || actedOn == (tab?.ID ?? watch.TabID)))
                    ledger.MovedOn(call.StewardID, press, left: true);
                else if (leaves || goesElsewhere || IsCommitInput(call.ToolName, call.Args) || HoldsShortcutKey(call.ToolName, call.Args))
                    ledger.MovedOn(call.StewardID, press, left: false);
            }
            return Answer();
        }

        /// <summary>Whether another tab of an order, such as the shop's behind a payment window, says it went through.</summary>
        private static async Task<bool> ShowsConfirmationElsewhereAsync(Call call, StewardPurchaseLedger.Entry press, string lookedAt, List<BrowserTab> tabs)
        {
            foreach (var tab in tabs.Where(t => t.ID != lookedAt && press.Tabs.TryGetValue(t.ID, out bool wentElsewhere) && !wentElsewhere).ToList())
                if (HostOf(tab.Url) is { } host && (press.Sites.Contains(host) || press.LedTo.Contains(host))
                    && await call.ReadPage(tab) is { OffersCommit: false } page && SaysConfirmed(page.Text)) return true;
            return false;
        }

        private string Note(Call call, StewardPurchaseLedger.Press press, string? label, string? url, string what, Money? amount = null,
            bool confirmed = false, StewardPurchaseLedger.Entry? known = null)
        {
            string purchase = ledger.NoteUnpriced(call.StewardID, press, confirmed, Pressed(call, label, HostOf(url)), DateTime.UtcNow, known);
            return Tell(call, purchase, label, url, what, amount?.ToString());
        }

        /// <summary>Tells Klives, once per page, and the agent of an order without a price.</summary>
        private string Tell(Call call, string purchase, string? label, string? url, string what, string? amount)
        {
            string host = HostOf(url) ?? "an unidentified page";
            string path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : "";
            if (ledger.ShouldNotify(call.StewardID, host + path, DateTime.UtcNow))
                call.Notify($"Purchase of unknown amount: {call.AgentID} pressed "
                    + (string.IsNullOrWhiteSpace(label) ? "a control" : $"'{Short(label)}'")
                    + $" on {host}{Short(path)} and an order {what}"
                    + (amount == null ? "." : $"; the page showed {amount}.")
                    + " Nothing was charged to the money budget; the agent was told to record the exact amount.");
            return $"MONEY: an order {what}, but what it cost could not be established. Check the order on the page. If money was spent, "
                + $"call record_money_spend once with purchase={purchase} and the exact amount: that is recorded at once, without an approval.";
        }

        private static string Short(string? text)
        {
            string clean = Regex.Replace(text ?? "", @"\s+", " ").Trim();
            return clean.Length <= 80 ? clean : clean[..79] + "…";
        }
    }
}
