using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Omnipotent.Services.CS2ArbitrageBot.Steam
{
    /// <summary>What a request made as the signed-in Steam account needs.</summary>
    internal sealed record SteamWebSession(string Cookies, string SessionId, string SteamId64, string AccessToken);

    /// <summary>One trade offer the account made, as Steam reports it.</summary>
    internal sealed record SteamSentOffer(string OfferId, int State, string PartnerSteamId64, IReadOnlyList<string> GivenAssetIds, int ReceivedItems, long TimeCreated, long TimeUpdated)
    {
        public const int Active = 2, Accepted = 3, NeedsConfirmation = 9, InEscrow = 11;

        /// <summary>The offer can still end with the buyer having the item.</summary>
        public bool IsLive => State is Active or NeedsConfirmation;
        /// <summary>The item has gone, or is on its way (held by Steam).</summary>
        public bool ItemHasLeft => State is Accepted or InEscrow;
        /// <summary>Turned down, cancelled, expired or no longer possible: nobody can accept it any more.</summary>
        public bool IsOver => State is 1 or 4 or 5 or 6 or 7 or 8 or 10;
        /// <summary>False for an answer without a state Steam is known to use, or an open offer without its items: it can't be judged.</summary>
        public bool SaysEnough => IsOver || ((IsLive || ItemHasLeft) && GivenAssetIds.Count + ReceivedItems > 0);

        /// <summary>Exactly this one item, to this account, for nothing: the only shape a CSFloat sale's offer has.</summary>
        public bool IsSaleOf(string assetId, string buyerSteamId64) =>
            ReceivedItems == 0 && GivenAssetIds.Count == 1 && GivenAssetIds[0] == assetId && PartnerSteamId64 == buyerSteamId64;
    }

    /// <summary>One entry of Steam's list of actions waiting for the mobile authenticator.</summary>
    internal sealed record SteamConfirmation(string Id, string Nonce, string CreatorId, int Type)
    {
        /// <summary>Steam's confirmation type for a trade offer (3 is a Market listing; others change the account).</summary>
        public const int TradeOffer = 2;
    }

    /// <summary>
    /// A Steam answer, or why there is none. <see cref="Definite"/> is true when Steam answered and said no, so asking
    /// again changes nothing by itself; false when it couldn't be asked or its answer couldn't be read.
    /// </summary>
    internal sealed record SteamAnswer<T>(T? Value, string? Problem = null, bool Definite = false)
    {
        public bool Ok => Problem == null;
        public static SteamAnswer<T> Unknown(string problem) => new(default, problem);
        public static SteamAnswer<T> No(string problem) => new(default, problem, true);
        public SteamAnswer<TOther> As<TOther>() => new(default, Problem, Definite);
    }

    /// <summary>
    /// Sends trade offers and does the Steam mobile confirmation for them. It never holds the authenticator's identity
    /// secret, only something that signs with it (<see cref="IConfirmationSigner"/>).
    /// <para>
    /// The confirmation is the same signed request the Steam app makes: the time and a tag, signed with the identity
    /// secret (HMAC-SHA1). ArchiSteamFarm does it over the same library and the same kind of login as this bot.
    /// </para>
    /// This class only talks to Steam. Which offers may be sent is decided in <see cref="Engine.SaleSender"/>.
    /// </summary>
    internal sealed class SteamTradeDesk
    {
        private const string Community = "https://steamcommunity.com";
        private const string WebApi = "https://api.steampowered.com";
        private const ulong FirstIndividualSteamId = 76561197960265728;
        private static readonly TimeSpan ClockAge = TimeSpan.FromMinutes(15), FailedClockAge = TimeSpan.FromMinutes(1);
        /// <summary>Steam turned a request down, so the time is read again before the next one.</summary>
        private volatile bool clockInDoubt;
        private static readonly TimeSpan DeviceIdAge = TimeSpan.FromHours(24);

        private readonly HttpClient http;
        private readonly Func<Task<SteamWebSession?>> session;
        private readonly Func<TimeSpan, CancellationToken, Task> delay;
        // Steam refuses a signed time it has seen before, so all of the bot's requests go through one desk.
        private readonly SemaphoreSlim signing = new(1, 1);
        private long lastSignedTime;
        private (DateTime ReadUtc, TimeSpan Offset)? clock;
        private (DateTime ReadUtc, string SteamId64, string Value)? deviceId;

        public SteamTradeDesk(HttpClient http, Func<Task<SteamWebSession?>> session, Func<TimeSpan, CancellationToken, Task>? delay = null)
        {
            this.http = http;
            this.session = session;
            this.delay = delay ?? Task.Delay;
        }

        // ───────────────────────────── Signing ─────────────────────────────

        /// <summary>
        /// The identity secret as bytes, or null when the text isn't one (20 bytes in base64). Tolerates quotes, spaces,
        /// missing padding and the URL-safe alphabet, which tools that export it differ on.
        /// </summary>
        internal static byte[]? ReadIdentitySecret(string? text)
        {
            string value = (text ?? "").Trim().Trim('"', '\'').Trim().Replace('-', '+').Replace('_', '/').TrimEnd('=');
            if (value.Length != 27) return null; // 20 bytes are 27 base64 characters and one '='
            try
            {
                byte[] bytes = Convert.FromBase64String(value + "=");
                return bytes.Length == 20 ? bytes : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        internal const string ConfirmationTag = "conf";

        /// <summary>Steam's signature for a mobile confirmation request: HMAC-SHA1 over the time (8 bytes, big endian) and the tag.</summary>
        internal static string Sign(ReadOnlySpan<byte> identitySecret, long steamTime, string tag)
        {
            byte[] tagBytes = Encoding.UTF8.GetBytes(tag);
            byte[] message = new byte[8 + tagBytes.Length];
            BinaryPrimitives.WriteInt64BigEndian(message, steamTime);
            tagBytes.CopyTo(message, 8);
            return Convert.ToBase64String(HMACSHA1.HashData(identitySecret, message));
        }

        /// <summary>The device id the community tools derive from the account, for when Steam doesn't say which one is registered.</summary>
        internal static string DerivedDeviceId(string steamId64)
        {
            string hex = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(steamId64))).ToLowerInvariant();
            return $"android:{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..32]}";
        }

        /// <summary>The query every confirmation request carries. Steam accepts each signed time once, so two never share one.</summary>
        private async Task<string> SignedQueryAsync(SteamWebSession login, IConfirmationSigner signer, CancellationToken ct)
        {
            string device = await DeviceIdAsync(login, ct);
            await signing.WaitAsync(ct);
            try
            {
                long time = await SteamTimeAsync(ct);
                if (lastSignedTime - time > 10)
                {
                    // The bot is never this far ahead by itself: either this server's clock was changed since Steam was asked for
                    // the time, or the last times signed came from a wrong one. Waiting would stop every confirmation meanwhile.
                    clockInDoubt = true;
                    time = await SteamTimeAsync(ct);
                    if (lastSignedTime - time > 10) lastSignedTime = 0;
                }
                while (time <= lastSignedTime)
                {
                    await delay(TimeSpan.FromSeconds(lastSignedTime - time + 1), ct);
                    long now = await SteamTimeAsync(ct);
                    time = now > time ? now : lastSignedTime + 1;
                }
                lastSignedTime = time;
                return $"a={login.SteamId64}&k={Uri.EscapeDataString(signer.Sign(time))}&l=english&m=react"
                       + $"&p={Uri.EscapeDataString(device)}&t={time.ToString(CultureInfo.InvariantCulture)}&tag={ConfirmationTag}";
            }
            finally
            {
                signing.Release();
            }
        }

        private async Task<long> SteamTimeAsync(CancellationToken ct)
        {
            if (clock is not { } read || clockInDoubt || DateTime.UtcNow - read.ReadUtc > ClockAge)
            {
                clockInDoubt = false;
                TimeSpan offset = clock?.Offset ?? TimeSpan.Zero; // without an answer: the last known difference, or this clock
                bool answered = false;
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, WebApi + "/ITwoFactorService/QueryTime/v1/") { Content = new StringContent("") };
                    var (status, body) = await SendAsync(request, ct);
                    if (status == HttpStatusCode.OK && ReadLong(ParseObject(body)?["response"]?["server_time"]) is long serverTime and > 0)
                    {
                        offset = DateTimeOffset.FromUnixTimeSeconds(serverTime).UtcDateTime - DateTime.UtcNow;
                        answered = true;
                    }
                }
                catch (Exception ex) when (IsOutage(ex, ct)) { }
                clock = (DateTime.UtcNow - (answered ? TimeSpan.Zero : ClockAge - FailedClockAge), offset);
            }
            return new DateTimeOffset(DateTime.UtcNow + clock.Value.Offset).ToUnixTimeSeconds();
        }

        /// <summary>The device the authenticator is registered to, from Steam itself (so nobody has to look it up).</summary>
        private async Task<string> DeviceIdAsync(SteamWebSession login, CancellationToken ct)
        {
            if (deviceId is { } known && known.SteamId64 == login.SteamId64 && DateTime.UtcNow - known.ReadUtc < DeviceIdAge) return known.Value;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, WebApi + "/ITwoFactorService/QueryStatus/v1/?access_token=" + Uri.EscapeDataString(login.AccessToken))
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["steamid"] = login.SteamId64 }),
                };
                var (status, body) = await SendAsync(request, ct);
                string? registered = status == HttpStatusCode.OK ? Text(ParseObject(body)?["response"]?["device_identifier"]) : null;
                if (!string.IsNullOrWhiteSpace(registered))
                {
                    deviceId = (DateTime.UtcNow, login.SteamId64, registered);
                    return registered;
                }
            }
            catch (Exception ex) when (IsOutage(ex, ct)) { }
            return DerivedDeviceId(login.SteamId64);
        }

        // ───────────────────────────── Confirmations ─────────────────────────────

        /// <summary>
        /// The actions waiting for the mobile authenticator. An answer proves that the identity secret, the login and the
        /// clock all work, which is why it is read before anything is sent.
        /// </summary>
        public async Task<SteamAnswer<IReadOnlyList<SteamConfirmation>>> ReadConfirmationsAsync(IConfirmationSigner signer, CancellationToken ct)
        {
            var answer = await AskForConfirmationsAsync(signer, ct);
            if (!answer.Refused) return answer.Answer;
            // Steam says no in the same words to a wrong secret, a wrong clock and an authenticator that moved to another
            // device. The last two are read afresh before the secret gets the blame.
            clockInDoubt = true;
            deviceId = null;
            return (await AskForConfirmationsAsync(signer, ct)).Answer;
        }

        /// <returns>Refused: Steam answered and turned the request down.</returns>
        private async Task<(SteamAnswer<IReadOnlyList<SteamConfirmation>> Answer, bool Refused)> AskForConfirmationsAsync(IConfirmationSigner signer, CancellationToken ct)
        {
            try
            {
                if (await session() is not { } login) return (SignedOut<IReadOnlyList<SteamConfirmation>>(), false);
                using var request = As(login, HttpMethod.Get, $"{Community}/mobileconf/getlist?{await SignedQueryAsync(login, signer, ct)}");
                var (status, body) = await SendAsync(request, ct);
                var answer = ReadConfirmationList(status, body);
                return (answer, answer.Definite);
            }
            catch (SecretUnusableException ex) { return (new(null, ex.Message, ex.Definite), false); }
            catch (Exception ex) when (IsOutage(ex, ct))
            {
                return (SteamAnswer<IReadOnlyList<SteamConfirmation>>.Unknown("Steam didn't answer when asked for the confirmations"), false);
            }
        }

        internal static SteamAnswer<IReadOnlyList<SteamConfirmation>> ReadConfirmationList(HttpStatusCode status, string body)
        {
            if (ParseObject(body) is not { } json)
                return SteamAnswer<IReadOnlyList<SteamConfirmation>>.Unknown($"Steam's list of confirmations couldn't be read (HTTP {(int)status})");
            if (IsTrue(json["needauth"])) return SignedOut<IReadOnlyList<SteamConfirmation>>();
            if (!IsTrue(json["success"]))
            {
                string reason = string.Join(" ", new[] { Text(json["message"]), Text(json["detail"]) }.Where(t => !string.IsNullOrWhiteSpace(t)));
                return SteamAnswer<IReadOnlyList<SteamConfirmation>>.No("Steam refused the identity secret" + (reason.Length > 0 ? $": {Shorten(reason)}" : ""));
            }
            var list = new List<SteamConfirmation>();
            foreach (var entry in (json["conf"] as JArray)?.OfType<JObject>() ?? Enumerable.Empty<JObject>())
            {
                string? id = Text(entry["id"]), nonce = Text(entry["nonce"]), creator = Text(entry["creator_id"]);
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(nonce) || string.IsNullOrEmpty(creator)) continue;
                list.Add(new SteamConfirmation(id, nonce, creator, (int)(ReadLong(entry["type"]) ?? 0)));
            }
            return new(list);
        }

        /// <summary>
        /// Confirms the trade offer with this id and nothing else. False when no confirmation for it is waiting, which
        /// is also what an already confirmed offer looks like: the offer's own state decides.
        /// </summary>
        /// <param name="aboutToConfirm">Runs right before the request that confirms it, and only then.</param>
        public async Task<SteamAnswer<bool>> ConfirmOfferAsync(IConfirmationSigner signer, string offerId, Func<Task> aboutToConfirm, CancellationToken ct)
        {
            var waiting = await ReadConfirmationsAsync(signer, ct);
            if (!waiting.Ok) return waiting.As<bool>();
            var mine = waiting.Value!.FirstOrDefault(c => c.Type == SteamConfirmation.TradeOffer && c.CreatorId == offerId);
            if (mine == null) return new(false);
            try
            {
                if (await session() is not { } login) return SignedOut<bool>();
                using var request = As(login, HttpMethod.Get, $"{Community}/mobileconf/ajaxop?op=allow&cid={Uri.EscapeDataString(mine.Id)}&ck={Uri.EscapeDataString(mine.Nonce)}"
                                                              + $"&{await SignedQueryAsync(login, signer, ct)}");
                await aboutToConfirm();
                var (status, body) = await SendAsync(request, ct);
                var json = ParseObject(body);
                if (IsTrue(json?["success"])) return new(true);
                if (IsTrue(json?["needauth"])) return SignedOut<bool>();
                return SteamAnswer<bool>.Unknown($"Steam didn't accept the confirmation (HTTP {(int)status}{(Text(json?["message"]) is { Length: > 0 } why ? ": " + Shorten(why) : "")})");
            }
            catch (SecretUnusableException ex) { return new(false, ex.Message, ex.Definite); }
            catch (Exception ex) when (IsOutage(ex, ct))
            {
                return SteamAnswer<bool>.Unknown("Steam didn't answer the confirmation");
            }
        }

        // ───────────────────────────── Offers ─────────────────────────────

        /// <summary>
        /// Offers one item for nothing (a sale: CSFloat holds the money). An unknown answer may still have made the
        /// offer, so look through <see cref="ReadSentOffersAsync"/> before trying again.
        /// </summary>
        public async Task<SteamAnswer<string>> SendItemAsync(string buyerSteamId64, string tradeToken, string assetId, string message, CancellationToken ct)
        {
            try
            {
                if (await session() is not { } login) return SignedOut<string>();
                using var request = As(login, HttpMethod.Post, Community + "/tradeoffer/new/send");
                request.Headers.TryAddWithoutValidation("Referer", $"{Community}/tradeoffer/new/?partner={AccountIdOf(buyerSteamId64)}&token={Uri.EscapeDataString(tradeToken)}");
                request.Headers.TryAddWithoutValidation("Origin", Community);
                var none = new { assets = Array.Empty<object>(), currency = Array.Empty<object>(), ready = false };
                request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["sessionid"] = login.SessionId,
                    ["serverid"] = "1",
                    ["partner"] = buyerSteamId64,
                    ["tradeoffermessage"] = message,
                    ["json_tradeoffer"] = JsonConvert.SerializeObject(new
                    {
                        newversion = true,
                        version = 2,
                        me = new { assets = new[] { new { appid = 730, contextid = "2", amount = 1, assetid = assetId } }, currency = Array.Empty<object>(), ready = false },
                        them = none,
                    }),
                    ["captcha"] = "",
                    ["trade_offer_create_params"] = JsonConvert.SerializeObject(new { trade_offer_access_token = tradeToken }),
                });
                var (status, body) = await SendAsync(request, ct);
                var json = ParseObject(body);
                if (Text(json?["tradeofferid"]) is { Length: > 0 } offerId && offerId != "0") return new(offerId);
                // Steam gives its reasons with a server error status, so the text is what tells a refusal from an outage.
                if (Text(json?["strError"]) is { Length: > 0 } reason) return SteamAnswer<string>.No("Steam refused the trade offer: " + Shorten(reason));
                return SteamAnswer<string>.Unknown($"Steam gave no usable answer to the trade offer (HTTP {(int)status})");
            }
            catch (Exception ex) when (IsOutage(ex, ct))
            {
                return SteamAnswer<string>.Unknown("Steam didn't answer the trade offer");
            }
        }

        /// <summary>The offers the account has made, newest first, whatever became of them.</summary>
        public async Task<SteamAnswer<IReadOnlyList<SteamSentOffer>>> ReadSentOffersAsync(CancellationToken ct)
        {
            var answer = await EconAsync("GetTradeOffers", "get_sent_offers=1&get_received_offers=0&get_descriptions=0", ct);
            if (!answer.Ok) return answer.As<IReadOnlyList<SteamSentOffer>>();
            var offers = new List<SteamSentOffer>();
            foreach (var entry in answer.Value!["trade_offers_sent"] as JArray ?? new JArray())
            {
                if (ReadOffer(entry as JObject) is { SaysEnough: true } offer) offers.Add(offer);
                // Left out of the list, an offer that may still be open would look like one that was never made.
                else if (ReadLong((entry as JObject)?["trade_offer_state"]) is not (1 or 4 or 5 or 6 or 7 or 8 or 10))
                    return SteamAnswer<IReadOnlyList<SteamSentOffer>>.Unknown("Steam's list of sent trade offers couldn't be read completely");
            }
            return new(offers);
        }

        public async Task<SteamAnswer<SteamSentOffer>> ReadOfferAsync(string offerId, CancellationToken ct)
        {
            var answer = await EconAsync("GetTradeOffer", "get_descriptions=0&tradeofferid=" + Uri.EscapeDataString(offerId), ct);
            if (!answer.Ok) return answer.As<SteamSentOffer>();
            return ReadOffer(answer.Value!["offer"] as JObject) is { SaysEnough: true } offer && offer.OfferId == offerId
                ? new(offer)
                : SteamAnswer<SteamSentOffer>.Unknown("Steam didn't show the trade offer");
        }

        internal static SteamSentOffer? ReadOffer(JObject? offer)
        {
            string? id = Text(offer?["tradeofferid"]);
            if (offer == null || string.IsNullOrEmpty(id) || !IsTrue(offer["is_our_offer"]) || ReadLong(offer["accountid_other"]) is not long partner) return null;
            return new SteamSentOffer(id, (int)(ReadLong(offer["trade_offer_state"]) ?? 0),
                (FirstIndividualSteamId + (ulong)partner).ToString(CultureInfo.InvariantCulture),
                (offer["items_to_give"] as JArray)?.OfType<JObject>().Select(i => Text(i["assetid"]) ?? "").ToList() ?? new List<string>(),
                (offer["items_to_receive"] as JArray)?.Count ?? 0,
                ReadLong(offer["time_created"]) ?? 0, ReadLong(offer["time_updated"]) ?? 0);
        }

        /// <summary>
        /// How long Steam would hold a trade with this buyer (zero: it goes through at once). Any hold means the item
        /// would be neither ours nor theirs for days, so nothing is sent then.
        /// </summary>
        public async Task<SteamAnswer<(TimeSpan Ours, TimeSpan Theirs)>> ReadTradeHoldAsync(string buyerSteamId64, string tradeToken, CancellationToken ct)
        {
            var answer = await EconAsync("GetTradeHoldDurations", $"steamid_target={buyerSteamId64}&trade_offer_access_token={Uri.EscapeDataString(tradeToken)}", ct);
            if (!answer.Ok) return answer.As<(TimeSpan, TimeSpan)>();
            long? both = Seconds("both_escrow"), ours = Seconds("my_escrow"), theirs = Seconds("their_escrow");
            if (both == null && (ours == null || theirs == null))
                return SteamAnswer<(TimeSpan, TimeSpan)>.Unknown("Steam didn't say whether it would hold the trade");
            var (o, t) = (ours ?? 0, theirs ?? 0);
            if (both > 0 && o == 0 && t == 0) t = both.Value;
            return new((TimeSpan.FromSeconds(o), TimeSpan.FromSeconds(t)));

            long? Seconds(string side) => answer.Value![side] is JObject escrow ? ReadLong(escrow["escrow_end_duration_seconds"]) ?? 0 : null;
        }

        /// <summary>Takes back an offer the buyer hasn't accepted.</summary>
        public async Task<SteamAnswer<bool>> CancelOfferAsync(string offerId, CancellationToken ct)
        {
            try
            {
                if (await session() is not { } login) return SignedOut<bool>();
                using var request = As(login, HttpMethod.Post, $"{Community}/tradeoffer/{Uri.EscapeDataString(offerId)}/cancel");
                request.Headers.TryAddWithoutValidation("Referer", $"{Community}/profiles/{login.SteamId64}/tradeoffers/sent/");
                request.Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["sessionid"] = login.SessionId });
                var (status, body) = await SendAsync(request, ct);
                return status == HttpStatusCode.OK && Text(ParseObject(body)?["tradeofferid"]) == offerId
                    ? new(true)
                    : SteamAnswer<bool>.Unknown($"Steam didn't take the trade offer back (HTTP {(int)status})");
            }
            catch (Exception ex) when (IsOutage(ex, ct))
            {
                return SteamAnswer<bool>.Unknown("Steam didn't answer when asked to take the trade offer back");
            }
        }

        // ───────────────────────────── Transport ─────────────────────────────

        private async Task<SteamAnswer<JObject>> EconAsync(string method, string query, CancellationToken ct)
        {
            try
            {
                if (await session() is not { } login) return SignedOut<JObject>();
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{WebApi}/IEconService/{method}/v1/?access_token={Uri.EscapeDataString(login.AccessToken)}&{query}");
                var (status, body) = await SendAsync(request, ct);
                if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return SignedOut<JObject>();
                return status == HttpStatusCode.OK && ParseObject(body)?["response"] is JObject response
                    ? new(response)
                    : SteamAnswer<JObject>.Unknown($"Steam's trade data couldn't be read (HTTP {(int)status})");
            }
            catch (Exception ex) when (IsOutage(ex, ct))
            {
                return SteamAnswer<JObject>.Unknown("Steam's trade data couldn't be read (no answer)");
            }
        }

        private static HttpRequestMessage As(SteamWebSession login, HttpMethod method, string url)
        {
            var request = new HttpRequestMessage(method, url);
            request.Headers.TryAddWithoutValidation("Cookie", login.Cookies);
            return request;
        }

        private async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var response = await http.SendAsync(request, ct);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        }

        private static SteamAnswer<T> SignedOut<T>() => SteamAnswer<T>.Unknown("the bot isn't signed in to Steam");

        /// <summary>A failed or timed-out request; the caller's own cancellation is not one.</summary>
        private static bool IsOutage(Exception ex, CancellationToken ct) =>
            ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested);

        internal static string AccountIdOf(string steamId64) =>
            ulong.TryParse(steamId64, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) && id > FirstIndividualSteamId && id - FirstIndividualSteamId <= uint.MaxValue
                ? (id - FirstIndividualSteamId).ToString(CultureInfo.InvariantCulture)
                : "";

        private static JObject? ParseObject(string body)
        {
            try { return JToken.Parse(body) as JObject; }
            catch (JsonException) { return null; }
        }

        private static string? Text(JToken? token) => token == null || token.Type is JTokenType.Null or JTokenType.Object or JTokenType.Array ? null : token.ToString();
        private static long? ReadLong(JToken? token) => long.TryParse(Text(token), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value) ? value : null;
        private static bool IsTrue(JToken? token) => Text(token) is { } text && (text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase));

        /// <summary>Steam's reasons are HTML; what is kept is one short plain line.</summary>
        private static string Shorten(string text)
        {
            string plain = WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(text, "<[^>]*>", " "));
            plain = System.Text.RegularExpressions.Regex.Replace(plain, @"\s+", " ").Trim();
            return plain.Length <= 220 ? plain : plain[..220] + "…";
        }
    }
}
