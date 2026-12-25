using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniUpdater;
using System.Net;

namespace Omnipotent.Klives_Management.General_Analytics
{
    /// <summary>
    /// How many commits the running build is behind master on GitHub. It only compares: nothing is pulled or
    /// deployed. GitHub is asked when somebody reads the statistics and the last answer is old, so a server
    /// nobody is looking at asks nothing, and no reader waits for the answer.
    /// </summary>
    public sealed class MasterComparison
    {
        /// <summary>Replaced whole after every check. The counts are null until GitHub has answered once.</summary>
        public sealed record Result
        {
            public string Branch { get; init; } = OmniUpdater.Branch;
            /// <summary>Commits on the branch that the running build does not have.</summary>
            public int? Behind { get; init; }
            /// <summary>Commits in the running build that are not on the branch.</summary>
            public int? Ahead { get; init; }
            /// <summary>False when GitHub does not know the running commit: it was built from one never pushed.</summary>
            public bool CommitOnGitHub { get; init; } = true;
            /// <summary>The commits between the two, as a page on GitHub.</summary>
            public string? Url { get; init; }
            /// <summary>When GitHub last answered, which is when the counts were true.</summary>
            public DateTime? CheckedUtc { get; init; }
            /// <summary>Why the latest check got no answer; null when it did.</summary>
            public string? Error { get; init; }
        }

        // At most 30 an hour. GitHub allows 60 per address without a token, and other callers here share them.
        internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);

        private readonly string commit;
        private readonly HttpClient http;
        private long nextCheckTicks;

        /// <summary>Null until the first check has finished, and for a build that does not know its commit.</summary>
        public Result? Latest { get; private set; }

        public MasterComparison(string runningCommit, HttpMessageHandler? handler = null)
        {
            commit = runningCommit;
            http = new HttpClient(handler ?? new SocketsHttpHandler()) { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Omnipotent/1.0");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        }

        /// <summary>Starts a check when the last one is old. The task is the check, for whoever wants to wait for it.</summary>
        public Task RefreshIfOld(DateTime nowUtc)
        {
            long due = Interlocked.Read(ref nextCheckTicks);
            if (commit.Length == 0 || nowUtc.Ticks < due) return Task.CompletedTask;
            // Many read the statistics at once; one of them asks.
            if (Interlocked.CompareExchange(ref nextCheckTicks, (nowUtc + MaxAge).Ticks, due) != due) return Task.CompletedTask;
            return CheckAsync(nowUtc);
        }

        private async Task CheckAsync(DateTime nowUtc)
        {
            try
            {
                // The counts are on every page of the answer, but the changed files (hundreds of KB) only on the first.
                using var response = await http.GetAsync(
                    $"https://api.github.com/repos/{OmniUpdater.GitHubOwner}/{OmniUpdater.GitHubRepo}/compare/{commit}...{OmniUpdater.Branch}?per_page=1&page=2").ConfigureAwait(false);
                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

                if (OmniUpdater.RateLimitWait(response.StatusCode, response.Headers, body, nowUtc) is TimeSpan wait)
                {
                    DateTime retry = nowUtc + (wait > MaxAge ? wait : MaxAge);
                    Interlocked.Exchange(ref nextCheckTicks, retry.Ticks);
                    Fail($"GitHub's request limit is used up; next check at {retry:HH:mm} UTC");
                    return;
                }
                if (Read(response.StatusCode, body, commit, nowUtc) is Result result) Latest = result;
                else Fail($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}");
            }
            catch (Exception ex)
            {
                Fail(ex.Message);
            }
        }

        /// <summary>The last counts stay, with the time they are from.</summary>
        private void Fail(string error) => Latest = (Latest ?? new Result()) with { Error = error };

        /// <summary>Null when the answer says nothing about the two commits.</summary>
        internal static Result? Read(HttpStatusCode status, string body, string commit, DateTime nowUtc)
        {
            if (status == HttpStatusCode.NotFound) return new Result { CommitOnGitHub = false, CheckedUtc = nowUtc };
            if (status != HttpStatusCode.OK) return null;
            JObject answer = JObject.Parse(body);
            // GitHub counts from the running commit: what master is ahead by is what this build is behind by.
            return new Result
            {
                Behind = (int?)answer["ahead_by"] ?? throw new InvalidDataException("GitHub's answer holds no commit count."),
                Ahead = (int?)answer["behind_by"] ?? 0,
                Url = $"https://github.com/{OmniUpdater.GitHubOwner}/{OmniUpdater.GitHubRepo}/compare/{commit}...{OmniUpdater.Branch}",
                CheckedUtc = nowUtc,
            };
        }
    }
}
