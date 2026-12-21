using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge.Containers;
using static Omnipotent.Services.Demiurge.StewardPurchaseReader;
using static Omnipotent.Services.Demiurge.StewardSensitiveInputPolicy;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Puts what an agent buys with its desktop on the Steward's money budget, whichever computer tool
    /// it presses with. Before the input: the amount is read from the button or the page, and only a
    /// purchase the budget cannot cover is refused. After it: the budget is charged, or, when no amount
    /// can be read, the purchase is noted for Klives. It never opens an approval and never waits for him.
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
            /// <summary>What the control this click targets is called, or null.</summary>
            public required Func<BrowserTab, Task<string?>> LocateLabel { get; init; }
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
            internal int Sure;
            internal BrowserTab? Tab;
            internal PageView? Page;
            internal Money? Amount;
            internal double Reserved;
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
            if (!IsCommitInput(call.ToolName, call.Args)) return null;
            var attempt = new Attempt { Label = PurchaseTarget(call.ToolName, call.Args) };
            attempt.Tab = ActedTab(call.ToolName, call.Args, await call.ReadTabs());
            bool checkout = IsCheckoutUrl(attempt.Tab?.Url);
            var approvedAs = LabelKind(call.ApprovedSummary, checkout);
            bool approvedPurchase = approvedAs == PurchaseLabel.Commit
                || (approvedAs == PurchaseLabel.Opener || checkout) && ParseMoney(call.ApprovedSummary) != null;
            // An ordinary click somewhere else. What it landed on is looked at afterwards.
            if (attempt.Label == null && !checkout && !approvedPurchase) return attempt;

            if (attempt.Tab != null) attempt.Page = await call.ReadPage(attempt.Tab);
            if (attempt.Label == null)
                attempt.Label = attempt.Tab != null && TargetsPageControl(call.ToolName, call.Args) ? await call.LocateLabel(attempt.Tab)
                    : IsKeyInput(call.ToolName, call.Args) ? attempt.Page?.FocusLabel
                    : null;
            var sure = attempt.Label != null ? SurenessOf(attempt.Label, checkout)
                : approvedPurchase ? Sureness.Commit : Sureness.Unclear;
            attempt.Sure = (int)sure;
            if (sure == Sureness.None) return attempt;
            attempt.Amount = ParseMoney(attempt.Label) ?? ParseMoney(call.ApprovedSummary) ?? FindTotal(attempt.Page?.Text);

            if (attempt.Amount is not { Usd: > 0 } amount || sure == Sureness.CheckoutStep) return attempt;
            // An opener leads to the page that does the spending; only a price on the button itself counts here.
            if (sure == Sureness.Opener && ParseMoney(attempt.Label) == null) return attempt;
            if (sure == Sureness.Unclear && attempt.Page?.OffersPurchase != true) return attempt;
            if (ledger.IsCounted(call.StewardID, call.AgentID, HostOf(attempt.Tab?.Url) ?? "", amount.Usd, amount.Currency != "USD", DateTime.UtcNow)) return attempt;
            (double Spent, double Budget) budget = default;
            if (ledger.TryReserve(call.StewardID, amount.Usd, () => { budget = call.ReadBudget(); return budget.Budget - budget.Spent; }, out double available))
            {
                attempt.Reserved = amount.Usd;
                return attempt;
            }
            if (call.ApprovedSummary != null || call.TakeApproval?.Invoke() == true) return attempt;
            attempt.Refusal = $"MONEY_BUDGET: the input was not sent. "
                + (sure != Sureness.Unclear
                    ? $"'{Short(attempt.Label)}' on {HostOf(attempt.Tab?.Url) ?? "this page"} would spend {amount}"
                    : $"This checkout page comes to {amount} and this input could be the one that places the order")
                + $", but only ${available:0.00} of the ${budget.Budget:0.00} money budget is left. "
                + (sure != Sureness.Unclear
                    ? "Choose something the budget covers, or go on with work that needs no spending; request_budget_increase kind=money is there if this purchase is essential."
                    : "For anything else on this page, press the control by name or ref (browser op:click or op:physical_click), so it can be told apart from the pay button.");
            return attempt;
        }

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
                    return Note(call, attempt, attempt.Tab?.Url, "may have been placed (the desktop stopped answering during the press)");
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
            bool confirmed = false, failed = false, moved = false;
            for (int look = 0; look < sure switch { Sureness.Commit => 4, Sureness.CheckoutStep => 1, _ => 2 }; look++)
            {
                await call.Delay(TimeSpan.FromSeconds(1.2));
                var tabs = await call.ReadTabs();
                tab = tabs?.FirstOrDefault(t => attempt.Tab != null && t.ID == attempt.Tab.ID)
                    ?? tabs?.FirstOrDefault(t => t.Active);
                page = tab == null ? null : await call.ReadPage(tab);
                if (page == null) continue;
                moved = attempt.Tab == null || !string.Equals(tab!.Url, attempt.Tab.Url, StringComparison.Ordinal);
                confirmed = SaysConfirmed(page.Text) && (moved || !SaysConfirmed(before));
                failed = !confirmed && SaysFailed(page.Text) && (moved || !SaysFailed(before));
                if (confirmed || failed || !beforeCheckout && IsCheckoutUrl(tab!.Url)) break;
            }

            bool nowCheckout = IsCheckoutUrl(tab?.Url);
            bool bought = confirmed || !failed && sure switch
            {
                // "Buy now" on a product page that opened the checkout has bought nothing yet.
                Sureness.Commit => page == null || beforeCheckout || !nowCheckout,
                Sureness.Opener => page == null,
                Sureness.CheckoutStep => false,
                _ => page == null || beforeCheckout && moved && !nowCheckout,
            };
            if (!bought)
                return sure == Sureness.Opener && !failed && !beforeCheckout && !nowCheckout
                    ? "MONEY: nothing was charged to the money budget for that press. If it did buy something, call record_money_spend with the amount."
                    : null;

            var amount = attempt.Amount ?? ParseMoney(attempt.Label) ?? FindTotal(confirmed || attempt.Page == null ? page?.Text : null);
            if (amount is { Usd: <= 0 }) return null; // a free order
            if (amount == null || sure == Sureness.Unclear && !confirmed)
                return Note(call, attempt, attempt.Tab?.Url ?? tab?.Url, "looks to have been placed", amount);

            string where = HostOf(attempt.Tab?.Url) ?? HostOf(tab?.Url) ?? "an unidentified page";
            string description = $"charged automatically when {call.AgentID} pressed "
                + (string.IsNullOrWhiteSpace(attempt.Label) ? "the order button" : $"'{Short(attempt.Label)}'")
                + $" on {where} ({amount}{(confirmed ? ", order confirmed" : "")})";
            bool charged = ledger.Book(call.StewardID, call.AgentID, HostOf(attempt.Tab?.Url) ?? "", amount.Usd, amount.Currency != "USD", confirmed,
                description, DateTime.UtcNow, () => call.Charge(amount.Usd, description));
            var (spent, budget) = call.ReadBudget();
            return charged
                ? $"MONEY: {amount} was charged to the money budget for this purchase (${spent:0.00} of ${budget:0.00} used). It is already recorded, so record_money_spend is not needed for it."
                : $"MONEY: this purchase ({amount}) is already on the money budget; it was not charged again.";
        }

        private string? Note(Call call, Attempt attempt, string? url, string what, Money? amount = null)
        {
            string host = HostOf(url) ?? "an unidentified page";
            string path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : "";
            string advice = "Check the order on the page. If money was spent, call record_money_spend once with the exact amount.";
            if (ledger.ShouldNotify(call.StewardID, host + path, DateTime.UtcNow))
                call.Notify($"Purchase of unknown amount: {call.AgentID} pressed "
                    + (string.IsNullOrWhiteSpace(attempt.Label) ? "a control" : $"'{Short(attempt.Label)}'")
                    + $" on {host}{Short(path)} and an order {what}"
                    + (amount == null ? "." : $"; the page showed {amount}.")
                    + " Nothing was charged to the money budget; the agent was told to record the exact amount.");
            return $"MONEY: an order {what}, but what it cost could not be established. {advice}";
        }

        private static string Short(string? text)
        {
            string clean = Regex.Replace(text ?? "", @"\s+", " ").Trim();
            return clean.Length <= 80 ? clean : clean[..79] + "…";
        }
    }
}
