using Omnipotent.Data_Handling;
using Newtonsoft.Json;
using Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs;
using Omnipotent.Services.CS2ArbitrageBot.Engine;
using SteamKit2;
using SteamKit2.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace Omnipotent.Services.CS2ArbitrageBot.Steam
{
    public class SteamAPIProfileWrapper
    {
        public List<string> LoginCookies;
        private SteamAPIWrapper parent;
        private readonly SemaphoreSlim authLock;
        private string? steamRefreshToken;
        private string? steamAccessToken;
        private string? steamSessionId;
        private ulong? authenticatedSteamId64;

        // ── Session state ──
        // Only Klives can approve a Steam login (the Steam app's sign-in prompt). Background work (the 10-minute wallet
        // check, sales, startup) used to start that interactive login whenever the saved token was rejected: a Discord
        // prompt on every restart and every probe, each holding the auth lock for up to a day, while every sale attempt
        // behind it failed and was counted against the position. Now only RequestInteractiveLoginAsync prompts, at most
        // once per LoginPromptCooldown; everything else records the problem and returns.
        public static readonly TimeSpan LoginPromptCooldown = TimeSpan.FromHours(6);
        private static readonly TimeSpan BackgroundAuthWait = TimeSpan.FromSeconds(30);
        private volatile string? sessionProblem;
        private volatile bool sessionNeedsApproval;
        private DateTime sessionProblemSinceUtc;
        private DateTime sessionOkUtc;
        private DateTime sessionCheckedUtc;
        private volatile bool loginPromptOpen;
        private int interactiveLoginRunning;
        private string? loginPromptReason;
        private string? lastLoginPromptAnswer;

        /// <summary>Why the Steam session does not work, or null when it works or has not been checked.</summary>
        public string? SessionProblem => sessionProblem;
        /// <summary>True only when a new approval from Klives is what fixes <see cref="SessionProblem"/>; false when Steam just can't be reached and the bot keeps trying.</summary>
        public bool SessionNeedsApproval => sessionProblem != null && sessionNeedsApproval;
        public DateTime? SessionProblemSinceUtc => sessionProblem == null || sessionProblemSinceUtc == default ? null : sessionProblemSinceUtc;
        /// <summary>When a Steam request last proved the session works.</summary>
        public DateTime? SessionOkUtc => sessionOkUtc == default ? null : sessionOkUtc;
        public DateTime? SessionCheckedUtc => sessionCheckedUtc == default ? null : sessionCheckedUtc;
        /// <summary>True only once a request has proved the session works and nothing has failed since.</summary>
        public bool SessionKnownGood => sessionProblem == null && sessionOkUtc != default;
        public bool LoginPromptOpen => loginPromptOpen;
        /// <summary>True while an interactive login (Klives's approval) is being asked for.</summary>
        public bool InteractiveLoginRunning => Volatile.Read(ref interactiveLoginRunning) != 0;
        public DateTime? LastLoginPromptUtc { get; private set; }
        public string? LastLoginPromptOutcome { get; private set; }

        // ── A refresh token Steam has refused ──
        // Live (2026-11-13): Steam answered AccessDenied for the saved refresh token, and the 10-minute wallet probe opened a
        // new Steam connection to try the same token again every time: 81 "Failed generating Steam access token" plus 83
        // "Not logged in" errors in 13.7 h, 61% of every error the platform logged that day. A refused token is now tried
        // again only after RejectedTokenRetry (or at once when the token on disk changes, or when Klives asks for a login).
        public static readonly TimeSpan RejectedTokenRetry = TimeSpan.FromHours(6);
        private string? rejectedTokenFingerprint;
        private DateTime rejectedTokenAtUtc;
        private DateTime steamUnreachableUtc;
        private DateTime lastRenewedUtc;
        private bool renewalTroubleLogged;
        private bool tokensUnsaved;
        private string? steamAccountName;
        private string? lastLoggedBalanceProblem;
        public DateTime? RefreshTokenRejectedUtc => rejectedTokenFingerprint == null ? null : rejectedTokenAtUtc;
        /// <summary>When the approved login runs out unless Steam extends it at a renewal (null when there is none or it can't be read).</summary>
        public DateTime? ApprovalEndsUtc => SteamLoginRenewal.TokenTimes(steamRefreshToken).ExpiresUtc;

        internal static string? TokenFingerprint(string? token)
        {
            if (string.IsNullOrWhiteSpace(token)) return null;
            byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
            return Convert.ToHexString(hash, 0, 8);
        }

        /// <summary>Whether a background check should skip trying <paramref name="currentToken"/> because Steam refused it recently.</summary>
        internal static bool ShouldSkipRejectedToken(string? currentToken, string? rejectedFingerprint, DateTime rejectedAtUtc, DateTime nowUtc) =>
            rejectedFingerprint != null
            && TokenFingerprint(currentToken) == rejectedFingerprint
            && nowUtc - rejectedAtUtc < RejectedTokenRetry
            && rejectedAtUtc <= nowUtc.AddMinutes(5);

        private void MarkSessionWorking()
        {
            sessionOkUtc = sessionCheckedUtc = DateTime.UtcNow;
            sessionProblemSinceUtc = default;
            sessionProblem = null;
            lastLoggedBalanceProblem = null;
        }

        private void MarkSessionDown(string problem, bool needsApproval = true)
        {
            sessionNeedsApproval = needsApproval;
            sessionCheckedUtc = DateTime.UtcNow;
            if (sessionProblem == null || sessionProblemSinceUtc == default) sessionProblemSinceUtc = DateTime.UtcNow;
            sessionProblem = problem;
        }

        // ── Steam tokens at rest ──
        // The refresh token signs in to the trading account without the password or Steam Guard, yet it sat in plain
        // text (SteamAuthState.json and SteamRefreshToken.txt) while the password is an encrypted setting. The tokens and
        // the guard data are now sealed with DPAPI for the service's Windows user; plain values from before are sealed on
        // the next save, and SteamRefreshToken.txt is no longer written and is removed once its token is saved sealed.
        internal const string SealedPrefix = "dpapi1:";
        private static readonly byte[] SealEntropy = Encoding.UTF8.GetBytes("Omnipotent.CS2ArbitrageBot.SteamAuth.v1");

        internal static bool IsSealed(string? value) => value?.StartsWith(SealedPrefix, StringComparison.Ordinal) == true;

        internal static string? Seal(string? value)
        {
            if (string.IsNullOrEmpty(value) || IsSealed(value) || !OperatingSystem.IsWindows()) return value;
            byte[] sealedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), SealEntropy, DataProtectionScope.CurrentUser);
            return SealedPrefix + Convert.ToBase64String(sealedBytes);
        }

        /// <summary>The plain value (a value saved before sealing is returned as is); null when it can't be unsealed here.</summary>
        internal static string? Unseal(string? stored)
        {
            if (!IsSealed(stored)) return stored;
            if (!OperatingSystem.IsWindows()) return null;
            try
            {
                byte[] plain = ProtectedData.Unprotect(Convert.FromBase64String(stored![SealedPrefix.Length..]), SealEntropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(plain);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException)
            {
                return null;
            }
        }

        private static bool HasPlainSecret(SteamAuthState state) =>
            new[] { state.RefreshToken, state.AccessToken, state.GuardData }.Any(v => !string.IsNullOrEmpty(v) && !IsSealed(v));

        private class SteamAuthState
        {
            public string? RefreshToken { get; set; }
            public string? AccessToken { get; set; }
            public string? GuardData { get; set; }
            /// <summary>The account the approved login belongs to, as Steam spells it (signing in with the token needs it).</summary>
            public string? AccountName { get; set; }
            public DateTime UpdatedAtUtc { get; set; }
            /// <summary>When Klives was last asked to approve a login, and how it ended ("open" while waiting).</summary>
            public DateTime? LastLoginPromptUtc { get; set; }
            public string? LastLoginPromptOutcome { get; set; }
        }

        private sealed class SteamMobileOnlyAuthenticator : IAuthenticator
        {
            private readonly SteamAPIProfileWrapper wrapper;

            public SteamMobileOnlyAuthenticator(SteamAPIProfileWrapper wrapper)
            {
                this.wrapper = wrapper;
            }

            public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect)
            {
                wrapper.parent.parent.ServiceLogError("Steam requested a device code. This bot is configured for mobile confirmation flow only.");
                return Task.FromResult(string.Empty);
            }

            public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect)
            {
                wrapper.parent.parent.ServiceLogError($"Steam requested an email code for {email}. This bot is configured for mobile confirmation flow only.");
                return Task.FromResult(string.Empty);
            }

            public async Task<bool> AcceptDeviceConfirmationAsync()
            {
                try
                {
                    // One prompt (it used to be "are you ready?" then "confirmed"): approve in the app, tap Done.
                    string why = string.IsNullOrWhiteSpace(wrapper.loginPromptReason) ? "" : "\n\n" + wrapper.loginPromptReason;
                    string response = (string)await wrapper.parent.parent.ExecuteServiceMethod<Omnipotent.Services.Notifications.NotificationsService>(
                        "SendButtonsPromptToKlivesDiscord",
                        "CS2 Arbitrage — approve the Steam login",
                        "The bot is logging in to Steam. Approve the sign-in request in your Steam app, then tap **Done**." + why,
                        new Dictionary<string, DSharpPlus.ButtonStyle>
                        {
                            { "Done", DSharpPlus.ButtonStyle.Success },
                            { "Not now", DSharpPlus.ButtonStyle.Secondary }
                        },
                        TimeSpan.FromHours(24)
                    );

                    wrapper.lastLoginPromptAnswer = response;
                    return response == "Done";
                }
                catch (Exception ex)
                {
                    wrapper.parent.parent.ServiceLogError(ex, "Error while waiting for Steam mobile login confirmation.");
                    return false;
                }
            }
        }

        public SteamAPIProfileWrapper(SteamAPIWrapper parent)
        {
            LoginCookies = new List<string>();
            this.parent = parent;
            authLock = new SemaphoreSlim(1, 1);
        }

        public struct SteamBalance
        {
            public double UsableBalanceInPounds;
            public double PendingBalanceInPounds;
            public double TotalBalanceInPounds;
        }

        // ── Which unit a Steam sale lists ──
        // The sale used to list the first marketable unit with the item's name: Klives's own better-float copy, or a
        // unit another position had listed on CSFloat. A skin's unit is now the one whose float CSFloat reports for the
        // position (Steam's inventory has no floats); units relisted on CSFloat and units another sale is listing are
        // left out; and when the bot's unit can't be told apart, nothing is listed.
        // Each sale also paged the inventory 75 items at a time after its own login probe, and due sales run in
        // parallel: one read (1000 a page) is now shared for a minute by every sale.
        internal sealed record InventoryAsset(string AssetId, string MarketHashName, bool Marketable);
        private sealed record InventoryRead(DateTime AtUtc, List<InventoryAsset>? Assets, SteamSellResult? Problem);
        internal static readonly TimeSpan InventorySnapshotAge = TimeSpan.FromMinutes(1);
        private const int InventoryPageSize = 1000;
        /// <summary>How long a listed unit stays reserved after its sale, while the snapshot may still show it.</summary>
        private static readonly TimeSpan ListedClaimHold = TimeSpan.FromMinutes(30);
        private readonly SemaphoreSlim inventoryGate = new(1, 1);
        private volatile InventoryRead? lastInventoryRead;
        private readonly Dictionary<string, DateTime> claimedAssets = new(StringComparer.Ordinal);

        /// <summary>
        /// The unit to list among <paramref name="units"/> (Steam inventory, this item only): one of
        /// <paramref name="ownAssetIds"/> when the bot's unit is known by its float (null for items without a float, whose
        /// units are alike), never an excluded or claimed one. Null asset with the reason when there is none.
        /// </summary>
        internal static (string? AssetId, SteamSellResult? Problem) PickUnit(IReadOnlyList<InventoryAsset> units, IReadOnlySet<string>? ownAssetIds,
            IReadOnlySet<string> excluded, Func<string, bool> claimed)
        {
            var candidates = units.Where(u => (ownAssetIds == null || ownAssetIds.Contains(u.AssetId)) && !excluded.Contains(u.AssetId) && !claimed(u.AssetId)).ToList();
            var pick = candidates.FirstOrDefault(u => u.Marketable);
            if (pick != null) return (pick.AssetId, null);
            if (candidates.Count > 0)
                return (null, new SteamSellResult(SteamSellOutcome.NotMarketableYet, "in the Steam inventory but not marketable yet (trade hold)"));
            if (units.Any(u => ownAssetIds == null || ownAssetIds.Contains(u.AssetId)))
                return (null, new SteamSellResult(SteamSellOutcome.InventoryUnavailable, "every matching unit is listed on CSFloat or being listed by another sale"));
            return (null, new SteamSellResult(SteamSellOutcome.NotInInventory,
                ownAssetIds == null ? "not in the Steam inventory (sold or moved by hand?)" : "the bot's unit (by its float) is not in the Steam inventory"));
        }

        /// <summary>The position's own unit's marketable asset id (reserved until the sale ends), or why there is none.</summary>
        private async Task<(string? AssetId, SteamSellResult? Problem)> FindInventoryAssetAsync(Scanalytics.PurchasedListing position)
        {
            string marketHashName = position.ItemMarketHashName;
            if (position.ItemFloatValue <= 0 && Engine.SaleSender.BuyerTookTheUnit(position))
                return (null, new SteamSellResult(SteamSellOutcome.NotInInventory, Engine.SaleSender.UnitTaken));
            CancellationToken ct = parent.parent.ServiceCancellation;
            var (assets, problem) = await ReadSteamInventoryAsync();
            if (problem is SteamSellResult unreadable) return (null, unreadable);
            var units = assets!.Where(a => a.MarketHashName == marketHashName).ToList();
            if (units.Count == 0)
            {
                parent.parent.ServiceLogError($"Could not find asset ID for item {marketHashName} in Steam inventory.");
                return (null, new SteamSellResult(SteamSellOutcome.NotInInventory, "not in the Steam inventory (sold or moved by hand?)"));
            }

            var csfloat = parent.parent.csFloatWrapper;
            HashSet<string>? own = null;
            if (position.ItemFloatValue > 0)
            {
                List<CSFloat.CSFloatWrapper.InventoryItem> seen;
                try { seen = await csfloat.GetInventoryAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return (null, new SteamSellResult(SteamSellOutcome.InventoryUnavailable, "couldn't read the CSFloat inventory to tell which unit is the bot's: " + ex.Message));
                }
                // An empty answer is likelier a hiccup than an emptied inventory.
                if (seen.Count == 0) return (null, new SteamSellResult(SteamSellOutcome.InventoryUnavailable, "the CSFloat inventory came back empty"));
                own = seen.Where(i => i.MarketHashName == marketHashName && i.FloatValue is double f && Math.Abs(f - position.ItemFloatValue) < 1e-5)
                    .Select(i => i.AssetId).ToHashSet(StringComparer.Ordinal);
            }

            // Other positions' units listed on CSFloat stay in the Steam inventory, still marketable, and so do units in a
            // trade offer an old buyer can still accept.
            var excluded = Engine.SaleSender.UnitsInOpenOffers(parent.parent.scanalytics.PurchasesSnapshot());
            var relisted = parent.parent.scanalytics.PurchasesSnapshot().Where(o => o.CSFloatListingID != position.CSFloatListingID
                && o.ItemMarketHashName == marketHashName && o.CurrentStrategicStage == Scanalytics.StrategicStages.WaitingForCSFloatResale
                && !string.IsNullOrEmpty(o.CSFloatResaleListingID)).ToList();
            foreach (var other in relisted)
            {
                try
                {
                    var listing = await csfloat.GetListingAsync(other.CSFloatResaleListingID, ct);
                    if (!string.IsNullOrEmpty(listing?.AssetId)) excluded.Add(listing.AssetId);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return (null, new SteamSellResult(SteamSellOutcome.InventoryUnavailable, "couldn't read another unit's CSFloat listing: " + ex.Message));
                }
            }

            lock (claimedAssets)
            {
                DateTime now = DateTime.UtcNow;
                foreach (var stale in claimedAssets.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) claimedAssets.Remove(stale);
                var (assetId, refused) = PickUnit(units, own, excluded, claimedAssets.ContainsKey);
                if (assetId != null) claimedAssets[assetId] = DateTime.MaxValue;
                else parent.parent.ServiceLogError($"Not listing {marketHashName} on Steam: {refused!.Value.Detail}.");
                return (assetId, refused);
            }
        }

        private void ReleaseAsset(string assetId, bool listed)
        {
            lock (claimedAssets)
            {
                if (listed) claimedAssets[assetId] = DateTime.UtcNow + ListedClaimHold;
                else claimedAssets.Remove(assetId);
            }
            if (listed) lastInventoryRead = null;
        }

        /// <summary>The whole CS2 inventory (or why it can't be read), read at most once a minute for every sale.</summary>
        private async Task<(List<InventoryAsset>? Assets, SteamSellResult? Problem)> ReadSteamInventoryAsync()
        {
            await inventoryGate.WaitAsync();
            try
            {
                var last = lastInventoryRead;
                if (last != null && DateTime.UtcNow - last.AtUtc <= InventorySnapshotAge) return (last.Assets, last.Problem);
                var (assets, problem) = await FetchSteamInventoryAsync();
                lastInventoryRead = new InventoryRead(DateTime.UtcNow, assets, problem);
                return (assets, problem);
            }
            finally
            {
                inventoryGate.Release();
            }
        }

        private async Task<(List<InventoryAsset>? Assets, SteamSellResult? Problem)> FetchSteamInventoryAsync()
        {
            if (!await CheckIfCommunityCookieStringWorks())
            {
                parent.parent.ServiceLogError("Not logged in, can't fetch Steam inventory.");
                return (null, new SteamSellResult(SteamSellOutcome.LoginUnavailable, SessionProblem ?? "not logged in to Steam"));
            }

            string cookieString = await ProduceCommunityCookieString();
            string steamID = GetEffectiveSteamId();
            var result = new List<InventoryAsset>();
            string? lastAssetId = null;
            bool moreItems = true;

            int throttled = 0;
            while (moreItems)
            {
                string url = $"https://steamcommunity.com/inventory/{steamID}/{SteamAPIWrapper.CS2APPID}/2?l=english&count={InventoryPageSize}";
                if (lastAssetId != null)
                {
                    url += $"&start_assetid={lastAssetId}";
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("Cookie", cookieString);
                using HttpResponseMessage response = await CommunityHttp.SendAsync(request);

                if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                {
                    if (++throttled > 5)
                    {
                        parent.parent.ServiceLogError("Steam inventory stayed rate limited after 5 attempts; giving up for now.");
                        return (null, new SteamSellResult(SteamSellOutcome.InventoryUnavailable, "Steam's inventory stayed rate limited"));
                    }
                    parent.parent.ServiceLog("Steam inventory rate limited, waiting 30 seconds...");
                    await Task.Delay(30000);
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                {
                    parent.parent.ServiceLogError($"Failed to fetch Steam inventory. Status: {response.StatusCode}");
                    return (null, new SteamSellResult(SteamSellOutcome.InventoryUnavailable, $"Steam's inventory answered {(int)response.StatusCode}"));
                }

                string content = await response.Content.ReadAsStringAsync();
                dynamic json = JsonConvert.DeserializeObject(content);

                // Build a lookup from classid+instanceid → description for efficiency
                var descLookup = new Dictionary<string, dynamic>();
                if (json.descriptions != null)
                {
                    foreach (var desc in json.descriptions)
                    {
                        string key = Convert.ToString(desc.classid) + "_" + Convert.ToString(desc.instanceid);
                        descLookup.TryAdd(key, desc);
                    }
                }

                string? pageLast = null;
                if (json.assets != null)
                {
                    foreach (var asset in json.assets)
                    {
                        string key = Convert.ToString(asset.classid) + "_" + Convert.ToString(asset.instanceid);
                        string assetId = Convert.ToString((object)asset.assetid) ?? "";
                        pageLast = assetId;
                        if (descLookup.TryGetValue(key, out var desc))
                        {
                            string name = Convert.ToString((object)desc.market_hash_name) ?? "";
                            bool marketable = Convert.ToInt32((object)desc.marketable) == 1;
                            result.Add(new InventoryAsset(assetId, name, marketable));
                        }
                    }
                }

                moreItems = json.more_items != null && (bool)json.more_items;
                string? nextStart = json.last_assetid != null ? Convert.ToString((object)json.last_assetid) : pageLast;
                if (moreItems && (string.IsNullOrEmpty(nextStart) || nextStart == lastAssetId)) break; // no progress: stop rather than loop
                lastAssetId = nextStart;
            }

            parent.parent.ServiceLog($"Steam inventory read: {result.Count} assets.");
            return (result, null);
        }

        /// <summary>Lists the unit on the Steam Market. Never throws for Steam's answers; says what stopped it.</summary>
        public async Task<SteamSellResult> SellItem(Scanalytics.PurchasedListing purchasedListing, int salePriceInPence)
        {
            var (assetId, problem) = await FindInventoryAssetAsync(purchasedListing);
            if (problem is SteamSellResult stopped) return stopped;
            if (string.IsNullOrEmpty(assetId)) return new SteamSellResult(SteamSellOutcome.NotInInventory, "not in the Steam inventory");

            bool submitted = false;
            try
            {
                return await ListAssetAsync(purchasedListing, assetId, salePriceInPence, () => submitted = true);
            }
            finally
            {
                ReleaseAsset(assetId, submitted);
            }
        }

        private async Task<SteamSellResult> ListAssetAsync(Scanalytics.PurchasedListing purchasedListing, string assetId, int salePriceInPence, Action markSubmitted)
        {
            string cookieString = await ProduceCommunityCookieString();
            string? sessionId = ExtractSessionIdFromCookies(cookieString);
            if (string.IsNullOrEmpty(sessionId))
            {
                parent.parent.ServiceLogError("Could not extract sessionid from Steam cookies.");
                return new SteamSellResult(SteamSellOutcome.LoginUnavailable, SessionProblem ?? "no Steam session cookie");
            }

            // sellitem's "price" is what the seller receives. Steam's fee rounding means floor(price/1.15)
            // can land a penny above the buy order and leave the item listed instead of sold.
            int sellerReceivesInPence = Omnipotent.Services.CS2ArbitrageBot.Engine.ArbitrageMath.SteamSellerReceives(salePriceInPence);
            if (sellerReceivesInPence <= 0)
            {
                parent.parent.ServiceLogError($"Refusing to list {purchasedListing.ItemMarketHashName}: sale price {salePriceInPence}p leaves nothing after Steam fees.");
                return new SteamSellResult(SteamSellOutcome.Refused, $"a {salePriceInPence}p sale leaves nothing after Steam's fees");
            }
            string url = "https://steamcommunity.com/market/sellitem/";

            using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.Add("Cookie", cookieString);
            client.DefaultRequestHeaders.Add("Referer", $"https://steamcommunity.com/profiles/{GetEffectiveSteamId()}/inventory");

            int retryCount = 0;
            const int maxRetries = 5;
            const int baseDelay = 2000; // 2 seconds

            while (retryCount < maxRetries)
            {
                var formContent = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    { "sessionid", sessionId },
                    { "appid", SteamAPIWrapper.CS2APPID },
                    { "contextid", "2" },
                    { "assetid", assetId },
                    { "amount", "1" },
                    { "price", sellerReceivesInPence.ToString() }
                });

                HttpResponseMessage response = await client.PostAsync(url, formContent);
                string responseBody = await response.Content.ReadAsStringAsync();

                if (response.IsSuccessStatusCode)
                {
                    dynamic json = JsonConvert.DeserializeObject(responseBody);
                    if (json.success == true)
                    {
                        markSubmitted();
                        parent.parent.ServiceLog($"Successfully submitted sell request for {purchasedListing.ItemMarketHashName} on Steam Market for £{salePriceInPence / 100.0:F2}. Awaiting mobile confirmation.");

                        bool confirmed = await WaitForSteamMobileConfirmation(purchasedListing.ItemMarketHashName, salePriceInPence, purchasedListing.ItemFloatValue);
                        return confirmed
                            ? SteamSellResult.Ok()
                            : new SteamSellResult(SteamSellOutcome.NotConfirmed, "listed on Steam, but the listing was not confirmed in the Steam app");
                    }
                    else
                    {
                        string message = json.message ?? "Unknown error";
                        parent.parent.ServiceLogError($"Steam sellitem returned success=false: {message}");

                        if (retryCount < maxRetries - 1)
                        {
                            await Task.Delay(baseDelay * (int)Math.Pow(2, retryCount));
                            retryCount++;
                            continue;
                        }
                        return new SteamSellResult(SteamSellOutcome.Refused, "Steam refused the listing: " + message);
                    }
                }
                else
                {
                    parent.parent.ServiceLogError($"Steam sellitem failed. Status: {response.StatusCode}, Body: {responseBody}");
                    if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                    {
                        MarkSessionDown($"Steam refused the session when listing ({(int)response.StatusCode})");
                        return new SteamSellResult(SteamSellOutcome.LoginUnavailable, sessionProblem ?? "Steam refused the session");
                    }

                    if (retryCount < maxRetries - 1)
                    {
                        await Task.Delay(baseDelay * (int)Math.Pow(2, retryCount));
                        retryCount++;
                        continue;
                    }
                    bool outage = (int)response.StatusCode >= 500 || response.StatusCode is System.Net.HttpStatusCode.TooManyRequests or System.Net.HttpStatusCode.RequestTimeout;
                    return new SteamSellResult(outage ? SteamSellOutcome.MarketUnavailable : SteamSellOutcome.Refused, $"Steam's sellitem answered {(int)response.StatusCode}");
                }
            }

            parent.parent.ServiceLogError($"Exceeded maximum retries for selling {purchasedListing.ItemMarketHashName}.");
            return new SteamSellResult(SteamSellOutcome.Refused, "Steam kept refusing the listing");
        }

        /// <summary>
        /// One Discord prompt per listing (it used to be "are you ready?" followed by "confirmed?"):
        /// confirm it in the Steam app, then tap Done.
        /// </summary>
        private async Task<bool> WaitForSteamMobileConfirmation(string itemName, int salePriceInPence, float floatValue = 0)
        {
            try
            {
                // The float says which unit is being sold, so a copy Klives keeps can't be confirmed by mistake.
                string unit = floatValue > 0 ? $" (float {floatValue.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture)})" : "";
                string confirmResponse = (string)await parent.parent.ExecuteServiceMethod<Omnipotent.Services.Notifications.NotificationsService>(
                    "SendButtonsPromptToKlivesDiscord",
                    "CS2 Arbitrage — confirm the Steam listing",
                    $"**{itemName}**{unit} is listed on the Steam Market at **£{salePriceInPence / 100.0:F2}** and needs your confirmation.\n" +
                    "Steam app → Confirmations → Confirm, then tap **Done**.",
                    new Dictionary<string, DSharpPlus.ButtonStyle>
                    {
                        { "Done", DSharpPlus.ButtonStyle.Success },
                        { "Skip", DSharpPlus.ButtonStyle.Secondary }
                    },
                    TimeSpan.FromHours(24)
                );

                if (confirmResponse == "Done")
                {
                    parent.parent.ServiceLog($"Mobile confirmation acknowledged for {itemName}.");
                    return true;
                }
                parent.parent.ServiceLogError($"Mobile confirmation was not completed for {itemName}. Response: {confirmResponse}");
                return false;
            }
            catch (Exception ex)
            {
                parent.parent.ServiceLogError(ex, $"Error waiting for mobile confirmation for {itemName}.");
                return false;
            }
        }

        private static string? ExtractSessionIdFromCookies(string cookieString)
        {
            foreach (string part in cookieString.Split(';', StringSplitOptions.TrimEntries))
            {
                if (part.StartsWith("sessionid=", StringComparison.OrdinalIgnoreCase))
                {
                    return part["sessionid=".Length..];
                }
            }
            return null;
        }

        /// <summary>Shared pooled client for logged-in community requests (cookies are set per request).</summary>
        internal static readonly HttpClient CommunityHttp = new(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            UseCookies = false,
            AllowAutoRedirect = false,
        })
        { Timeout = TimeSpan.FromSeconds(30) };

        /// <summary>
        /// Wallet balance. Primary source is the Web API the redesigned Steam site itself uses
        /// (IUserAccountService/GetClientWalletDetails, authorised by the SteamKit2 access token); the old
        /// market-page HTML scrape is the fallback. Returns null (never throws) when both fail.
        /// </summary>
        public async Task<SteamBalance?> GetSteamBalance()
        {
            try
            {
                var viaApi = await GetSteamBalanceViaWebApi();
                if (viaApi != null) return viaApi;
            }
            catch (Exception ex)
            {
                parent.parent.ServiceLogError($"Steam wallet Web API lookup failed: {ex.Message}");
            }

            if (!await CheckIfCommunityCookieStringWorks())
            {
                // Once per problem, not on every 10-minute probe (the status route and the page carry the live state).
                string problem = SessionProblem ?? "not logged in";
                if (problem != lastLoggedBalanceProblem)
                {
                    lastLoggedBalanceProblem = problem;
                    parent.parent.ServiceLogError($"Not logged in, so can't get steam balance ({problem}). Not repeated until the problem changes.");
                }
                return null;
            }
            try
            {
                string cookieString = await ProduceCommunityCookieString();
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://steamcommunity.com/market/");
                request.Headers.TryAddWithoutValidation("Cookie", cookieString);
                using var response = await CommunityHttp.SendAsync(request);
                string content = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                {
                    parent.parent.ServiceLogError($"Failed to retrieve Steam balance page ({(int)response.StatusCode}).");
                    return null;
                }
                double? pounds = ParseWalletBalanceFromMarketHtml(content);
                if (pounds == null)
                {
                    parent.parent.ServiceLogError("Steam balance not found in the market page HTML (layout changed?).");
                    return null;
                }
                return new SteamBalance { UsableBalanceInPounds = pounds.Value, PendingBalanceInPounds = 0, TotalBalanceInPounds = pounds.Value };
            }
            catch (Exception ex)
            {
                parent.parent.ServiceLogError($"Failed to read Steam balance: {ex.Message}");
                return null;
            }
        }

        private async Task<SteamBalance?> GetSteamBalanceViaWebApi()
        {
            if (!await EnsureSteamAuthAsync() || string.IsNullOrWhiteSpace(steamAccessToken)) return null;
            using var request = new HttpRequestMessage(HttpMethod.Post,
                "https://api.steampowered.com/IUserAccountService/GetClientWalletDetails/v1/?access_token=" + Uri.EscapeDataString(steamAccessToken));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["include_balance_in_usd"] = "false",
                ["wallet_region"] = "1",
                ["include_formatted_balance"] = "true",
            });
            using var response = await CommunityHttp.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode) return null;
            var parsed = ParseWalletDetails(body);
            if (parsed != null) MarkSessionWorking(); // the access token works
            return parsed;
        }

        /// <summary>Parses GetClientWalletDetails: balance / delayed_balance are minor units (pence for a GBP wallet).</summary>
        internal static SteamBalance? ParseWalletDetails(string body)
        {
            var root = Newtonsoft.Json.Linq.JObject.Parse(body);
            var r = root["response"] as Newtonsoft.Json.Linq.JObject ?? root;
            if (r["balance"] == null) return null;
            if (r["has_wallet"] != null && r.Value<bool?>("has_wallet") == false) return null;
            long balance = long.TryParse(r["balance"]!.ToString(), out var b) ? b : 0;
            long delayed = r["delayed_balance"] != null && long.TryParse(r["delayed_balance"]!.ToString(), out var d) ? d : 0;
            return new SteamBalance
            {
                UsableBalanceInPounds = balance / 100.0,
                PendingBalanceInPounds = delayed / 100.0,
                TotalBalanceInPounds = (balance + delayed) / 100.0,
            };
        }

        internal static double? ParseWalletBalanceFromMarketHtml(string content)
        {
            var match = System.Text.RegularExpressions.Regex.Match(content, @"id=""marketWalletBalanceAmount""[^>]*>\s*[^\d<]*([\d.,]+)");
            if (!match.Success) return null;
            string number = match.Groups[1].Value.Replace(",", "");
            return double.TryParse(number, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double pounds) ? pounds : null;
        }

        /// <summary>Startup: uses the saved login if Steam still accepts it. Never prompts — see <see cref="RequestInteractiveLoginAsync"/>.</summary>
        public async Task InitialiseLogin()
        {
            await LoadLoginPromptStateAsync();
            if (await EnsureSteamAuthAsync() && await CheckIfCommunityCookieStringWorks(reLogin: true))
            {
                parent.parent.ServiceLog("SteamKit2 refresh-token login is ready for Steam community requests.");
            }
            else
            {
                string next = SessionNeedsApproval ? "Selling on Steam waits until Klives approves a new login; the bot asks when something needs it." : "The bot keeps trying by itself.";
                parent.parent.ServiceLogError($"Steam login is not working ({SessionProblem ?? "unknown reason"}). {next}", false);
            }
        }

        /// <summary>
        /// Asks Klives to approve a Steam login (one Discord prompt) when the saved one no longer works. At most one
        /// prompt is open at a time, and after one is declined, times out or fails, none is sent for
        /// <see cref="LoginPromptCooldown"/> — across restarts, since the time is saved. A prompt that was still open
        /// when the process stopped can't be answered any more, so that one is re-sent. Returns whether the session works now.
        /// </summary>
        public async Task<bool> RequestInteractiveLoginAsync(string reason, bool askedByKlives = false)
        {
            if (Interlocked.CompareExchange(ref interactiveLoginRunning, 1, 0) != 0) return false;
            try
            {
                await LoadLoginPromptStateAsync();
                // The cooldown keeps background work from nagging; Klives asking from the page is never refused by it.
                if (!askedByKlives && LastLoginPromptUtc is DateTime last && LastLoginPromptOutcome != "open" && DateTime.UtcNow - last < LoginPromptCooldown) return false;
                loginPromptReason = reason;
                return await EnsureSteamAuthAsync(forceRefresh: true, interactive: true) && await CheckIfCommunityCookieStringWorks(reLogin: false);
            }
            finally
            {
                loginPromptReason = null;
                Interlocked.Exchange(ref interactiveLoginRunning, 0);
            }
        }

        /// <summary>
        /// Makes sure there is an access token, renewing it from the approved login before it runs out. Without
        /// <paramref name="interactive"/> it never asks Klives: what is wrong is recorded in <see cref="SessionProblem"/>
        /// and false returned, and it gives up after a short wait rather than queue behind an open login prompt.
        /// <paramref name="forceRefresh"/>: Steam no longer accepts the current access token.
        /// </summary>
        private async Task<bool> EnsureSteamAuthAsync(bool forceRefresh = false, bool interactive = false)
        {
            if (interactive) await authLock.WaitAsync();
            else if (!await authLock.WaitAsync(BackgroundAuthWait))
                return !forceRefresh && SteamLoginRenewal.IsUsable(steamAccessToken, DateTime.UtcNow); // a login prompt is open: the current session still serves
            try
            {
                await LoadSteamAuthStateFromDisk();
                if (tokensUnsaved) await SaveSteamAuthStateToDisk();

                if (!interactive)
                {
                    DateTime now = DateTime.UtcNow;
                    bool refusedRecently = ShouldSkipRejectedToken(steamRefreshToken, rejectedTokenFingerprint, rejectedTokenAtUtc, now);
                    switch (SteamLoginRenewal.NextStep(steamAccessToken, steamRefreshToken, forceRefresh, refusedRecently, steamUnreachableUtc, now))
                    {
                        case SteamAuthStep.UseCurrent:
                            return true;
                        case SteamAuthStep.WaitForSteam:
                            MarkSteamUnreachable();
                            return false;
                        case SteamAuthStep.NeedsApproval:
                            MarkSessionDown(string.IsNullOrWhiteSpace(steamRefreshToken)
                                ? "there is no saved Steam login; it needs approving in the Steam app"
                                : LoginRejectedProblem);
                            return false;
                    }
                }

                if (!ulong.TryParse(parent.SteamIDOfSteamClient, out ulong steamId64))
                {
                    parent.parent.ServiceLogError($"Invalid SteamID configured: {parent.SteamIDOfSteamClient}");
                    MarkSessionDown("the configured SteamID is invalid");
                    return false;
                }
                steamId64 = ResolveSteamIdForTokenGeneration(steamId64);

                var outcome = string.IsNullOrWhiteSpace(steamRefreshToken) ? SteamRenewalOutcome.Refused : await RenewAccessTokenAsync(steamId64);
                if (outcome == SteamRenewalOutcome.Renewed) return true;

                if (!interactive)
                {
                    // Renewing starts early, so the current session usually still has hours left: nothing is wrong yet.
                    if (!forceRefresh && SteamLoginRenewal.IsUsable(steamAccessToken, DateTime.UtcNow)) return true;
                    if (outcome == SteamRenewalOutcome.Refused) MarkSessionDown(LoginRejectedProblem);
                    else MarkSteamUnreachable();
                    return false;
                }

                if (!await AcquireRefreshTokenProgrammatically()) return false;
                // The login came with its own access token. Renewing at once is only a check that this login can be kept
                // alive: a failure there must not throw away what Klives has just approved.
                if (await RenewAccessTokenAsync(steamId64) == SteamRenewalOutcome.Renewed) return true;
                if (string.IsNullOrWhiteSpace(steamAccessToken))
                {
                    parent.parent.ServiceLogError("Steam gave no access token even after a new login.");
                    MarkSessionDown("the approved Steam login returned no usable access token");
                    return false;
                }
                steamSessionId = Guid.NewGuid().ToString("N");
                return true;
            }
            catch (Exception ex)
            {
                parent.parent.ServiceLogError(ex, "Failed to authenticate with SteamKit2 refresh token.");
                return false;
            }
            finally
            {
                authLock.Release();
            }
        }

        private const string LoginRejectedProblem = "Steam rejected the saved login; it needs approving in the Steam app";

        private void MarkSteamUnreachable() => MarkSessionDown("Steam can't be reached to renew the login; the bot keeps trying", needsApproval: false);

        private async Task LoadLoginPromptStateAsync()
        {
            try
            {
                string stateJson = await parent.parent.GetDataHandler().ReadDataFromFile(OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotSteamAuthState));
                if (string.IsNullOrWhiteSpace(stateJson)) return;
                var state = JsonConvert.DeserializeObject<SteamAuthState>(stateJson);
                if (state == null) return;
                LastLoginPromptUtc = state.LastLoginPromptUtc;
                LastLoginPromptOutcome = state.LastLoginPromptOutcome;
            }
            catch { }
        }

        /// <summary>Saves when Klives was asked to approve a login and how it ended, keeping the rest of the auth state.</summary>
        private async Task RecordLoginPromptAsync(DateTime atUtc, string outcome)
        {
            LastLoginPromptUtc = atUtc;
            LastLoginPromptOutcome = outcome;
            try
            {
                string statePath = OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotSteamAuthState);
                string existing = await parent.parent.GetDataHandler().ReadDataFromFile(statePath);
                var state = string.IsNullOrWhiteSpace(existing) ? new SteamAuthState() : JsonConvert.DeserializeObject<SteamAuthState>(existing) ?? new SteamAuthState();
                state.LastLoginPromptUtc = atUtc;
                state.LastLoginPromptOutcome = outcome;
                await parent.parent.GetDataHandler().WriteToFile(statePath, JsonConvert.SerializeObject(state, Formatting.Indented));
            }
            catch (Exception ex)
            {
                parent.parent.ServiceLogError(ex, "Couldn't save the Steam login prompt state.", false);
            }
        }

        /// <summary>
        /// Gets a new access token from the approved login and saves it at once: when Steam hands out a new refresh token
        /// with it, the old one is dead from that moment. The current access token is kept when it fails.
        /// </summary>
        private async Task<SteamRenewalOutcome> RenewAccessTokenAsync(ulong steamId64)
        {
            string accountName = steamAccountName ?? (await parent.parent.GetStringOmniSetting("CS2ArbitrageBotSteamLoginUsername", "", false, true)).Trim();
            if (string.IsNullOrEmpty(accountName))
            {
                parent.parent.ServiceLogError("No Steam username is configured, so the saved Steam login can't be renewed.");
                return SteamRenewalOutcome.Refused;
            }

            var result = await SteamLoginRenewal.RenewAsync(accountName, steamId64, steamRefreshToken!);
            switch (result.Outcome)
            {
                case SteamRenewalOutcome.Renewed:
                    steamAccessToken = result.AccessToken;
                    steamRefreshToken = result.RefreshToken ?? steamRefreshToken;
                    authenticatedSteamId64 = TryExtractSteamIdFromJwt(steamAccessToken) ?? TryExtractSteamIdFromJwt(steamRefreshToken) ?? steamId64;
                    steamSessionId = Guid.NewGuid().ToString("N");
                    rejectedTokenFingerprint = null;
                    lastRenewedUtc = DateTime.UtcNow;
                    steamUnreachableUtc = default;
                    renewalTroubleLogged = false;
                    tokensUnsaved = true;
                    await SaveSteamAuthStateToDisk();
                    parent.parent.ServiceLog($"Steam login renewed without asking: this session lasts until {SteamLoginRenewal.TokenTimes(steamAccessToken).ExpiresUtc:yyyy-MM-dd HH:mm} UTC, the approved login until {ApprovalEndsUtc:yyyy-MM-dd} (Steam extends it).");
                    break;
                case SteamRenewalOutcome.Refused:
                    // Remembered, so background checks stop offering Steam a login it has just turned down.
                    string? fingerprint = TokenFingerprint(steamRefreshToken);
                    if (fingerprint != rejectedTokenFingerprint)
                        parent.parent.ServiceLogError($"Steam refused the saved login ({result.Detail}); background checks retry it every {RejectedTokenRetry.TotalHours:0} h until Klives approves a new one.");
                    rejectedTokenFingerprint = fingerprint;
                    rejectedTokenAtUtc = DateTime.UtcNow;
                    break;
                default:
                    steamUnreachableUtc = DateTime.UtcNow;
                    if (!renewalTroubleLogged)
                        parent.parent.ServiceLogError($"Couldn't reach Steam to renew the login ({result.Detail}); trying again every {SteamLoginRenewal.UnreachableRetry.TotalMinutes:0} minutes or so. Not repeated until it works.");
                    renewalTroubleLogged = true;
                    break;
            }
            return result.Outcome;
        }

        /// <summary>The interactive login: Steam sends a sign-in request to Klives's Steam app and a Discord prompt asks him to approve it.</summary>
        private async Task<bool> AcquireRefreshTokenProgrammatically()
        {
            SteamClient client = new();
            DateTime? promptedAt = null;
            try
            {
                var credentials = await LoadSteamCredentialsFromDisk();
                if (credentials == null)
                {
                    parent.parent.ServiceLogError("Steam username/password not configured on disk. Cannot programmatically obtain refresh token.");
                    MarkSessionDown("no Steam username/password is configured");
                    return false;
                }

                if (!await ConnectSteamClientAsync(client, "begin credentials auth session"))
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(credentials.Value.Username) || string.IsNullOrWhiteSpace(credentials.Value.Password))
                {
                    parent.parent.ServiceLogError("Steam username/password settings are empty. Cannot log in to Steam.");
                    MarkSessionDown("the Steam username/password settings are empty");
                    return false;
                }

                promptedAt = DateTime.UtcNow;
                lastLoginPromptAnswer = null;
                loginPromptOpen = true;
                await RecordLoginPromptAsync(promptedAt.Value, "open");
                var authSession = await client.Authentication.BeginAuthSessionViaCredentialsAsync(new AuthSessionDetails
                {
                    Username = credentials.Value.Username,
                    Password = credentials.Value.Password,
                    IsPersistentSession = true,
                    GuardData = credentials.Value.GuardData,
                    Authenticator = new SteamMobileOnlyAuthenticator(this),
                    DeviceFriendlyName = "Omnipotent-CS2ArbitrageBot",
                    WebsiteID = "Community"
                });

                AuthPollResult authResult = await authSession.PollingWaitForResultAsync();
                if (string.IsNullOrWhiteSpace(authResult.RefreshToken))
                {
                    parent.parent.ServiceLogError("Steam login succeeded but returned no refresh token.");
                    await RecordLoginPromptAsync(promptedAt.Value, "failed: Steam returned no refresh token");
                    MarkSessionDown("the approved Steam login returned no refresh token");
                    return false;
                }

                steamRefreshToken = authResult.RefreshToken;
                steamAccessToken = authResult.AccessToken;
                authenticatedSteamId64 = TryExtractSteamIdFromJwt(steamRefreshToken) ?? TryExtractSteamIdFromJwt(steamAccessToken);

                steamAccountName = string.IsNullOrWhiteSpace(authResult.AccountName) ? credentials.Value.Username : authResult.AccountName;
                rejectedTokenFingerprint = null;
                tokensUnsaved = true;
                await SaveSteamAuthStateToDisk(authResult.NewGuardData);
                await RecordLoginPromptAsync(promptedAt.Value, "approved");

                parent.parent.ServiceLog("Programmatically obtained Steam refresh token via SteamKit2 credentials flow.");
                return true;
            }
            catch (Exception ex)
            {
                parent.parent.ServiceLogError(ex, "Programmatic Steam refresh-token acquisition failed.");
                string outcome = lastLoginPromptAnswer switch
                {
                    null => "failed: " + ex.Message,
                    "Done" => "approved in Discord, but Steam did not complete the login: " + ex.Message,
                    "Not now" => "declined",
                    var other => "not approved (" + other + ")",
                };
                if (promptedAt is DateTime at) await RecordLoginPromptAsync(at, outcome);
                MarkSessionDown("the Steam login was not approved (" + outcome + ")");
                return false;
            }
            finally
            {
                loginPromptOpen = false;
                client.Disconnect();
            }
        }

        private async Task<bool> ConnectSteamClientAsync(SteamClient client, string operation)
        {
            TaskCompletionSource<bool> connectedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            CallbackManager callbackManager = new(client);

            callbackManager.Subscribe<SteamClient.ConnectedCallback>(callback =>
            {
                connectedTcs.TrySetResult(true);
            });

            callbackManager.Subscribe<SteamClient.DisconnectedCallback>(_ =>
            {
                connectedTcs.TrySetResult(false);
            });

            client.Connect();

            using CancellationTokenSource timeoutCts = new(TimeSpan.FromSeconds(20));
            try
            {
                while (!connectedTcs.Task.IsCompleted && !timeoutCts.IsCancellationRequested)
                {
                    callbackManager.RunWaitCallbacks(TimeSpan.FromMilliseconds(250));
                    await Task.Yield();
                }
            }
            catch (Exception ex)
            {
                parent.parent.ServiceLogError(ex, $"Steam client callback loop failed while trying to {operation}.");
                return false;
            }

            if (!connectedTcs.Task.IsCompleted)
            {
                parent.parent.ServiceLogError($"Timed out connecting Steam client while trying to {operation}.");
                return false;
            }

            bool connected = await connectedTcs.Task;
            if (!connected)
            {
                parent.parent.ServiceLogError($"Steam client connection failed while trying to {operation}.");
            }

            return connected;
        }

        private string GetEffectiveSteamId()
        {
            return (authenticatedSteamId64 ?? 0) > 0 ? authenticatedSteamId64!.Value.ToString() : parent.SteamIDOfSteamClient;
        }

        private ulong ResolveSteamIdForTokenGeneration(ulong configuredSteamId64)
        {
            ulong? tokenSteamId64 = TryExtractSteamIdFromJwt(steamRefreshToken);
            if (!tokenSteamId64.HasValue)
            {
                return configuredSteamId64;
            }

            authenticatedSteamId64 = tokenSteamId64.Value;
            if (tokenSteamId64.Value != configuredSteamId64)
            {
                parent.parent.ServiceLogError($"Configured SteamID ({configuredSteamId64}) differs from refresh-token SteamID ({tokenSteamId64.Value}). Using refresh-token SteamID for token generation.");
                return tokenSteamId64.Value;
            }

            return configuredSteamId64;
        }

        private static ulong? TryExtractSteamIdFromJwt(string? jwt)
        {
            if (string.IsNullOrWhiteSpace(jwt))
            {
                return null;
            }

            try
            {
                string[] parts = jwt.Split('.');
                if (parts.Length < 2)
                {
                    return null;
                }

                string payload = parts[1].Replace('-', '+').Replace('_', '/');
                switch (payload.Length % 4)
                {
                    case 2: payload += "=="; break;
                    case 3: payload += "="; break;
                }

                string payloadJson = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
                dynamic parsed = JsonConvert.DeserializeObject(payloadJson);
                string? subject = Convert.ToString(parsed?.sub);
                return ulong.TryParse(subject, out ulong parsedSteamId) ? parsedSteamId : null;
            }
            catch
            {
                return null;
            }
        }

        private async Task<(string Username, string Password, string? GuardData)?> LoadSteamCredentialsFromDisk()
        {
            string username = await parent.parent.GetStringOmniSetting("CS2ArbitrageBotSteamLoginUsername", "", false, true);
            string password = await parent.parent.GetStringOmniSetting("CS2ArbitrageBotSteamLoginPassword", "", true, true);

            string? guardData = null;
            try
            {
                string statePath = OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotSteamAuthState);
                string stateJson = await parent.parent.GetDataHandler().ReadDataFromFile(statePath);
                if (!string.IsNullOrWhiteSpace(stateJson))
                {
                    SteamAuthState? state = JsonConvert.DeserializeObject<SteamAuthState>(stateJson);
                    guardData = Unseal(state?.GuardData);
                }
            }
            catch { }

            return (username.Trim(), password.Trim(), guardData);
        }

        private async Task LoadSteamAuthStateFromDisk()
        {
            try
            {
                bool plainOnDisk = false;
                string statePath = OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotSteamAuthState);
                string stateJson = File.Exists(statePath) ? await parent.parent.GetDataHandler().ReadDataFromFile(statePath) : "";
                if (!string.IsNullOrWhiteSpace(stateJson))
                {
                    SteamAuthState? state = JsonConvert.DeserializeObject<SteamAuthState>(stateJson);
                    if (state is not null)
                    {
                        steamRefreshToken ??= Unseal(state.RefreshToken);
                        steamAccessToken ??= Unseal(state.AccessToken);
                        steamAccountName ??= string.IsNullOrWhiteSpace(state.AccountName) ? null : state.AccountName;
                        plainOnDisk = HasPlainSecret(state);
                    }
                }

                authenticatedSteamId64 ??= TryExtractSteamIdFromJwt(steamAccessToken) ?? TryExtractSteamIdFromJwt(steamRefreshToken);

                string refreshTokenPath = OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotSteamRefreshToken);
                if (File.Exists(refreshTokenPath))
                {
                    plainOnDisk = true;
                    if (string.IsNullOrWhiteSpace(steamRefreshToken))
                    {
                        string rawToken = await parent.parent.GetDataHandler().ReadDataFromFile(refreshTokenPath);
                        if (!string.IsNullOrWhiteSpace(rawToken))
                        {
                            steamRefreshToken = rawToken.Trim();
                            authenticatedSteamId64 ??= TryExtractSteamIdFromJwt(steamRefreshToken);
                        }
                    }
                }

                // Seal what was saved in plain text (and drop the old token file) once there is a token to keep.
                if (plainOnDisk && !string.IsNullOrWhiteSpace(steamRefreshToken)) await SaveSteamAuthStateToDisk();
            }
            catch (Exception ex)
            {
                parent.parent.ServiceLogError(ex, "Failed loading Steam auth state from disk.");
            }
        }

        private async Task SaveSteamAuthStateToDisk(string? newGuardData = null)
        {
            // Merge: GuardData (it spares a re-approval of this machine on the next login) must survive token refreshes.
            string statePath = OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotSteamAuthState);
            SteamAuthState state;
            try
            {
                string existing = await parent.parent.GetDataHandler().ReadDataFromFile(statePath);
                state = string.IsNullOrWhiteSpace(existing) ? new SteamAuthState() : JsonConvert.DeserializeObject<SteamAuthState>(existing) ?? new SteamAuthState();
            }
            catch
            {
                // An unreadable file (not a missing one) is kept aside rather than lost with its guard data.
                if (File.Exists(statePath))
                {
                    try { File.Copy(statePath, statePath + ".unreadable.bak", overwrite: true); } catch { }
                }
                state = new SteamAuthState();
            }
            try
            {
                state.RefreshToken = Seal(steamRefreshToken);
                state.AccessToken = Seal(steamAccessToken);
                state.GuardData = Seal(string.IsNullOrWhiteSpace(newGuardData) ? state.GuardData : newGuardData);
            }
            catch (CryptographicException ex)
            {
                // Never fall back to plain text; the login still works from memory until the next restart.
                parent.parent.ServiceLogError(ex, "Couldn't encrypt the Steam tokens; they were not saved.", false);
                tokensUnsaved = false;
                return;
            }
            state.AccountName = steamAccountName ?? state.AccountName;
            state.UpdatedAtUtc = DateTime.UtcNow;

            string stateJson = JsonConvert.SerializeObject(state, Formatting.Indented);
            await parent.parent.GetDataHandler().WriteToFile(statePath, stateJson);
            tokensUnsaved = false;
            await RemoveLegacyRefreshTokenFileAsync();
        }

        /// <summary>Deletes the plain-text SteamRefreshToken.txt (the token now lives sealed in SteamAuthState.json).</summary>
        private async Task RemoveLegacyRefreshTokenFileAsync()
        {
            string refreshTokenPath = OmniPaths.GetPath(OmniPaths.GlobalPaths.CS2ArbitrageBotSteamRefreshToken);
            if (!File.Exists(refreshTokenPath)) return;
            try { await parent.parent.GetDataHandler().DeleteFile(refreshTokenPath); }
            catch (Exception ex) { parent.parent.ServiceLogError(ex, "Couldn't delete the old plain-text Steam refresh token file.", false); }
        }

        public async Task<string> ProduceCommunityCookieString()
        {
            if (!await EnsureSteamAuthAsync())
            {
                return "";
            }

            steamSessionId ??= Guid.NewGuid().ToString("N");
            string steamLoginSecure = Uri.EscapeDataString($"{GetEffectiveSteamId()}||{steamAccessToken}");
            return $"sessionid={steamSessionId}; steamLoginSecure={steamLoginSecure}; steamRememberLogin=true";
        }

        /// <summary>The signed-in session for sending and confirming trades, or null when there is none. Never asks Klives to log in.</summary>
        internal async Task<SteamWebSession?> TradeSessionAsync()
        {
            string cookies = await ProduceCommunityCookieString();
            string steamId = GetEffectiveSteamId();
            return cookies.Length == 0 || string.IsNullOrEmpty(steamSessionId) || string.IsNullOrEmpty(steamAccessToken) || string.IsNullOrEmpty(steamId)
                ? null
                : new SteamWebSession(cookies, steamSessionId, steamId, steamAccessToken);
        }

        private static async Task<bool> ProfileRedirectProvesLogin(string cookieString)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://steamcommunity.com/my/");
                request.Headers.TryAddWithoutValidation("Cookie", cookieString);
                using var response = await CommunityHttp.SendAsync(request);
                string location = response.Headers.Location?.ToString() ?? "";
                return (int)response.StatusCode is >= 300 and < 400
                       && (location.Contains("/profiles/", StringComparison.OrdinalIgnoreCase) || location.Contains("/id/", StringComparison.OrdinalIgnoreCase))
                       && !location.Contains("login", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> CheckIfCommunityCookieStringWorks(bool reLogin = true)
        {
            string url = "https://steamcommunity.com/market/mylistings?start=0&count=1";
            const int maxAttempts = 3;

            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                string cookieString = await ProduceCommunityCookieString();
                if (string.IsNullOrEmpty(cookieString))
                {
                    return false;
                }

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.TryAddWithoutValidation("Cookie", cookieString);
                    using HttpResponseMessage response = await CommunityHttp.SendAsync(request);
                    if (response.IsSuccessStatusCode)
                    {
                        MarkSessionWorking();
                        return true;
                    }
                    // The May 2026 market redesign may retire this probe; a logged-in profile redirect
                    // (/my/ → /profiles/{id} or /id/{name}, never /login) proves the cookies still work.
                    if (await ProfileRedirectProvesLogin(cookieString))
                    {
                        MarkSessionWorking();
                        return true;
                    }

                    if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
                    {
                        parent.parent.ServiceLogError("Steam mylistings check rate-limited, waiting 30 seconds...");
                        await Task.Delay(30000);
                        continue;
                    }

                    if ((int)response.StatusCode >= 500)
                    {
                        // Steam's own trouble says nothing about the login: no renewal, and nothing for Klives to approve.
                        MarkSessionDown($"Steam isn't answering (HTTP {(int)response.StatusCode}); the bot keeps trying", needsApproval: false);
                        if (attempt == 0) continue;
                        return false;
                    }

                    // Never interactive: a rejected saved login is recorded, and only RequestInteractiveLoginAsync asks Klives.
                    // One renewed within the hour is not renewed again: that would sign in to Steam on every check for nothing.
                    if (reLogin && attempt == 0 && DateTime.UtcNow - lastRenewedUtc > TimeSpan.FromHours(1))
                    {
                        if (!await EnsureSteamAuthAsync(forceRefresh: true)) return false;
                        continue;
                    }

                    // The login itself was accepted a moment ago, so another approval would end up here again.
                    MarkSessionDown($"Steam accepts the login but not the bot's web session (HTTP {(int)response.StatusCode}); the bot keeps trying", needsApproval: false);
                    return false;
                }
                catch (Exception ex)
                {
                    parent.parent.ServiceLogError(ex, $"Error checking Steam community cookie string: {ex.Message}");
                    MarkSessionDown("Steam isn't answering; the bot keeps trying", needsApproval: false);
                    if (attempt == 0) continue;
                    return false;
                }
            }

            return false;
        }
    }
}
