using Newtonsoft.Json.Linq;
using SteamKit2;
using SteamKit2.Authentication;
using System.Text;

namespace Omnipotent.Services.CS2ArbitrageBot.Steam
{
    internal enum SteamRenewalOutcome
    {
        Renewed,
        /// <summary>Steam answered and said no: the saved login is revoked or expired, and only a new approval helps.</summary>
        Refused,
        /// <summary>Steam could not be asked (no connection, busy, timed out): says nothing about the saved login.</summary>
        Unreachable,
    }

    internal sealed record SteamRenewalResult(SteamRenewalOutcome Outcome, string? AccessToken = null, string? RefreshToken = null, string? Detail = null);

    /// <summary>What to do about the Steam login right now.</summary>
    internal enum SteamAuthStep { UseCurrent, Renew, WaitForSteam, NeedsApproval }

    /// <summary>
    /// Keeps an approved Steam login alive without asking Klives again.
    /// <para>
    /// An approval gives a refresh token (months) and an access token (about a day); the refresh token is what gets the
    /// next access token. Since 30 April 2025 Steam answers AccessDenied to that request for a SteamClient login unless
    /// the connection it comes over is signed in. The bot only ever connected, so every renewal was refused, a perfectly
    /// good login was reported as rejected, and each approval lasted only as long as its first access token.
    /// </para>
    /// </summary>
    internal static class SteamLoginRenewal
    {
        /// <summary>How long after a failed attempt to reach Steam the next background one waits.</summary>
        internal static readonly TimeSpan UnreachableRetry = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(20);

        /// <summary>
        /// Steam allows one session per login id, account and address, and the default id is made from the machine's
        /// address: without its own, the bot would sign out a Steam client running on the same machine.
        /// </summary>
        private const uint BotLoginId = 0x4F4D4E49;

