using DSharpPlus.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveBot_Discord;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;

namespace Omnipotent.Services.OmniUpdater
{
    /// <summary>
    /// Watches the master branch of the Omnipotent GitHub repository and
    /// triggers <see cref="ExistentialBotUtilities.UpdateBot"/> when a new
    /// commit is detected. Sends a Discord notification before updating.
    /// A commit is deployed only when it builds on what this server already had; anything else is
    /// announced and held.
    /// </summary>
    public class OmniUpdater : OmniService
    {
        internal const string GitHubOwner = "Klivess";
        internal const string GitHubRepo = "Omnipotent";
        internal const string Branch = "master";
        private const string PollIntervalSettingName = "OmniUpdaterPollIntervalSeconds";
        private const int DefaultPollIntervalSeconds = 15;
        private const int MinimumPollIntervalSeconds = 5;
        private const int MaximumPollIntervalSeconds = 3600;
        // GitHub allows 60 requests an hour per address without a token, 304 answers included, and
        // other callers on this address share them.
        internal const int MinimumAnonymousPollIntervalSeconds = 90;
        private const string TokenSettingName = "OmniUpdaterGitHubToken";
        private const string RequireSignedSettingName = "OmniUpdaterRequireSignedCommits";
        /// <summary>Set for the update script only: the exact commit to check out.</summary>
        internal const string DeployShaVariable = "OMNIPOTENT_DEPLOY_SHA";

        private string stateFilePath = string.Empty;
        private string lastSeenSha = string.Empty;
        private string? heldSha;
        private string? lastEtag;
        private string? lastFetchError;
        private string? gitHubToken;
        private string? rejectedToken;
        private DateTime retryNotBeforeUtc;
        private bool anonymousIntervalLogged;
        private DateTime? lastNewCommitUtc;

        /// <summary>What the updater last saw on GitHub. Replaced whole after every poll.</summary>
        public sealed class UpdaterStatus
        {
            public string Branch = string.Empty;
            public string LastSeenSha = string.Empty;
            public DateTime? LastCheckUtc;
            public bool LastCheckOk;
            public string? LastError;
            public int PollIntervalSeconds;
            /// <summary>False off the server: a new commit is announced but nothing is deployed.</summary>
            public bool AutoDeploy;
            /// <summary>When this process last saw the branch move (it deploys straight after).</summary>
            public DateTime? LastNewCommitUtc;
        }

        /// <summary>Null until the first poll of this process has finished.</summary>
        public static UpdaterStatus? LatestStatus { get; private set; }

        private static readonly HttpClient httpClient = CreateHttpClient();

        public OmniUpdater()
        {
            name = "OmniUpdater";
            threadAnteriority = ThreadAnteriority.Low;
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Omnipotent-OmniUpdater/1.0");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
            client.Timeout = TimeSpan.FromSeconds(30);
            return client;
        }

        protected override async void ServiceMain()
        {
            try
            {
                Directory.CreateDirectory(OmniPaths.GetPath(OmniPaths.GlobalPaths.OmniUpdaterDirectory));
                // Inherited when the update script that started this process did not clear it.
                Environment.SetEnvironmentVariable(DeployShaVariable, null);
                stateFilePath = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.OmniUpdaterDirectory), "lastSeenCommit.json");

                await LoadState();

                while (!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        lastFetchError = null;
                        await LoadGitHubToken();
                        await CheckForUpdate();
                    }
                    catch (Exception ex)
                    {
                        lastFetchError = ex.Message;
                        await ServiceLogError(ex, "OmniUpdater poll iteration failed");
                    }

