using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Answers a record_money_spend that is about a purchase already made on a desktop: one the harness charged
    /// itself, or could not price or confirm. That money is gone, so it is put on the budget at once, by the agent
    /// that pressed or the Commander, over the budget or not, and nobody is asked. A spend the Commander announces
    /// before making it is not handled here.
    /// </summary>
    internal sealed class StewardPurchaseRecorder
    {
        private readonly StewardPurchaseLedger ledger;
        public StewardPurchaseRecorder(StewardPurchaseLedger ledger) => this.ledger = ledger;

        /// <summary>(Steward, amount, description) of money that is spent.</summary>
        public required Action<string, double, string> Spend { get; init; }
        /// <summary>(Steward, amount, description) of an automatic charge that is taken back.</summary>
        public required Action<string, double, string> GiveBack { get; init; }
        public required Func<string, string> DescribeBudget { get; init; }

        /// <summary>The value of 'purchase' for a spend that is none of the presses so far.</summary>
        private const string New = "new";

        /// <summary>Null when the call is not about a purchase already made.</summary>
        public (bool Ok, string Text)? Handle(string stewardID, string agentID, string? argsJson)
        {
            JObject args = Parse(argsJson);
            bool commander = string.Equals(agentID, "commander", StringComparison.OrdinalIgnoreCase);
            string purchase = PurchaseOf(args);
            if (purchase.Length > 0 && !IsNew(purchase))
                return RecordByID(stewardID, agentID, commander, purchase, args);

            if (purchase.Length == 0 && Read(args) is { } record)
            {
                DateTime now = DateTime.UtcNow;
                // First: a charge of the same amount may be another purchase, and must not take the record of a press that waits.
                var unpriced = ledger.Unpriced(stewardID, agentID, now);
                if (unpriced.Count == 0 && ledger.ClaimRecorded(stewardID, record.Usd, now) is { } charge)
                {
                    double missing = Math.Round(record.Usd - charge.ChargedUsd, 2);
                    if (missing >= 0.01) Spend(stewardID, missing, $"exact amount of a purchase {charge.Description}: {record.Description}");
                    return (true, $"Already on the money budget: ${charge.ChargedUsd:0.00} was {charge.Description}"
                        + (missing >= 0.01 ? $"; the remaining ${missing:0.00} was added now" : "; it was not counted again")
                        + $". If this was a separate purchase of the same amount, record it once more. {DescribeBudget(stewardID)}");
                }
                // The Commander also records spends it made or will make elsewhere, so without an ID it is asked which
                // one it means: a record on the wrong press cannot be undone. A worker can only mean its own press, but
                // that may be the order a charge was made for already.
                var charged = unpriced.Count == 0 ? null : ledger.FindCharged(stewardID, record.Usd, now);
                if (unpriced.Count > 1 || unpriced.Count == 1 && (commander || charged != null))
                    return (false, "Nothing was recorded yet. If this is for a purchase that waits for its price, call again with its ID and it is recorded at once, without an approval (amount 0 if it bought nothing): "
                        + string.Join("; ", unpriced.Select(e => $"purchase={e.ID} ({e.Description})"))
                        + (charged == null ? "" : $". If you mean purchase={charged.ID}, ${charged.ChargedUsd:0.00} {charged.Description}, it is on the budget already and needs no record")
                        + (commander ? $". For any other spend pass purchase=\"{New}\"." : "."));
                if (unpriced.Count == 1) return Record(stewardID, unpriced[0], record.Usd, record.Description);
                if (ledger.HeldFor(stewardID, agentID, record.Usd, now) is { } held)
                    return (false, $"Nothing was recorded yet. If this is the order you pressed on {held.Sites.LastOrDefault()} and it went through, call again with purchase={held.ID}: "
                        + "it is recorded at once, without an approval. If that order is not placed yet, press it again when it is ready; it is charged by itself."
                        + (commander ? $" For any other spend pass purchase=\"{New}\"." : ""));
            }
            return commander ? null : (false, "Nothing was recorded. You can record only a purchase you made on your own desktop, with the purchase ID its result named and the exact amount. "
                + "Any other spend is the commander's decision: recommend it with send_agent_message.");
        }

        private (bool Ok, string Text) RecordByID(string stewardID, string agentID, bool commander, string purchase, JObject args)
        {
            var entry = ledger.Find(stewardID, purchase);
            if (entry == null)
                return (false, $"No purchase '{purchase}' is known. Use the ID named in the result of the press" + (commander ? $", or purchase=\"{New}\" for a spend not made on a desktop." : "."));
            if (!commander && !string.Equals(entry.AgentID, agentID, StringComparison.OrdinalIgnoreCase))
                return (false, $"Purchase {entry.ID} was pressed by {entry.AgentID}; it or the commander records it.");
            double usd = ReadAmount(args) ?? -1;
            if (!double.IsFinite(usd) || usd < 0)
                return (false, "Provide 'amount', what the purchase cost in USD (0 if nothing was spent).");
            string description = (args["description"]?.ToString() ?? "").Trim();
            if (description.Length == 0) return (false, "Provide a 'description' of the spend.");
            if (usd >= entry.ChargedUsd - 0.005) return Record(stewardID, entry, usd, description);

            if (!commander)
                return (false, $"${entry.ChargedUsd:0.00} is on the budget for purchase {entry.ID}, and only the commander can lower that. Send it the ID, the exact amount and the reason with send_agent_message.");
            if (entry.Corrected) return (false, $"Purchase {entry.ID} was corrected once already; ${entry.ChargedUsd:0.00} stays on the budget for it.");
            double before = entry.ChargedUsd;
            double back = ledger.Correct(stewardID, entry, usd, given =>
                GiveBack(stewardID, given, $"The commander lowered the automatic charge of ${before:0.00} for purchase {entry.ID} ({entry.Description}) by ${given:0.00}: {description}"));
            return back > 0 ? (true, $"Corrected: ${back:0.00} went back to the money budget for purchase {entry.ID}. {DescribeBudget(stewardID)}")
                : (false, $"Purchase {entry.ID} was not charged automatically but recorded by an agent, so it cannot be lowered.");
        }

        private (bool Ok, string Text) Record(string stewardID, StewardPurchaseLedger.Entry entry, double usd, string description)
        {
            string pressed = entry.Description;
            var (added, ahead) = ledger.RecordMade(stewardID, entry, usd, description, DateTime.UtcNow,
                due => Spend(stewardID, due, $"{description} (purchase {entry.ID}: {pressed})"));
            if (ahead > 0)
            {
                // An ID of its own: the money for a separate order is spent, so its record must not wait or pay for a later press.
                string separate = ledger.SetAside(stewardID, new(entry.AgentID, entry.Sites.LastOrDefault() ?? "", ""), $"a separate order besides {entry.ID}: {pressed}", DateTime.UtcNow);
                return (true, $"Purchase {entry.ID} ({pressed}) is on the money budget from the ${ahead:0.00} recorded before it was made"
                    + (added > 0 ? $"; the remaining ${added:0.00} was added now" : "; it was not counted again")
                    + $". If it was a separate purchase, record it once more with purchase={separate}: that is recorded at once, without an approval. {DescribeBudget(stewardID)}");
            }
            return (true, (added > 0 ? $"Recorded ${added:0.00} for purchase {entry.ID} ({pressed})."
                    : usd > 0 ? $"Purchase {entry.ID} is already on the money budget; nothing was added."
                    : $"Noted that purchase {entry.ID} cost nothing.") + " " + DescribeBudget(stewardID));
        }

        private static JObject Parse(string? argsJson)
        {
            try { return JObject.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson); }
            catch (JsonException) { return new JObject(); }
        }

        private static string PurchaseOf(JObject args) => (args["purchase"]?.ToString() ?? "").Trim();
        private static bool IsNew(string purchase) => string.Equals(purchase, New, StringComparison.OrdinalIgnoreCase);

        /// <summary>The amount and description of a valid record_money_spend call, and whether it says that it is for
        /// none of the presses so far; or null.</summary>
        internal static (double Usd, string Description, bool Separate)? Read(string? argsJson)
        {
            JObject args = Parse(argsJson);
            return Read(args) is { } record ? (record.Usd, record.Description, IsNew(PurchaseOf(args))) : null;
        }

        private static (double Usd, string Description)? Read(JObject args)
        {
            string description = (args["description"]?.ToString() ?? "").Trim();
            return ReadAmount(args) is { } amount && double.IsFinite(amount) && amount > 0 && description.Length > 0 ? (amount, description) : null;
        }

        private static double? ReadAmount(JObject args)
        {
            try { return (double?)args["amount"]; }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidCastException or OverflowException) { return null; }
        }
    }
}