        /// <summary>When a Steam token was issued and when it ends (null where it can't be read).</summary>
        internal static (DateTime? IssuedUtc, DateTime? ExpiresUtc) TokenTimes(string? jwt)
        {
            try
            {
                string[] parts = (jwt ?? "").Split('.');
                if (parts.Length < 2) return (null, null);
                string payload = parts[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
                var json = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
                return (At(json["iat"]), At(json["exp"]));
            }
            catch
            {
                return (null, null);
            }

            static DateTime? At(JToken? seconds) =>
                seconds != null && long.TryParse(seconds.ToString(), out long s) && s > 0 ? DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime : null;
        }

        /// <summary>Whether the token has not run out (one whose end can't be read counts as usable: Steam decides).</summary>
        internal static bool IsUsable(string? token, DateTime nowUtc) =>
            !string.IsNullOrWhiteSpace(token) && (TokenTimes(token).ExpiresUtc is not DateTime ends || ends > nowUtc.AddMinutes(1));

        /// <summary>
        /// Whether the access token is in the last third of its life. Renewing that early leaves room for another try
        /// (<see cref="SteamAPIProfileWrapper.RejectedTokenRetry"/>) before it runs out, so one odd answer costs nothing.
        /// </summary>
        internal static bool RenewalDue(string? accessToken, DateTime nowUtc)
        {
            var (issued, ends) = TokenTimes(accessToken);
            if (ends is not DateTime end) return false;
            TimeSpan margin = issued is DateTime start && start < end ? (end - start) / 3 : TimeSpan.FromHours(1);
            return end - nowUtc < margin;
        }

        /// <summary>
        /// The next step for a background check. <paramref name="notAccepted"/> is set when Steam just treated the
        /// current access token as signed out, so it can't be kept whatever its end date says.
        /// </summary>
        internal static SteamAuthStep NextStep(string? accessToken, string? refreshToken, bool notAccepted, bool refusedRecently, DateTime lastUnreachableUtc, DateTime nowUtc)
        {
            if (string.IsNullOrWhiteSpace(refreshToken)) return SteamAuthStep.NeedsApproval;
            bool usable = !notAccepted && IsUsable(accessToken, nowUtc);
            if (usable && !RenewalDue(accessToken, nowUtc)) return SteamAuthStep.UseCurrent;
            if (refusedRecently || !IsUsable(refreshToken, nowUtc)) return usable ? SteamAuthStep.UseCurrent : SteamAuthStep.NeedsApproval;
            if (nowUtc - lastUnreachableUtc < UnreachableRetry && lastUnreachableUtc <= nowUtc) return usable ? SteamAuthStep.UseCurrent : SteamAuthStep.WaitForSteam;
            return SteamAuthStep.Renew;
        }

        /// <summary>Whether an answer means the saved login itself is no good. Anything else (busy, rate limited, no connection) is Steam's trouble, not the login's.</summary>
        internal static bool IsRefusal(EResult result) => result is EResult.AccessDenied or EResult.InvalidPassword or EResult.IllegalPassword
            or EResult.Expired or EResult.Revoked or EResult.InvalidSignature or EResult.AccountNotFound or EResult.AccountDisabled
            or EResult.AccountLockedDown or EResult.AccountLogonDenied or EResult.Suspended or EResult.Banned;

        /// <summary>Signs in to Steam with the refresh token and gets a new access token (and, when Steam gives one, a new refresh token: the old one is then dead).</summary>
        internal static async Task<SteamRenewalResult> RenewAsync(string accountName, ulong steamId64, string refreshToken)
        {
            SteamClient client = new();
            try
            {
                CallbackManager callbacks = new(client);
                TaskCompletionSource<bool> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource<EResult> signedIn = new(TaskCreationOptions.RunContinuationsAsynchronously);
                using var onConnected = callbacks.Subscribe<SteamClient.ConnectedCallback>(_ => connected.TrySetResult(true));
                using var onDisconnected = callbacks.Subscribe<SteamClient.DisconnectedCallback>(_ =>
                {
                    connected.TrySetResult(false);
                    signedIn.TrySetResult(EResult.NoConnection);
                });
                using var onLoggedOn = callbacks.Subscribe<SteamUser.LoggedOnCallback>(answer => signedIn.TrySetResult(answer.Result));

                client.Connect();
                if (!await PumpUntilAsync(callbacks, connected.Task)) return Unreachable("Steam closed the connection");

                client.GetHandler<SteamUser>()!.LogOn(new SteamUser.LogOnDetails
                {
                    Username = accountName,
                    AccessToken = refreshToken, // Steam signs in with the refresh token here, whatever the field is called
                    ShouldRememberPassword = true,
                    LoginID = BotLoginId,
                });
                EResult answer = await PumpUntilAsync(callbacks, signedIn.Task);
                if (answer != EResult.OK)
                    return IsRefusal(answer) ? new(SteamRenewalOutcome.Refused, Detail: $"sign-in: {answer}") : Unreachable($"sign-in: {answer}");

                var tokens = await client.Authentication.GenerateAccessTokenForAppAsync(new SteamID(steamId64), refreshToken, allowRenewal: true);
                if (string.IsNullOrWhiteSpace(tokens.AccessToken)) return Unreachable("Steam returned no access token");
                return new(SteamRenewalOutcome.Renewed, tokens.AccessToken, string.IsNullOrWhiteSpace(tokens.RefreshToken) ? null : tokens.RefreshToken);
            }
            catch (AuthenticationException ex)
            {
                return IsRefusal(ex.Result) ? new(SteamRenewalOutcome.Refused, Detail: $"renewal: {ex.Result}") : Unreachable($"renewal: {ex.Result}");
            }
            catch (OperationCanceledException)
            {
                return Unreachable("Steam did not answer in time");
            }
            catch (Exception ex)
            {
                return Unreachable($"{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                client.Disconnect();
            }

            static SteamRenewalResult Unreachable(string detail) => new(SteamRenewalOutcome.Unreachable, Detail: detail);
        }

        private static async Task<T> PumpUntilAsync<T>(CallbackManager callbacks, Task<T> done)
        {
            using CancellationTokenSource timeout = new(StepTimeout);
            while (!done.IsCompleted) await callbacks.RunWaitCallbackAsync(timeout.Token);
            return await done;
        }
    }
}