                    TimeSpan pollInterval = await GetPollInterval();
                    LatestStatus = new UpdaterStatus
                    {
                        Branch = Branch,
                        LastSeenSha = heldSha ?? lastSeenSha,
                        LastCheckUtc = DateTime.UtcNow,
                        LastCheckOk = lastFetchError == null,
                        LastError = lastFetchError,
                        PollIntervalSeconds = (int)pollInterval.TotalSeconds,
                        AutoDeploy = OmniPaths.CheckIfOnServer(),
                        LastNewCommitUtc = lastNewCommitUtc,
                    };
                    TimeSpan rateLimitWait = retryNotBeforeUtc - DateTime.UtcNow;
                    try { await Task.Delay(rateLimitWait > pollInterval ? rateLimitWait : pollInterval, cancellationToken.Token); }
                    catch (OperationCanceledException) { break; }
                }
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "OmniUpdater service crashed");
            }
        }

        private async Task LoadGitHubToken()
        {
            string? token;
            try { token = (await GetStringOmniSetting(TokenSettingName, "", sensitive: true))?.Trim(); }
            catch (Exception ex)
            {
                await ServiceLogError(ex, $"Failed to load {TokenSettingName}", false);
                return;
            }
            // A token GitHub refused is left out until it is replaced, so an expired one does not stop the checks.
            gitHubToken = string.IsNullOrEmpty(token) || token == rejectedToken ? null : token;
        }

        internal static int EffectivePollSeconds(int configuredSeconds, bool hasToken) =>
            Math.Clamp(configuredSeconds, hasToken ? MinimumPollIntervalSeconds : MinimumAnonymousPollIntervalSeconds, MaximumPollIntervalSeconds);

        private async Task<TimeSpan> GetPollInterval()
        {
            bool hasToken = gitHubToken != null;
            try
            {
                int configuredSeconds = await GetIntOmniSetting(PollIntervalSettingName, DefaultPollIntervalSeconds);
                int clampedSeconds = Math.Clamp(configuredSeconds, MinimumPollIntervalSeconds, MaximumPollIntervalSeconds);
                if (configuredSeconds != clampedSeconds)
                {
                    await ServiceLogError($"{PollIntervalSettingName}={configuredSeconds} is outside the allowed range ({MinimumPollIntervalSeconds}-{MaximumPollIntervalSeconds}); using {clampedSeconds} seconds.", false);
                }

                int effectiveSeconds = EffectivePollSeconds(clampedSeconds, hasToken);
                if (effectiveSeconds != clampedSeconds && !anonymousIntervalLogged)
                {
                    anonymousIntervalLogged = true;
                    await ServiceLog($"Checking GitHub every {effectiveSeconds} s instead of {clampedSeconds} s: without {TokenSettingName} GitHub allows only 60 requests an hour.");
                }

                return TimeSpan.FromSeconds(effectiveSeconds);
            }
            catch (Exception ex)
            {
                int fallbackSeconds = EffectivePollSeconds(DefaultPollIntervalSeconds, hasToken);
                await ServiceLogError(ex, $"Failed to load {PollIntervalSettingName}; using {fallbackSeconds} seconds.", false);
                return TimeSpan.FromSeconds(fallbackSeconds);
            }
        }

        private async Task CheckForUpdate()
        {
            var (latest, etag) = await FetchLatestCommit();
            if (latest == null) return; // 304 Not Modified or transient failure - nothing to do.

            string newSha = latest.Sha;
            string runningSha = BuildIdentity.Current.Commit;

            // Nothing recorded yet (first run), already handled, or already the running build
            // (updated by hand): remember it without deploying.
            if (string.IsNullOrEmpty(lastSeenSha) || newSha == lastSeenSha || newSha == runningSha)
            {
                bool changed = newSha != lastSeenSha || heldSha != null;
                lastSeenSha = newSha;
                heldSha = null;
                lastEtag = etag;
                if (changed) await SaveState();
                return;
            }
            if (newSha == heldSha)
            {
                lastEtag = etag;
                return;
            }

            string shortSha = newSha[..Math.Min(7, newSha.Length)];
            string commitMessage = latest.Message ?? "(no message)";
            string commitAuthor = latest.Author ?? "unknown";
            string commitUrl = latest.HtmlUrl ?? $"https://github.com/{GitHubOwner}/{GitHubRepo}/commit/{newSha}";

            bool? buildsOnOurs = await DescendsFrom(lastSeenSha, newSha);
            if (buildsOnOurs == false && !string.IsNullOrEmpty(runningSha) && runningSha != lastSeenSha)
                buildsOnOurs = await DescendsFrom(runningSha, newSha);
            // Not known yet. The ETag is not kept either, or the next check would answer "not modified".
            if (buildsOnOurs == null) return;

            string? holdReason = null;
            if (buildsOnOurs == false)
                holdReason = $"it does not build on the commit this server last had, so the history of {Branch} was rewritten";
            else if (await GetBoolOmniSetting(RequireSignedSettingName, false) && !IsSignedBy(latest, GitHubOwner))
                holdReason = $"{RequireSignedSettingName} is on and the commit has no verified signature from {GitHubOwner}";

            lastEtag = etag;
            await ServiceLog($"New master commit detected: {shortSha} by {commitAuthor}");

            if (holdReason != null)
            {
                heldSha = newSha;
                await SaveState();
                await ServiceLogError($"Commit {shortSha} was not deployed: {holdReason}.");
                await NotifyKlives(shortSha, commitMessage, commitAuthor, commitUrl, holdReason);
                return;
            }

            // Persist the new SHA before triggering an update so a restart loop can't re-trigger.
            lastSeenSha = newSha;
            heldSha = null;
            lastNewCommitUtc = DateTime.UtcNow;
            await SaveState();

            await NotifyKlives(shortSha, commitMessage, commitAuthor, commitUrl);

            if (OmniPaths.CheckIfOnServer())
            {
                await ServiceLog("Triggering UpdateBot to pull and restart with the new commit.");
                // The script takes exactly the commit announced above, not whatever was pushed since.
                Environment.SetEnvironmentVariable(DeployShaVariable, newSha);
                try { ExistentialBotUtilities.UpdateBot(); }
                finally { Environment.SetEnvironmentVariable(DeployShaVariable, null); }
            }
            else
            {
                await ServiceLog("Not running on server (env 'server' != 'server'), skipping auto-update.");
            }
        }

        private async Task NotifyKlives(string shortSha, string commitMessage, string commitAuthor, string commitUrl, string? holdReason = null)
        {
            try
            {
                string firstLine = (commitMessage ?? string.Empty).Split('\n').FirstOrDefault()?.Trim() ?? string.Empty;
                if (firstLine.Length > 256) firstLine = firstLine[..256] + "...";

                string body = $"**Commit:** [`{shortSha}`]({commitUrl})\n**Author:** {commitAuthor}\n**Message:** {firstLine}\n\n" +
                              (holdReason != null
                                  ? $"Not deployed: {holdReason}. If this is your own commit, update the server by hand once; commits after it then deploy by themselves."
                                  : OmniPaths.CheckIfOnServer()
                                  ? "Pulling and restarting now..."
                                  : "Detected on a non-server build, will not auto-update.");

                var embed = KliveBotDiscord.MakeSimpleEmbed(
                    holdReason != null ? "OmniUpdater: New master commit held back" : "OmniUpdater: New master commit detected",
                    body,
                    holdReason != null ? DiscordColor.Red : DiscordColor.Green);

                await ExecuteServiceMethod<KliveBotDiscord>("SendMessageToKlives", embed);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Failed to notify Klives about pending update");
            }
        }

        /// <param name="SignedBy">GitHub login the commit's verified signature belongs to; null when unsigned.</param>
        internal sealed record GitHubCommit(string Sha, string? Message, string? Author, string? HtmlUrl, string? SignedBy);

        internal static GitHubCommit ParseCommit(string json)
        {
            JObject parsed = JObject.Parse(json);
            string sha = (string?)parsed["sha"] ?? string.Empty;
            // The SHA goes into request paths and to the update script, so it must be exactly a commit hash.
            if (sha.Length is not (40 or 64) || !sha.All(Uri.IsHexDigit))
                throw new InvalidDataException("GitHub's answer holds no valid commit SHA.");

            bool verified = (bool?)parsed["commit"]?["verification"]?["verified"] ?? false;
            string? committer = (parsed["committer"] as JObject)?.Value<string>("login");
            return new GitHubCommit(sha.ToLowerInvariant(), (string?)parsed["commit"]?["message"],
                (string?)parsed["commit"]?["author"]?["name"], (string?)parsed["html_url"], verified ? committer : null);
        }

        internal static bool IsSignedBy(GitHubCommit commit, string login) =>
            string.Equals(commit.SignedBy, login, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// How long GitHub wants us to stay away, or null when the answer is not a rate-limit refusal.
        /// </summary>
        internal static TimeSpan? RateLimitWait(HttpStatusCode status, HttpResponseHeaders headers, string body, DateTime nowUtc)
        {
            string? remaining = headers.TryGetValues("X-RateLimit-Remaining", out var left) ? left.FirstOrDefault() : null;
            bool limited = status == HttpStatusCode.TooManyRequests
                || (status == HttpStatusCode.Forbidden && (headers.RetryAfter != null || remaining == "0"
                    || body.Contains("rate limit", StringComparison.OrdinalIgnoreCase)));
            if (!limited) return null;

            double seconds = 60;
            if (headers.RetryAfter?.Delta is TimeSpan delta) seconds = delta.TotalSeconds;
            else if (headers.RetryAfter?.Date is DateTimeOffset date) seconds = (date.UtcDateTime - nowUtc).TotalSeconds;
            else if (remaining == "0" && headers.TryGetValues("X-RateLimit-Reset", out var reset)
                && long.TryParse(reset.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out long epoch))
                seconds = epoch + 5.0 - new DateTimeOffset(nowUtc).ToUnixTimeSeconds();

            // The window is an hour long; anything outside these bounds is a wrong clock or a bad header.
            return TimeSpan.FromSeconds(Math.Clamp(seconds, 5, 3900));
        }

        /// <summary>One GitHub API call. Refusals are logged and kept in <see cref="lastFetchError"/>.</summary>
        private async Task<(HttpStatusCode Status, string Body, string? Etag)> CallGitHub(string path, string? etag = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{GitHubOwner}/{GitHubRepo}/{path}");
            if (!string.IsNullOrEmpty(etag)) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
            string? token = gitHubToken;
            if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await httpClient.SendAsync(request, cancellationToken.Token);
            HttpStatusCode status = response.StatusCode;
            string body = await response.Content.ReadAsStringAsync(cancellationToken.Token);
            if (response.IsSuccessStatusCode || status == HttpStatusCode.NotModified)
                return (status, body, response.Headers.ETag?.ToString());

            lastFetchError = $"GitHub answered {(int)status} {response.ReasonPhrase}";
            if (RateLimitWait(status, response.Headers, body, DateTime.UtcNow) is TimeSpan wait)
            {
                retryNotBeforeUtc = DateTime.UtcNow + wait;
                lastFetchError = $"GitHub's request limit is used up; next check at {retryNotBeforeUtc:HH:mm} UTC";
                await ServiceLogError(lastFetchError, false);
            }
            else if (status == HttpStatusCode.Unauthorized && token != null)
            {
                rejectedToken = token;
                gitHubToken = null;
                await ServiceLogError($"GitHub refused {TokenSettingName}; checking without it until it is replaced.");
            }
            else
            {
                await ServiceLogError($"GitHub API returned {(int)status} {response.ReasonPhrase} for {path}: {body}");
            }
            return (status, body, null);
        }

        private async Task<(GitHubCommit? Commit, string? Etag)> FetchLatestCommit()
        {
            var (status, body, etag) = await CallGitHub($"commits/{Branch}", lastEtag);
            return status == HttpStatusCode.OK ? (ParseCommit(body), etag) : (null, null);
        }

        /// <summary>Whether <paramref name="sha"/> adds to <paramref name="baseSha"/>; null when GitHub did not answer.</summary>
        private async Task<bool?> DescendsFrom(string baseSha, string sha)
        {
            var (status, body, _) = await CallGitHub($"compare/{baseSha}...{sha}?per_page=1");
            return ReadComparison(status, body);
        }

        internal static bool? ReadComparison(HttpStatusCode status, string body) => status switch
        {
            // "behind" and "diverged" mean commits this server had are gone from the branch.
            HttpStatusCode.OK => (string?)JObject.Parse(body)["status"] == "ahead",
            // GitHub no longer has the base commit, or the two share no history.
            HttpStatusCode.NotFound => false,
            _ => null,
        };

        private async Task LoadState()
        {
            try
            {
                if (!File.Exists(stateFilePath)) return;
                string raw = await GetDataHandler().ReadDataFromFile(stateFilePath);
                if (string.IsNullOrWhiteSpace(raw)) return;
                var state = JsonConvert.DeserializeObject<UpdaterState>(raw);
                if (state != null)
                {
                    lastSeenSha = state.LastSeenSha ?? string.Empty;
                    lastEtag = state.LastEtag;
                    heldSha = state.HeldSha;
                }
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Failed to load OmniUpdater state, starting fresh");
                lastSeenSha = string.Empty;
                lastEtag = null;
            }
        }

        private async Task SaveState()
        {
            try
            {
                var state = new UpdaterState { LastSeenSha = lastSeenSha, LastEtag = lastEtag, HeldSha = heldSha };
                string json = JsonConvert.SerializeObject(state, Formatting.Indented);
                await GetDataHandler().WriteToFile(stateFilePath, json);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Failed to persist OmniUpdater state");
            }
        }

        private class UpdaterState
        {
            public string? LastSeenSha { get; set; }
            public string? LastEtag { get; set; }
            /// <summary>A commit that was announced but refused, so it is not announced again.</summary>
            public string? HeldSha { get; set; }
        }
    }
}
