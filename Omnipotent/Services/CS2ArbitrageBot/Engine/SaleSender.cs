using Newtonsoft.Json.Linq;
using Omnipotent.Services.CS2ArbitrageBot.CSFloat;
using Omnipotent.Services.CS2ArbitrageBot.Steam;
using System.Security.Cryptography;
using System.Text;
using static Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs.Scanalytics;

namespace Omnipotent.Services.CS2ArbitrageBot.Engine
{
    public enum SaleSendingState
    {
        /// <summary>Switched off in the settings.</summary>
        Off,
        /// <summary>No identity secret has been entered, so the bot could not confirm a trade.</summary>
        NeedsSecret,
        /// <summary>A secret is there and has not been tried yet.</summary>
        Checking,
        /// <summary>Steam accepted the bot's signature: it can confirm what it sends.</summary>
        Ready,
        Problem,
    }

    /// <summary>What became of an identity secret Klives handed over.</summary>
    internal enum SecretEntry
    {
        /// <summary>Steam accepted it just now, and it is saved.</summary>
        Works,
        /// <summary>Saved, but Steam couldn't be asked yet; the bot keeps trying it.</summary>
        SavedUntested,
        /// <summary>Not this account's identity secret. Not saved.</summary>
        Refused,
        /// <summary>Not saved, for a reason that isn't the secret's.</summary>
        NotSaved,
    }

    /// <summary>Whether the bot can send sold items by itself, for the status page.</summary>
    /// <param name="SinceUtc">Since when the state has been what it is (a problem that lasts is worth a message; one failed check isn't).</param>
    public sealed record SaleSendingStatus(SaleSendingState State, string? Problem, DateTime? CheckedUtc, DateTime? SinceUtc = null);

    /// <summary>What Klives can do about a sale the bot can't finish. Saved by number: add new ones at the end.</summary>
    public enum DeliveryHelp
    {
        /// <summary>Send the item: no trade offer is out.</summary>
        Send,
        /// <summary>Confirm the offer that is there in the Steam app.</summary>
        Confirm,
        /// <summary>The offer is over (declined, cancelled); the bot doesn't send another by itself.</summary>
        SendAgain,
        /// <summary>The buyer has the offer, but CSFloat still shows the sale as not accepted.</summary>
        AcceptSale,
        /// <summary>The buyer asked to cancel: nothing may be sent any more.</summary>
        AgreeToCancel,
        /// <summary>CSFloat is about to cancel the sale: nothing may be sent any more.</summary>
        LeaveIt,
        /// <summary>Something doesn't add up; only a person can judge it.</summary>
        Look,
        /// <summary>Nothing: CSFloat shows the sale as accepted and its offer as sent, though the bot can't check that itself.</summary>
        Nothing,
    }

    /// <summary>A CSFloat sale that has to be delivered: which item, to whom, by when.</summary>
    internal sealed record SaleToSend(string TradeId, string AssetId, string BuyerSteamId64, string TradeToken, bool Accepted, bool CancelAsked, string? LinkedOfferId, int LinkedOfferState, DateTime DeadlineUtc);

    /// <summary>
    /// Sends an item that sold on CSFloat: accepts the sale, makes the Steam trade offer, does the mobile confirmation
    /// and tells CSFloat. CSFloat gives the seller two hours, so an offer that then waits for a phone is no use.
    /// <para>
    /// The rule behind the order of the steps: nothing is accepted or sent until Steam has just accepted the bot's own
    /// signature for the confirmations (<see cref="SteamTradeDesk.ReadConfirmationsAsync"/>). If it hasn't, the sale is
    /// left exactly as it was and Klives is told while there is still time to send it by hand.
    /// </para>
    /// An offer gives away an item for nothing on Steam's side, so it is only ever made for a sale of a listing the bot
    /// put up, with exactly that one item, to the buyer CSFloat names; and it is taken back when the sale falls through.
    /// </summary>
    internal sealed class SaleSender
    {
        /// <summary>No new offer is made this close to CSFloat's deadline: the sale could be cancelled while it is on its way.</summary>
        internal static readonly TimeSpan LastSendBefore = TimeSpan.FromMinutes(5);
        /// <summary>
        /// How long to wait after each try but the last. At first because an offer takes Steam a moment to show, and a second
        /// try inside that could send twice; then longer, so that the tries outlast half an hour of trouble at Steam.
        /// </summary>
        private static readonly TimeSpan[] AfterAttempt = { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20) };
        internal static readonly int MaxAttempts = AfterAttempt.Length + 1;
        internal static readonly TimeSpan ReadyRecheck = TimeSpan.FromHours(6);
        internal static readonly TimeSpan ProblemRecheck = TimeSpan.FromMinutes(10);
        internal static readonly TimeSpan ReportAgainAfter = TimeSpan.FromHours(1);
        private const int ConfirmTries = 4;
        private static readonly TimeSpan ConfirmTryEvery = TimeSpan.FromSeconds(3);

        private readonly SteamTradeDesk desk;
        private readonly CSFloatWrapper csfloat;
        private readonly IConfirmationSigner signer;
        private readonly Func<Task<string?>> ourSteamId64;
        private readonly Func<PurchasedListing, Task> save;
        private readonly Func<string, Task> log;
        private readonly Func<DateTime> utcNow;
        private readonly Func<TimeSpan, CancellationToken, Task> delay;
        private string? checkedSecret;
        private volatile SaleSendingStatus status = new(SaleSendingState.NeedsSecret, null, null);

