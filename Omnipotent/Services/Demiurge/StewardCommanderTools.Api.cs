using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>http_request, with the Steward's own keys, and the files a reply to Klives carries.</summary>
    public partial class StewardCommanderTools
    {
        /// <summary>A write, or an upload of files, may take a service longer than reading a page does.</summary>
        private static readonly TimeSpan HttpWriteBudget = TimeSpan.FromSeconds(60), HttpUploadBudget = TimeSpan.FromMinutes(5);

        /// <summary>Stands in for the internet in tests.</summary>
        internal HttpClient? Http { get; set; }

        private async Task<CommanderToolResult> HttpRequestAsync(JObject a, CancellationToken ct)
        {
            string method = (((string?)a["method"]) is { Length: > 0 } stated ? stated : "GET").Trim().ToUpperInvariant();
            if (!Uri.TryCreate((string?)a["url"] ?? "", UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
                return FailedResult("Provide an absolute http(s) 'url'.");
            if (PrivateTargetRefusal(uri) is { } privateTarget) return FailedResult(privateTarget);

            var accounts = Accounts;
            using var request = StewardApiRequest.Prepare(a, uri, method, new StewardApiRequest.Keys
            {
                IsVaultSecret = name => vault.Exists(steward.StewardID, name),
                ResolveVault = text => vault.ResolveSecrets(steward.StewardID, text),
                SecretSite = name => vault.SiteOf(steward.StewardID, name),
                ResolveAccounts = accounts == null ? null : text => accounts.ResolveAccountPlaceholders(text, "steward:" + steward.StewardID),
                FindAccounts = service => accounts?.List(service) ?? new List<Omnipotent.Services.AccountRegistry.RegisteredAccount>(),
                FindFile = FileOnDisk,
            });
            if (request.Refusal != null) return FailedResult(request.Refusal);
            if (request.Writes && WritesNeedOwnKey && !request.CarriesKey)
                return FailedResult("API_KEY: nothing was sent, because none of the tokens in this call names a stored key. account_list and vault_list show the names there are; "
                    + StewardDesktopInteractionPolicy.ApiHowTo);
            ct.ThrowIfCancellationRequested();

            Func<bool?, string?>? settle = null;
            if (request.CostUsd > 0 && HoldMoney != null)
            {
                (string? tooMuch, settle) = HoldMoney(request.CostUsd, uri.Host, request.Order, request.Shape + (actingAgentID == "commander" ? "" : $" by {actingAgentID}"));
                if (tooMuch != null) return FailedResult(tooMuch);
            }

            // What became of it, written down once: the budget first, then the list of deeds. Neither may undo the other or the
            // answer, which the agent gets whatever happens here.
            bool written = false;
            List<string> Finish(bool? happened, string outcome)
            {
                var notes = new List<string>();
                if (written) return notes;
                written = true;
                try { if (settle?.Invoke(happened) is { } money) notes.Add(money); }
                catch (Exception ex) { notes.Add($"MONEY: whether the ${request.CostUsd:0.00} reached the money budget is not sure ({ex.Message}). Look at the budget, and record it with record_money_spend if it is missing."); }
                bool deed = request is { Writes: true, CarriesKey: true } || request.CostUsd > 0;
                try
                {
                    if (deed && happened != false && (request.CostUsd > 0 || request.CouldSpend || StewardApiRequest.FirstToday(steward.StewardID, request.Shape, DateTime.UtcNow)))
                        StewardExternalActions.Record(eventLog, steward.StewardID, wakeID, actingAgentID, "system",
                            request.CostUsd > 0 ? "purchase_made" : "other", uri.Host,
                            $"API call {request.Shape}" + (request.CostUsd > 0 ? $" for ${request.CostUsd:0.00}" : request.CouldSpend ? ", said to cost nothing" : " (first of the day of its kind)"),
                            outcome);
                }
                catch (Exception ex) { notes.Add($"This call is missing from the Steward's list of what it did ({ex.Message})."); }
                return notes;
            }
            const string Unknown = "Whether this was carried out is not known. Read the current state from the API before you send it again.";

            (string Text, string? Note) Read(int status, System.Net.Http.Headers.HttpResponseHeaders? headers, string text)
            {
                // 307 and 308 ask for the same call at another address. Any other redirect often follows what was carried out.
                bool? happened = status switch { >= 200 and < 300 => true, 307 or 308 => false, 0 or (>= 300 and < 400) or >= 500 => null, _ => false };
                var notes = new List<string>();
                try
                {
                    (string? kept, text) = request.Keep(a, text, (name, value, site) => Durably(() => vault.Save(steward.StewardID, name, value, site)));
                    if (kept != null) notes.Add(kept);
                }
                catch (Exception ex)
                {
                    notes.Add($"Nothing was kept ({ex.Message}), and the answer is not shown, since it may hold tokens.");
                    text = "";
                }
                if (headers?.Location is { } location && Uri.TryCreate(request.Message.RequestUri!, location, out var target) && target.Scheme is "http" or "https")
                {
                    // The service chose these words, so they stand with its other words.
                    text = "Location: " + (target.AbsoluteUri.Length <= 1000 ? target.AbsoluteUri : target.AbsoluteUri[..1000] + "…") + (text.Length == 0 ? "" : "\n\n" + text);
                    if (status is >= 300 and < 400)
                        notes.Add("It points to another address, which is shown with the answer." + (request.CarriesKey ? " A request with a key does not follow by itself." : ""));
                }
                if (headers?.RetryAfter is { } wait)
                    notes.Add($"The service asks to wait until {(DateTimeOffset.UtcNow + (wait.Delta ?? (wait.Date - DateTimeOffset.UtcNow) ?? TimeSpan.Zero)):yyyy-MM-dd HH:mm:ss} UTC before the next call.");
                notes.AddRange(Finish(happened, status == 0 ? "no answer in time, outcome unknown" : $"HTTP {status}" + (happened == null ? ", outcome unknown" : "")));
                if (request.Writes && happened == null) notes.Add(Unknown);
                else if (request.Writes && status is 307 or 308) notes.Add("Nothing was carried out: the service wants the same call at that address.");
                return (request.WithoutKeys(text), notes.Count == 0 ? null : request.WithoutKeys(string.Join("\n", notes)));
            }

            try
            {
                // Before anything leaves: which site the key belongs to from now on, and the log's line about where it goes.
                foreach (var (use, _) in request.KeysSent)
                {
                    if (use.ServiceKey == null && vault.Bind(steward.StewardID, use.Token.Trim('{', '}'), StewardApiRequest.SiteFor(uri.Host)) is { } home
                        && !StewardApiRequest.SameService(home, uri.Host)) throw new ArgumentException(StewardApiRequest.OtherSite(use.Token, home, uri.Host));
                    KeySent?.Invoke(use, uri.Host);
                }
            }
            catch (Exception ex)
            {
                Finish(false, "");
                return FailedResult(ex is ArgumentException ? ex.Message : $"Nothing was sent: {ex.Message}");
            }

            try
            {
                return await SendBoundedAsync(Http ?? (request.CarriesKey ? keyedHttp : publicHttp), request.Message,
                    request.HasFiles ? HttpUploadBudget : request.Writes || request.CostUsd > 0 ? HttpWriteBudget : HttpRequestBudget, ct,
                    text => FitAsync("http_request", text, ct), Read);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (FindPrivateTargetRefusal(ex) is { } refused) { Finish(false, ""); return FailedResult(refused.Message); }
            catch (Exception ex)
            {
                // Without a connection nothing was sent; a connection that broke later may have carried it out.
                bool neverSent = ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError };
                var notes = Finish(neverSent ? false : null, "the connection broke before an answer, outcome unknown");
                if (request.Writes && !neverSent) notes.Add(Unknown);
                return FailedResult(request.WithoutKeys(string.Join("\n", notes.Prepend($"HTTP request failed: {ex.Message}"))));
            }
            finally { Finish(null, "the wake was stopped while it was on its way, outcome unknown"); }
        }

        /// <summary>A few tries, for a renewed token that is not stored now is lost.</summary>
        private static void Durably(Action save)
        {
            for (int attempt = 1; ; attempt++)
            {
                try { save(); return; }
                catch (Exception ex) when (attempt < 3 && ex is IOException or UnauthorizedAccessException or InvalidOperationException) { Thread.Sleep(200 * attempt); }
            }
        }

        /// <summary>The file on this machine behind a path under /project, or why it may not be read. Browser profiles are off
        /// limits, and so is anything reached through a link, which could lead there or out of the volume.</summary>
        private (string? Path, string? Error) FileOnDisk(string path)
        {
            var (physical, error) = ResolveVolumePath(path);
            if (error != null || physical == null) return (null, error);
            string root = VolumeRoot();
            if (IsBrowserProfilePath(Path.GetRelativePath(root, physical))) return (null, BrowserProfileRefusal);
            if (!File.Exists(physical)) return (null, $"There is no file at {path}.");
            return PassesThroughLink(root, physical) ? (null, $"{path} is reached through a link. Name the real file instead.") : (physical, null);
        }

        private const int MostFilesInAReply = 10;

        /// <summary>The files of a reply, those beyond the most one takes, and why nothing can be sent at all.</summary>
        internal (List<(string Shown, string OnDisk)> Files, List<string> TooMany, string? Error) FilesToSend(JToken? files)
        {
            var found = new List<(string, string)>();
            var paths = files is JArray list ? list.Select(x => x.ToString()) : files?.Type == JTokenType.String ? new[] { files.Value<string>()! } : Enumerable.Empty<string>();
            var wanted = paths.Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).ToList();
            foreach (string path in wanted.Take(MostFilesInAReply))
            {
                var (onDisk, error) = FileOnDisk(path);
                if (onDisk == null) return (new(), new(), error);
                found.Add((StewardWorkspaceLocator.ContainerPath(Path.GetRelativePath(VolumeRoot(), onDisk).Replace('\\', '/')), onDisk));
            }
            return (found, wanted.Skip(MostFilesInAReply).ToList(), null);
        }

        /// <summary>What to tell the agent about the files of its reply; empty when there were none.</summary>
        private async Task<string> SendFilesAsync(List<(string Shown, string OnDisk)> files, List<string> tooMany)
        {
            if (files.Count == 0) return "";
            string rest = tooMany.Count == 0 ? "" : $"Not sent: {string.Join(", ", tooMany)}, because one reply takes {MostFilesInAReply} files; send the rest with another. ";
            if (SendFilesToKlivesAsync == null) return "Discord is not connected, so no file was attached; he can open them under Files on the website. " + rest;
            IReadOnlyList<string?> problems;
            try { problems = await SendFilesToKlivesAsync(files); }
            catch (Exception ex) { return $"The files could not be attached on Discord ({ex.Message}); he can open them under Files on the website. " + rest; }
            var attached = files.Where((_, i) => i < problems.Count && problems[i] == null).Select(x => x.Shown).ToList();
            var not = files.Select((x, i) => (x.Shown, Why: i < problems.Count ? problems[i] : "not sent")).Where(x => x.Why != null).Select(x => $"{x.Shown} ({x.Why})").ToList();
            return (attached.Count == 0 ? "" : $"Attached on Discord: {string.Join(", ", attached)}. ")
                + (not.Count == 0 ? "" : $"Not attached: {string.Join(", ", not)}; he can open them under Files on the website. ") + rest;
        }
    }
}