        public SaleSender(SteamTradeDesk desk, CSFloatWrapper csfloat, IConfirmationSigner signer, Func<Task<string?>> ourSteamId64,
            Func<PurchasedListing, Task> save, Func<string, Task> log, Func<DateTime>? utcNow = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
        {
            this.desk = desk;
            this.csfloat = csfloat;
            this.signer = signer;
            this.ourSteamId64 = ourSteamId64;
            this.save = save;
            this.log = log;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
            this.delay = delay ?? Task.Delay;
        }

        public SaleSendingStatus Status => status;

        // ───────────────────────────── Can the bot confirm? ─────────────────────────────

        /// <summary>
        /// Keeps <see cref="Status"/> true: tries the secret when it is new, every few hours while it works and every few
        /// minutes while it doesn't, so a secret that stopped working is known before the next sale and not during it.
        /// </summary>
        public async Task RefreshStatusAsync(bool enabled, CancellationToken ct)
        {
            if (!enabled) { status = new(SaleSendingState.Off, null, null); checkedSecret = null; return; }
            if (signer.KeptSecret is not { } kept) { status = new(SaleSendingState.NeedsSecret, null, null); checkedSecret = null; return; }
            var last = status;
            if (kept != checkedSecret) status = last = new(SaleSendingState.Checking, null, null);
            else if (last.CheckedUtc is DateTime at && utcNow() - at < (last.State == SaleSendingState.Ready ? ReadyRecheck : ProblemRecheck)) return;
            checkedSecret = kept;
            try { await ProveAsync(ct); }
            catch (OperationCanceledException)
            {
                if (signer.KeptSecret == kept) Checked(SaleSendingState.Problem, "Steam took too long to answer"); // not one that was replaced meanwhile
                throw;
            }
        }

        /// <summary>Whether Steam accepts a confirmation request signed with the kept secret right now; otherwise why not.</summary>
        private async Task<(bool Works, string? Problem, bool Definite)> ProveAsync(CancellationToken ct)
        {
            if (signer.KeptSecret == null) { status = new(SaleSendingState.NeedsSecret, null, null); return (false, "no Steam identity secret has been entered", true); }
            string? tried = signer.KeptSecret;
            bool workedLastTime = status.State == SaleSendingState.Ready;
            var answer = await desk.ReadConfirmationsAsync(signer, ct);
            // Replaced or removed while Steam was asked: this answer says nothing about the one that is kept now.
            if (signer.KeptSecret == tried) Checked(answer.Ok ? SaleSendingState.Ready : SaleSendingState.Problem, answer.Problem);
            // Steam also says no when something is wrong on its side, so one refusal of a secret that worked isn't the last word.
            return (answer.Ok, answer.Problem, answer.Definite && !workedLastTime);
        }

        /// <summary>Signs with a secret that isn't kept yet, to try it; gone after that.</summary>
        private sealed class TrialSigner(byte[] secret) : IConfirmationSigner
        {
            public string? KeptSecret => null;
            public string Sign(long steamTime) => SteamTradeDesk.Sign(secret, steamTime, SteamTradeDesk.ConfirmationTag);
        }

        /// <summary>
        /// Takes a secret Klives hands over: it is tried on Steam first (a request that only reads) and saved unless Steam
        /// turns it down. One that couldn't be tried is saved too, but never over one that is already there: that may be
        /// the right one and this the file's other secret. The answer never repeats what was entered.
        /// </summary>
        /// <param name="ownerSteamId64">The account the authenticator file says it belongs to, when it came from a file.</param>
        public async Task<(SecretEntry Outcome, string Message)> TakeSecretAsync(string? text, string? ownerSteamId64, bool enabled, Func<byte[], Task<bool>> store, CancellationToken ct)
        {
            if (SteamTradeDesk.ReadIdentitySecret(text) is not { } secret)
                return (SecretEntry.Refused, "That isn't an identity secret: it is 28 characters long and ends in =.");
            try { return await TryAndKeepAsync(secret, ownerSteamId64, enabled, store, ct); }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }

        private async Task<(SecretEntry Outcome, string Message)> TryAndKeepAsync(byte[] secret, string? ownerSteamId64, bool enabled, Func<byte[], Task<bool>> store, CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(ownerSteamId64) && await ourSteamId64() is { Length: > 0 } us && ownerSteamId64.Trim() != us)
                return (SecretEntry.Refused, "That file belongs to another Steam account than the one the bot trades with.");

            var answer = await desk.ReadConfirmationsAsync(new TrialSigner(secret), ct);
            if (!answer.Ok && answer.Definite)
                return (SecretEntry.Refused, $"{answer.Problem}. The file holds two secrets that look alike: it has to be identity_secret, not shared_secret, and from this Steam account's current authenticator.");
            if (!answer.Ok && signer.KeptSecret != null)
                return (SecretEntry.NotSaved, $"Couldn't try it ({answer.Problem}), so the secret that was already saved was kept. Try again in a few minutes.");

            if (!await store(secret)) return (SecretEntry.NotSaved, "It couldn't be saved on the server. Nothing has changed.");
            checkedSecret = answer.Ok ? signer.KeptSecret : null; // an untested one is tried again at the next check
            if (enabled) Checked(answer.Ok ? SaleSendingState.Ready : SaleSendingState.Problem, answer.Problem);
            return answer.Ok
                ? (SecretEntry.Works, enabled ? "Steam accepted it. The bot now sends and confirms sold items itself." : "Steam accepted it. Sending sold items is switched off in the bot's settings, so nothing is sent until you turn it on.")
                : (SecretEntry.SavedUntested, $"Saved, but it couldn't be tried yet: {answer.Problem}. The bot keeps trying, and sends nothing until Steam has accepted it.");
        }

        private void Checked(SaleSendingState state, string? problem)
        {
            DateTime now = utcNow();
            status = new(state, problem, now, status.State == state && status.SinceUtc is DateTime since ? since : now);
        }

        // ───────────────────────────── Which sale? ─────────────────────────────

        /// <summary>
        /// The delivery a CSFloat trade asks for, or why the bot must not make it. Pure. Everything the offer will contain
        /// comes from here, so each field is checked against something else: the listing is the one the bot put up, the
        /// seller is this account, and the trade link belongs to the buyer CSFloat names.
        /// </summary>
        internal static (SaleToSend? Sale, string? Problem) ReadSale(PurchasedListing p, JObject trade, string? ourSteamId64)
        {
            string tradeId = Str(trade["id"]);
            var contract = trade["contract"] as JObject;
            var item = contract?["item"] as JObject;
            string contractId = Str(trade["contract_id"]) is { Length: > 0 } direct ? direct : Str(contract?["id"]);
            if (tradeId.Length == 0) return (null, "CSFloat's sale has no id");
            if (string.IsNullOrEmpty(p.CSFloatResaleListingID) || contractId != p.CSFloatResaleListingID) return (null, "the sale isn't for the listing the bot put up");
            if (string.IsNullOrEmpty(ourSteamId64) || Str(trade["seller_id"]) != ourSteamId64) return (null, "CSFloat's sale names another seller than the bot's Steam account");
            if (Str(item?["market_hash_name"]) is { Length: > 0 } itemName && itemName != p.ItemMarketHashName) return (null, $"the sale is for {itemName}, not {p.ItemMarketHashName}");
            string assetId = Str(item?["asset_id"]);
            if (assetId.Length == 0 || !assetId.All(char.IsAsciiDigit)) return (null, "CSFloat's sale doesn't say which item was sold");
            string buyer = Str(trade["buyer_id"]);
            string account = SteamTradeDesk.AccountIdOf(buyer);
            if (account.Length == 0 || buyer == ourSteamId64) return (null, "CSFloat's sale doesn't name a buyer");

            var (partner, token) = ReadTradeLink(Str(trade["trade_url"]));
            if (token.Length == 0) token = Str(trade["trade_token"]);
            else if (partner != account) return (null, "the trade link on the sale belongs to someone other than the buyer");
            if (token.Length == 0) return (null, "CSFloat's sale has no trade link for the buyer");

            DateTime soldUtc = TradeProgress.ReadUtc(trade["created_at"]) ?? p.ResaleSoldAtUtc;
            return (new SaleToSend(tradeId, assetId, buyer, token, TradeProgress.ReadUtc(trade["accepted_at"]) != null, AsksToCancel(trade),
                LinkedOffer(trade), LinkedState(trade), soldUtc + RelistReconciliation.SendDeadline), null);
        }

        /// <summary>The partner and token of a Steam trade link; empty when it isn't one.</summary>
        internal static (string Partner, string Token) ReadTradeLink(string link)
        {
            if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.Host != "steamcommunity.com"
                || uri.AbsolutePath.TrimEnd('/') != "/tradeoffer/new") return ("", "");
            string partner = "", token = "";
            foreach (string pair in uri.Query.TrimStart('?').Split('&'))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                string value = Uri.UnescapeDataString(pair[(eq + 1)..]);
                if (pair[..eq] == "partner") partner = value;
                else if (pair[..eq] == "token") token = value;
            }
            return partner.Length > 0 && token.Length > 0 ? (partner, token) : ("", "");
        }

        /// <summary>An offer for this position may still be open on Steam, so the item must not be sold again yet.</summary>
        internal static bool HasOpenDelivery(PurchasedListing p) => !string.IsNullOrEmpty(p.DeliveryTradeId) && p.DeliveryAcceptedUtc == default;

        /// <summary>The last buyer took this position's unit. If it ever comes back, Steam gives it a new id.</summary>
        internal static bool BuyerTookTheUnit(PurchasedListing p) => !string.IsNullOrEmpty(p.DeliveryTradeId) && p.DeliveryAcceptedUtc != default;

        /// <summary>CSFloat's trades say it has a buyer, or its trade offer may still be open: the trade check has it, and nothing else may settle it.</summary>
        internal static bool IsBeingDelivered(PurchasedListing p) => IsSold(p) || HasOpenDelivery(p);

        private static bool IsSold(PurchasedListing p) => p.CurrentStrategicStage == StrategicStages.WaitingForCSFloatResale && p.LastTradeState is "resale:queued" or "resale:pending";

        internal const string UnitTaken = "the last buyer has this position's unit, and it can't be told from another one of the same item, so nothing was put up for sale";

        internal static bool IsOpenSale(JObject? trade) => Str(trade?["state"]).ToLowerInvariant() is "queued" or "pending";

        /// <summary>The buyer asked CSFloat to cancel, and CSFloat waits for the seller to agree.</summary>
        internal static bool AsksToCancel(JObject? trade) => Str(trade?["wait_for_cancel_ping"]).Equals("true", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Whether an offer the bot made (or may have made) has to be taken back: its sale was cancelled, or the position
        /// has moved on to a new sale or back to being sold. A sale that is merely missing from the list says nothing.
        /// </summary>
        internal static bool MustWithdraw(PurchasedListing p, JObject? tradeOfDelivery)
        {
            if (!HasOpenDelivery(p)) return false;
            if (tradeOfDelivery != null) return FellThrough(tradeOfDelivery);
            return p.CurrentStrategicStage == StrategicStages.JustRetrieved;
        }

        /// <summary>The same, or a newer sale of the listing is open.</summary>
        private static bool MustWithdraw(PurchasedListing p, JObject? tradeOfDelivery, string? open) =>
            MustWithdraw(p, tradeOfDelivery) || (HasOpenDelivery(p) && open != null && open != p.DeliveryTradeId);

        private static bool IsSameDelivery(PurchasedListing p, JObject trade) =>
            p.DeliveryAssetId.Length > 0 && Str(((trade["contract"] as JObject)?["item"] as JObject)?["asset_id"]) == p.DeliveryAssetId && Str(trade["buyer_id"]) == p.DeliveryBuyerSteamId;

        private static bool FellThrough(JObject? trade) => Str(trade?["state"]).ToLowerInvariant() is "cancelled" or "failed";

        /// <summary>The id of the sale that is open for this position right now, if there is one.</summary>
        internal static string? OpenSaleId(PurchasedListing p, JObject? newestTrade) =>
            p.CurrentStrategicStage == StrategicStages.WaitingForCSFloatResale && IsOpenSale(newestTrade) ? Str(newestTrade!["id"]) : null;

        /// <summary>
        /// Items in offers that may still be open. No position may sell one of these: units without a float look alike,
        /// so another position could otherwise pick the very unit an old buyer can still take.
        /// </summary>
        internal static HashSet<string> UnitsInOpenOffers(IEnumerable<PurchasedListing> positions) =>
            positions.Where(o => HasOpenDelivery(o) && o.DeliveryAssetId.Length > 0).Select(o => o.DeliveryAssetId).ToHashSet(StringComparer.Ordinal);

        // ───────────────────────────── Sending ─────────────────────────────

        /// <summary>
        /// What one trade check did for a position: the open sale it has (if any), and whether what is in the way
        /// (<see cref="PurchasedListing.DeliveryProblem"/>) won't go away by itself, so Klives should hear about it now.
        /// </summary>
        /// <param name="OfLostSale">The problem is what is left of an earlier sale that fell through, not the open sale's.</param>
        internal readonly record struct DeliveryTurn(string? OpenSaleId, bool NeedsKlives, bool OfLostSale = false);

        /// <summary>
        /// Everything a trade check has to do for one position: take back the offer of a sale that fell through, then
        /// take the open sale as far as it will go. Safe to call again after a crash or an unclear answer at any step.
        /// With <paramref name="maySend"/> false nothing new is sent or confirmed, but an offer that is already out is
        /// still followed and, if need be, taken back.
        /// </summary>
        public async Task<DeliveryTurn> TakeTurnAsync(PurchasedListing p, JObject? tradeOfDelivery, JObject? newestTrade, bool maySend, CancellationToken ct)
        {
            string? open = OpenSaleId(p, newestTrade);
            if (open != null && open != p.DeliveryTradeId && HasOpenDelivery(p) && IsSameDelivery(p, newestTrade!))
            {
                // The same buyer bought the same item again: whichever offer is out (Klives may have made one for this
                // sale by now) is right for it, so it is taken over below rather than taken back.
                Forget(p);
                await save(p);
            }
            if (MustWithdraw(p, tradeOfDelivery, open))
            {
                var (over, tookBack, needsKlives) = await WithdrawAsync(p, LinkedOffer(tradeOfDelivery), ct);
                if (!over) return new(open, needsKlives, OfLostSale: true);
                // Steam's list can show the offer as open for a moment longer, which would look like someone else's.
                if (tookBack) return new(open, false);
            }
            else if (open == null && p.DeliveryAcceptedUtc != default && FellThrough(tradeOfDelivery)
                     && p.CurrentStrategicStage is StrategicStages.JustRetrieved or StrategicStages.WaitingForCSFloatResale)
                return new(null, await StoppedAsync(p, BuyerHasIt, true), OfLostSale: true);

            if (open == null)
            {
                // What was in the way of a sale that is settled or gone says nothing any more. (One that is only missing
                // from the list keeps it.)
                bool settled = tradeOfDelivery != null && !FellThrough(tradeOfDelivery);
                bool outOfSight = newestTrade == null && IsSold(p);
                if ((p.DeliveryTradeId.Length == 0 && !outOfSight) || settled || p.CurrentStrategicStage == StrategicStages.StrategyCompleted) await NoProblemAsync(p);
                return new(null, false);
            }
            if (!maySend && open != p.DeliveryTradeId)
            {
                // Something was in the way of this very sale before sending was switched off. Klives may have been told that
                // the bot sends it, so now they hear at once that it doesn't.
                if (p.DeliveryProblem.Length > 0 && p.DeliveryProblemSaleId == open) return new(open, await StoppedAsync(p, WhyNot, true, HelpNow(p, newestTrade!)));
                await NoProblemAsync(p); // it was an earlier sale's
                return new(open, false);
            }
            return new(open, await AdvanceAsync(p, newestTrade!, maySend, ct));
        }

        /// <summary>A turn that was cut short: noted, so that Klives hears about it if it keeps happening.</summary>
        public static DeliveryTurn Interrupted(PurchasedListing p, JObject? tradeOfDelivery, JObject? newestTrade, string problem)
        {
            string? open = OpenSaleId(p, newestTrade);
            bool ofLostSale = MustWithdraw(p, tradeOfDelivery, open);
            if (open != null || ofLostSale) (p.DeliveryProblem, p.DeliveryProblemSaleId) = (problem, open ?? "");
            if (open != null) p.DeliveryHelp = HelpNow(p, newestTrade!);
            return new(open, false, ofLostSale);
        }

        /// <summary>How long an offer that can't be read by its id must be missing from Steam's own list to count as gone.</summary>
        internal static readonly TimeSpan GoneAfter = TimeSpan.FromDays(1);
        private const string ItemIsInABiggerOffer = "the item is in another trade offer to them, together with something else. The bot leaves that one alone";
        private const string BuyerHasIt = "CSFloat cancelled the sale, but the buyer has accepted the trade offer and has the item";

        private async Task<bool> AdvanceAsync(PurchasedListing p, JObject trade, bool maySend, CancellationToken ct)
        {
            try
            {
                return await StepAsync(p, trade, maySend, ct);
            }
            catch (Exception ex) when (IsCSFloats(ex, ct))
            {
                var (problem, refused) = Explain(ex);
                return await StoppedAsync(p, problem, refused, HelpNow(p, trade));
            }
        }

        /// <summary>What a request to CSFloat can end in; the turn's own time limit is not among them.</summary>
        private static bool IsCSFloats(Exception ex, CancellationToken ct) =>
            ex is CSFloatAuthException or CSFloatRateLimitedException or HttpRequestException or Newtonsoft.Json.JsonException || (ex is OperationCanceledException && !ct.IsCancellationRequested);

        /// <summary>
        /// What CSFloat's failure means. Refused: it answered and said no, so asking again won't change it. A 403 that isn't
        /// about the key comes from the protection in front of CSFloat, and passes.
        /// </summary>
        private static (string Problem, bool Refused) Explain(Exception ex) => ex switch
        {
            CSFloatAuthException => ("CSFloat doesn't let the bot do this with its API key: " + ex.Message, true),
            HttpRequestException { StatusCode: { } code } when (int)code is >= 400 and < 500 and not (403 or 408) => ("CSFloat refused: " + ex.Message, true),
            _ => ("CSFloat couldn't be asked: " + ex.Message, false),
        };

        /// <summary>What is left to do by hand for this sale, going by how far the bot got.</summary>
        private static DeliveryHelp HelpNow(PurchasedListing p, JObject trade) =>
            AsksToCancel(trade) ? DeliveryHelp.AgreeToCancel
            // Klives has sent it already, perhaps because the bot asked.
            : LinkedState(trade) is SteamSentOffer.Active or SteamSentOffer.Accepted ? (TradeProgress.ReadUtc(trade["accepted_at"]) != null ? DeliveryHelp.Nothing : DeliveryHelp.AcceptSale)
            : p.DeliveryTradeId == Str(trade["id"]) && p.DeliveryOfferId.Length > 0 && p.DeliveryConfirmedUtc == default ? DeliveryHelp.Confirm : DeliveryHelp.Send;

        private async Task<bool> StepAsync(PurchasedListing p, JObject trade, bool maySend, CancellationToken ct)
        {
            if (p.DeliveryAcceptedUtc != default && p.DeliveryTradeId == Str(trade["id"]) && TradeProgress.ReadUtc(trade["accepted_at"]) != null)
            {
                // The buyer has the item and CSFloat knows: the rest is CSFloat's own wait.
                if (LinkedOffer(trade) == p.DeliveryOfferId && LinkedState(trade) == SteamSentOffer.Accepted) { await NoProblemAsync(p); return false; }
                if (p.DeliveryProblem.Length == 0 && utcNow() - p.DeliveryReportedUtc < ReportAgainAfter) return false; // told, not shown yet
            }

            string? us = await ourSteamId64();
            if (string.IsNullOrEmpty(us)) return await StoppedAsync(p, "the bot isn't signed in to Steam", false, HelpNow(p, trade));
            var (sale, problem) = ReadSale(p, trade, us);
            if (sale == null)
            {
                // The list leaves some fields out; the trade itself has them all.
                trade = await csfloat.GetTradeAsync(Str(trade["id"]), ct);
                (sale, problem) = ReadSale(p, trade, us);
                if (sale == null) return await StoppedAsync(p, problem!, true, DeliveryHelp.Look);
            }
            if (!IsOpenSale(trade)) return false;

            // What is on record can still be an earlier sale's: its offer is over by now (taken back, or accepted before the
            // item came back). It stays there until the bot takes this sale on, because it says that a buyer has the unit.
            string knownOffer = p.DeliveryTradeId == sale.TradeId ? p.DeliveryOfferId : "";
            SteamSentOffer? offer = null;
            if (knownOffer.Length > 0)
            {
                var read = await desk.ReadOfferAsync(knownOffer, ct);
                if (!read.Ok) return await StoppedAsync(p, read.Problem!, false, HelpNow(p, trade));
                offer = read.Value;
            }
            if (sale.CancelAsked || offer is not { IsOver: false })
            {
                var read = await ReadOffersOfDeliveryAsync(p, sale.TradeId, sale.AssetId, sale.BuyerSteamId64, sale.LinkedOfferId, ct);
                if ((read.Problem ?? read.Value!.Unreadable) is { } unread) return await StoppedAsync(p, unread, false, HelpNow(p, trade));
                if (sale.CancelAsked) return await AgreeToCancelAsync(p, sale, read.Value!, us, ct);
                if (read.Value!.Current is { } current && current.OfferId != offer?.OfferId)
                {
                    // Made by an attempt whose answer never arrived, or by Klives (also after the bot's own was turned
                    // down): either way this is the sale's offer now, and there must not be another one.
                    Take(p, sale);
                    p.DeliveryOfferId = current.OfferId;
                    p.DeliveryOfferMadeByBot = p.DeliveryConfirmedByBot = false;
                    p.DeliveryConfirmedUtc = default;
                    p.DeliveryTold = "";
                    await save(p);
                    offer = current;
                }
                else if (offer == null && read.Value.Elsewhere) return await StoppedAsync(p, "the item is already in another trade offer the bot didn't make for this sale", true, DeliveryHelp.Look);
            }

            if (offer != null) return await FollowAsync(p, sale, offer, us, justMade: false, maySend, ct);
            if (!maySend) return false;
            var (made, stop) = await SendAsync(p, sale, us, ct);
            return made == null ? stop : await FollowAsync(p, sale with { Accepted = true }, made, us, justMade: true, maySend, ct);
        }

        /// <summary>The offers on Steam that decide a delivery.</summary>
        /// <param name="Own">Offers of this item to this buyer that are open or went through, whoever made them. There can be two: Klives may send one by hand while the bot's is still there.</param>
        /// <param name="Elsewhere">The item is in an open or finished offer that isn't for this sale.</param>
        /// <param name="WithMore">One of those is with this very buyer, together with something else: a deal only Klives can judge.</param>
        /// <param name="Unreadable">An offer whose id is known is in no list and can't be read by itself; why.</param>
        private sealed record DeliveryOffers(IReadOnlyList<SteamSentOffer> Own, bool Elsewhere, bool WithMore, string? Unreadable)
        {
            public SteamSentOffer? Taken => Own.FirstOrDefault(o => o.ItemHasLeft);
            /// <summary>The one that counts: what the buyer accepted, or else what they can accept.</summary>
            public SteamSentOffer? Current => Taken ?? Own.FirstOrDefault(o => o.State == SteamSentOffer.Active) ?? Own.FirstOrDefault();
        }

        /// <summary>
        /// Every offer of this delivery: from the list of sent offers, and by itself each one whose id is known, because
        /// the list can lag behind. The one the bot made says nothing about another that Klives sent, so nothing is
        /// cancelled, forgotten or sent on the word of a single offer.
        /// </summary>
        private async Task<SteamAnswer<DeliveryOffers>> ReadOffersOfDeliveryAsync(PurchasedListing p, string saleId, string assetId, string buyer, string? linkedOfferId, CancellationToken ct)
        {
            bool onRecord = p.DeliveryTradeId == saleId;
            string knownOffer = onRecord ? p.DeliveryOfferId : "";
            var sent = await ReadOffersOfAsync(assetId, afterASend: onRecord && p.DeliveryAttempts > 0, ct);
            if (!sent.Ok) return sent.As<DeliveryOffers>();
            var offers = sent.Value!.ToList();
            string? unreadable = null;
            foreach (string id in new[] { knownOffer, linkedOfferId ?? "" }.Where(id => id.Length > 0).Distinct().ToList())
            {
                var read = await desk.ReadOfferAsync(id, ct);
                if (!read.Ok)
                {
                    if (!offers.Any(o => o.OfferId == id)) unreadable = read.Problem;
                    continue; // the list's word will do
                }
                offers.RemoveAll(o => o.OfferId == id);
                offers.Insert(0, read.Value!);
            }
            var withItem = offers.Where(o => !o.IsOver && o.GivenAssetIds.Contains(assetId)).ToList();
            bool IsOwn(SteamSentOffer o) => o.IsSaleOf(assetId, buyer) || o.OfferId == knownOffer;
            var others = withItem.Where(o => !IsOwn(o)).ToList();
            return new(new DeliveryOffers(withItem.Where(IsOwn).ToList(), others.Count > 0, others.Any(o => o.PartnerSteamId64 == buyer), unreadable));
        }

        /// <summary>The sent offers. After a send that got no clear answer, one look without the item in it isn't believed.</summary>
        private async Task<SteamAnswer<IReadOnlyList<SteamSentOffer>>> ReadOffersOfAsync(string assetId, bool afterASend, CancellationToken ct)
        {
            var sent = await desk.ReadSentOffersAsync(ct);
            if (!sent.Ok || !afterASend || sent.Value!.Any(o => o.GivenAssetIds.Contains(assetId))) return sent;
            await delay(ConfirmTryEvery, ct);
            return await desk.ReadSentOffersAsync(ct);
        }

        private async Task<(SteamSentOffer? Offer, bool Stop)> SendAsync(PurchasedListing p, SaleToSend sale, string us, CancellationToken ct)
        {
            DateTime now = utcNow();
            bool triedBefore = p.DeliveryTradeId == sale.TradeId;
            if (now > sale.DeadlineUtc - LastSendBefore) return (null, await StoppedAsync(p, "there is too little time left to send it safely", true, DeliveryHelp.LeaveIt));
            if (triedBefore && p.DeliveryAttempts >= MaxAttempts) return (null, await StoppedAsync(p, p.DeliveryProblem.Length > 0 ? p.DeliveryProblem : $"it was tried {MaxAttempts} times", true));
            if (triedBefore && p.DeliveryAttempts > 0 && now - p.DeliveryLastAttemptUtc < AfterAttempt[p.DeliveryAttempts - 1]) return (null, false);

            // The rule: prove the confirmation works before accepting anything.
            var (works, problem, definite) = await ProveAsync(ct);
            if (!works) return (null, await StoppedAsync(p, problem!, definite));

            var hold = await desk.ReadTradeHoldAsync(sale.BuyerSteamId64, sale.TradeToken, ct);
            if (!hold.Ok) return (null, await StoppedAsync(p, hold.Problem!, false));
            if (hold.Value.Ours > TimeSpan.Zero) return (null, await StoppedAsync(p, $"Steam would hold the trade for {Days(hold.Value.Ours)} because of this account's Steam Guard", true));
            if (hold.Value.Theirs > TimeSpan.Zero) return (null, await StoppedAsync(p, $"Steam would hold the trade for {Days(hold.Value.Theirs)} because of the buyer's Steam Guard", true));

            if (await AcceptIfStillOpenAsync(p, sale, us, ct) is { } changed) return (null, await StoppedAsync(p, changed, false));

            Take(p, sale);
            p.DeliveryAttempts++;
            p.DeliveryLastAttemptUtc = utcNow();
            await save(p); // before the offer: whatever happens next, the bot knows to look for it
            var sent = await desk.SendItemAsync(sale.BuyerSteamId64, sale.TradeToken, sale.AssetId, $"CSFloat Market Trade Offer #{sale.TradeId}", ct);
            // Steam refuses a good offer now and then too (its items take a moment to load), so Klives hears when all tries are used up.
            if (!sent.Ok) return (null, await StoppedAsync(p, sent.Problem!, sent.Definite && p.DeliveryAttempts >= MaxAttempts));
            p.DeliveryOfferId = sent.Value!;
            p.DeliveryOfferMadeByBot = true;
            await save(p);
            var made = new SteamSentOffer(sent.Value!, SteamSentOffer.NeedsConfirmation, sale.BuyerSteamId64, new[] { sale.AssetId }, 0,
                new DateTimeOffset(utcNow()).ToUnixTimeSeconds(), new DateTimeOffset(utcNow()).ToUnixTimeSeconds());
            return (made, false);
        }

        /// <summary>
        /// Reads the sale as it is this second (the list it came from can be minutes old, and a buyer can back out) and
        /// accepts it if that hasn't been done. Null when it is accepted and unchanged; otherwise why to look again.
        /// </summary>
        private async Task<string?> AcceptIfStillOpenAsync(PurchasedListing p, SaleToSend sale, string us, CancellationToken ct)
        {
            if (StillTheSame(p, await csfloat.GetTradeAsync(sale.TradeId, ct), us, sale) is not { } current) return "the sale changed while it was being sent; looking again";
            if (current.Accepted) return null;
            await csfloat.AcceptSaleAsync(sale.TradeId, ct);
            return StillTheSame(p, await csfloat.GetTradeAsync(sale.TradeId, ct), us, sale) is { Accepted: true } ? null : "CSFloat didn't record the sale as accepted; trying again";
        }

        private static SaleToSend? StillTheSame(PurchasedListing p, JObject fresh, string us, SaleToSend sale) =>
            IsOpenSale(fresh) && ReadSale(p, fresh, us).Sale is { CancelAsked: false } now
            && now.TradeId == sale.TradeId && now.AssetId == sale.AssetId && now.BuyerSteamId64 == sale.BuyerSteamId64 ? now : null;

        /// <summary>Confirms the offer if it waits for that, and keeps CSFloat up to date on it.</summary>
        private async Task<bool> FollowAsync(PurchasedListing p, SaleToSend sale, SteamSentOffer offer, string us, bool justMade, bool maySend, CancellationToken ct)
        {
            if (!offer.IsSaleOf(sale.AssetId, sale.BuyerSteamId64)) return await StoppedAsync(p, "the trade offer isn't for exactly this item and buyer, so the bot leaves it alone", true, DeliveryHelp.Look);

            if (offer.State == SteamSentOffer.NeedsConfirmation)
            {
                if (!maySend) return await StoppedAsync(p, "the trade offer is made but not confirmed, and " + WhyNot, true, DeliveryHelp.Confirm);
                var (works, problem, definite) = await ProveAsync(ct);
                if (!works) return await StoppedAsync(p, "the trade offer is made but not confirmed: " + problem, definite, DeliveryHelp.Confirm);
                if (!justMade)
                {
                    // Until it is confirmed the buyer can't take the item, so this is the last moment to check the sale.
                    if (utcNow() > sale.DeadlineUtc - LastSendBefore) return await TooLateToConfirmAsync(p, offer, ct);
                    if (await AcceptIfStillOpenAsync(p, sale, us, ct) is { } changed) return await StoppedAsync(p, changed, false, DeliveryHelp.Confirm);
                    sale = sale with { Accepted = true };
                }
                async Task AboutToConfirm()
                {
                    if (p.DeliveryConfirmedByBot) return;
                    p.DeliveryConfirmedByBot = true;
                    await save(p); // before asking: Klives is told of every trade the bot confirms, also when it stops right after
                }
                string? why = null;
                for (int i = 0; i < ConfirmTries && offer.State == SteamSentOffer.NeedsConfirmation; i++)
                {
                    if (i > 0) await delay(ConfirmTryEvery, ct); // a new offer's confirmation takes Steam a moment
                    var confirmed = await desk.ConfirmOfferAsync(signer, offer.OfferId, AboutToConfirm, ct);
                    why = confirmed.Problem ?? (confirmed.Value ? null : "Steam lists no confirmation for it yet");
                    var read = await desk.ReadOfferAsync(offer.OfferId, ct);
                    if (read.Ok) offer = read.Value!;
                }
                if (offer.State == SteamSentOffer.NeedsConfirmation) return await StoppedAsync(p, "the trade offer is made but not confirmed: " + (why ?? "Steam still shows it as waiting"), false, DeliveryHelp.Confirm);
            }

            if (offer.State is SteamSentOffer.Active or SteamSentOffer.Accepted or SteamSentOffer.InEscrow && p.DeliveryConfirmedUtc == default)
            {
                p.DeliveryConfirmedUtc = utcNow();
                await save(p);
                await log($"Sent {p.ItemMarketHashName} to its buyer (sold for ${p.CSFloatResalePriceCents / 100.0:F2}); the trade offer is confirmed.");
            }
            if (offer.State == SteamSentOffer.Accepted && p.DeliveryAcceptedUtc == default)
            {
                p.DeliveryAcceptedUtc = utcNow();
                await save(p);
                await log($"The buyer accepted the trade offer for {p.ItemMarketHashName}.");
            }

            // Klives can have sent it before the sale was accepted, and an earlier sale's offer can serve this one. CSFloat
            // cancels a sale nobody accepted, and the buyer would have both the item and the money.
            if (offer.State is SteamSentOffer.Active or SteamSentOffer.Accepted && !sale.Accepted)
            {
                const string outside = "the buyer has the trade offer, but the sale isn't accepted on CSFloat yet: ";
                if (!maySend) return await StoppedAsync(p, outside + WhyNot, true, DeliveryHelp.AcceptSale);
                try
                {
                    if (await AcceptIfStillOpenAsync(p, sale, us, ct) is { } changed) return await StoppedAsync(p, changed, false, DeliveryHelp.AcceptSale);
                }
                catch (Exception ex) when (IsCSFloats(ex, ct))
                {
                    var (problem, refused) = Explain(ex);
                    return await StoppedAsync(p, outside + problem, refused, DeliveryHelp.AcceptSale);
                }
            }

            string? untold = null;
            // An offer that is over is only news to CSFloat while it is the one it follows: Klives may have sent another.
            bool followsAnother = sale.LinkedOfferId != null && sale.LinkedOfferId != offer.OfferId;
            if ((sale.LinkedOfferId != offer.OfferId || sale.LinkedOfferState != offer.State) && !(offer.IsOver && followsAnother))
            {
                try
                {
                    await csfloat.ReportOfferAsync(offer, sale.LinkedOfferId == offer.OfferId, ct);
                    p.DeliveryReportedUtc = utcNow();
                    await save(p);
                }
                catch (Exception ex) when (IsCSFloats(ex, ct))
                {
                    untold = ex.Message;
                }
            }
            if (offer.State is SteamSentOffer.Active or SteamSentOffer.Accepted)
            {
                if (untold != null) return await StoppedAsync(p, "the buyer has the trade offer, but CSFloat couldn't be told about it: " + untold, false);
                await NoProblemAsync(p);
                return false;
            }
            // Declined, countered, or cancelled by hand: someone decided that, so the bot doesn't send another.
            return await StoppedAsync(p, offer.State switch
            {
                SteamSentOffer.InEscrow => "Steam is holding the trade",
                4 or 7 => "the buyer turned the trade offer down",
                6 or 10 => "the trade offer was cancelled on Steam",
                8 => "Steam says the item in the trade offer is no longer available",
                _ => $"the trade offer is no longer open on Steam (state {offer.State})",
            }, true, offer.State == SteamSentOffer.InEscrow ? DeliveryHelp.Look : DeliveryHelp.SendAgain);
        }

        /// <summary>
        /// Confirming now could give the item away just as CSFloat cancels the sale and pays the buyer back. The bot takes
        /// its own offer back; one Klives made (or that can't be told from one) is left to them.
        /// </summary>
        private async Task<bool> TooLateToConfirmAsync(PurchasedListing p, SteamSentOffer offer, CancellationToken ct)
        {
            const string late = "too little time was left to confirm the trade offer safely";
            if (!p.DeliveryOfferMadeByBot) return await StoppedAsync(p, late, true, DeliveryHelp.LeaveIt);
            var cancelled = await desk.CancelOfferAsync(offer.OfferId, ct);
            return await StoppedAsync(p, cancelled.Ok ? late + ", so the bot took it back" : late + ", and it couldn't be taken back: " + cancelled.Problem, true, DeliveryHelp.LeaveIt);
        }

        /// <summary>The buyer asked CSFloat to cancel: take back every offer they could still accept, then agree.</summary>
        private async Task<bool> AgreeToCancelAsync(PurchasedListing p, SaleToSend sale, DeliveryOffers offers, string us, CancellationToken ct)
        {
            if (offers.Taken != null) return await StoppedAsync(p, "the buyer asked to cancel but already has the item", true, DeliveryHelp.Look);
            if (offers.WithMore) return await StoppedAsync(p, "the buyer asked to cancel, but " + ItemIsInABiggerOffer, true, DeliveryHelp.Look);
            foreach (var offer in offers.Own)
            {
                var cancelled = await desk.CancelOfferAsync(offer.OfferId, ct);
                if (!cancelled.Ok) return await StoppedAsync(p, "the buyer asked to cancel. " + cancelled.Problem, false, DeliveryHelp.AgreeToCancel);
            }
            try { await csfloat.AgreeToCancelAsync(sale.TradeId, us, ct); }
            catch (Exception ex) when (IsCSFloats(ex, ct))
            {
                // The list can show a sale as open for a moment after it was cancelled; agreeing again is then refused.
                if (await IsStillOpenAsync(sale.TradeId, ct))
                {
                    var (problem, refused) = Explain(ex);
                    return await StoppedAsync(p, "the buyer asked to cancel, and the bot couldn't agree to it: " + problem, refused, DeliveryHelp.AgreeToCancel);
                }
            }
            await log($"The buyer of {p.ItemMarketHashName} asked to cancel, and the sale is cancelled.");
            if (p.DeliveryTradeId == sale.TradeId) Forget(p);
            else p.DeliveryProblem = "";
            p.DeliveryCancelledSaleId = sale.TradeId;
            await save(p);
            return false;
        }

        private async Task<bool> IsStillOpenAsync(string tradeId, CancellationToken ct)
        {
            try { return IsOpenSale(await csfloat.GetTradeAsync(tradeId, ct)); }
            catch (Exception ex) when (IsCSFloats(ex, ct)) { return true; }
        }

        /// <summary>
        /// A sale was cancelled that the bot never got hold of (Steam couldn't be reached, or sending was off), but CSFloat
        /// knows of a trade offer for it, so Klives sent one. It goes on record like the bot's own, to be taken back: the
        /// buyer could otherwise still accept it, for nothing.
        /// </summary>
        internal static void NoteOfferOfLostSale(PurchasedListing p, JObject trade, DateTime nowUtc)
        {
            string tradeId = Str(trade["id"]), asset = Str(((trade["contract"] as JObject)?["item"] as JObject)?["asset_id"]), buyer = Str(trade["buyer_id"]);
            int state = LinkedState(trade);
            if (p.DeliveryCancelledSaleId == tradeId) return; // CSFloat only hasn't heard yet that its offer was taken back
            if (p.DeliveryTradeId == tradeId || HasOpenDelivery(p) || LinkedOffer(trade) is not { } offer || new SteamSentOffer(offer, state, buyer, Array.Empty<string>(), 0, 0, 0).IsOver
                || tradeId.Length == 0 || asset.Length == 0 || buyer.Length == 0) return;
            Forget(p);
            (p.DeliveryTradeId, p.DeliveryAssetId, p.DeliveryBuyerSteamId, p.DeliveryOfferId) = (tradeId, asset, buyer, offer);
            p.DeliveryLastAttemptUtc = nowUtc;
            if (state is SteamSentOffer.Active or SteamSentOffer.Accepted) p.DeliveryConfirmedUtc = nowUtc; // the buyer has it: Klives hears at once if it can't be taken back
        }

        /// <summary>
        /// Takes back the offers of a sale that fell through. Over when none is open any more; until then the item must not
        /// be sold again, because the old buyer could still accept it for nothing.
        /// </summary>
        private async Task<(bool Over, bool TookBack, bool NeedsKlives)> WithdrawAsync(PurchasedListing p, string? linkedOfferId, CancellationToken ct)
        {
            async Task<(bool, bool, bool)> Not(string problem, bool needsKlives) => (false, false, await StoppedAsync(p, problem, needsKlives));
            var read = await ReadOffersOfDeliveryAsync(p, p.DeliveryTradeId, p.DeliveryAssetId, p.DeliveryBuyerSteamId, linkedOfferId, ct);
            if (!read.Ok) return await Not("the sale was cancelled and its trade offer couldn't be checked: " + read.Problem, false);
            if (read.Value!.Taken is { } taken)
            {
                p.DeliveryOfferId = taken.OfferId;
                p.DeliveryAcceptedUtc = utcNow();
                return await Not(BuyerHasIt, true);
            }
            foreach (var offer in read.Value.Own)
            {
                var cancelled = await desk.CancelOfferAsync(offer.OfferId, ct);
                if (!cancelled.Ok) return await Not("the sale was cancelled and its trade offer is still open: " + cancelled.Problem, false);
                await log($"The sale of {p.ItemMarketHashName} was cancelled, so its trade offer was taken back.");
            }
            if (read.Value.WithMore) return await Not("the sale was cancelled, but " + ItemIsInABiggerOffer, true);
            if (read.Value.Unreadable is { } unread)
            {
                // Steam's whole list doesn't have it, but one empty answer isn't proof. A day of them is: an id that is
                // never readable again must not keep the item from being sold for good.
                DateTime now = utcNow();
                if (p.DeliveryUnseenSinceUtc == default || read.Value.Own.Count > 0) p.DeliveryUnseenSinceUtc = now;
                if (now - p.DeliveryUnseenSinceUtc < GoneAfter) { await save(p); return await Not("the sale was cancelled and its trade offer couldn't be checked: " + unread, false); }
                await log($"Steam has shown no trade offer for {p.ItemMarketHashName} for a day, so its cancelled sale is settled.");
            }
            Forget(p);
            await save(p);
            return (true, read.Value.Own.Count > 0, false);
        }

        /// <summary>From here on the record is about this sale.</summary>
        private static void Take(PurchasedListing p, SaleToSend sale)
        {
            if (p.DeliveryTradeId != sale.TradeId) Forget(p);
            p.DeliveryTradeId = sale.TradeId;
            p.DeliveryAssetId = sale.AssetId;
            p.DeliveryBuyerSteamId = sale.BuyerSteamId64;
        }

        internal static void Forget(PurchasedListing p)
        {
            p.DeliveryTradeId = p.DeliveryAssetId = p.DeliveryBuyerSteamId = p.DeliveryOfferId = p.DeliveryProblem = p.DeliveryTold = "";
            p.DeliveryAttempts = 0;
            p.DeliveryHelp = DeliveryHelp.Send;
            p.DeliveryOfferMadeByBot = p.DeliveryConfirmedByBot = false;
            p.DeliveryLastAttemptUtc = p.DeliveryConfirmedUtc = p.DeliveryAcceptedUtc = p.DeliveryReportedUtc = p.DeliveryUnseenSinceUtc = default;
        }

        private async Task NoProblemAsync(PurchasedListing p)
        {
            if (p.DeliveryProblem.Length == 0) return;
            p.DeliveryProblem = "";
            p.DeliveryHelp = DeliveryHelp.Send;
            await save(p);
        }

        private string WhyNot => signer.KeptSecret == null ? "the bot has no Steam identity secret" : "sending is switched off";

        private async Task<bool> StoppedAsync(PurchasedListing p, string problem, bool needsKlives, DeliveryHelp help = DeliveryHelp.Send)
        {
            if (p.DeliveryProblem != problem || p.DeliveryHelp != help || p.DeliveryProblemSaleId != p.ResaleTradeId)
            {
                p.DeliveryProblem = problem;
                p.DeliveryProblemSaleId = p.ResaleTradeId ?? "";
                p.DeliveryHelp = help;
                await save(p);
                await log($"The sale of {p.ItemMarketHashName} isn't delivered yet: {problem}.");
            }
            return needsKlives;
        }

        private static string? LinkedOffer(JObject? trade) => Str((trade?["steam_offer"] as JObject)?["id"]) is { Length: > 0 } id && id != "0" ? id : null;

        /// <summary>The state of the offer CSFloat follows for a trade; 0 when it doesn't say.</summary>
        private static int LinkedState(JObject trade) => int.TryParse(Str((trade["steam_offer"] as JObject)?["state"]), out int state) ? state : 0;

        private static string Days(TimeSpan hold) => hold.TotalDays >= 1 ? $"{Math.Ceiling(hold.TotalDays):0} days" : $"{Math.Ceiling(hold.TotalHours):0} hours";
        private static string Str(JToken? token) => token == null || token.Type is JTokenType.Null or JTokenType.Object or JTokenType.Array ? "" : token.ToString();
    }
}
