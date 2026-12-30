using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>http_request, with the Steward's own keys, and the files a reply to Klives carries.</summary>
    public partial class StewardCommanderTools
    {
        /// <summary>A write, or an upload of files, may take a service longer than reading a page does.</summary>
        private static readonly TimeSpan HttpWriteBudget = TimeSpan.FromSeconds(60), HttpUploadBudget = TimeSpan.FromMinutes(5);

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
                ResolveAccounts = accounts == null ? null : text => accounts.ResolveAccountPlaceholders(text, "steward:" + steward.StewardID),
                FindAccounts = service => accounts?.List(service) ?? new List<Omnipotent.Services.AccountRegistry.RegisteredAccount>(),
                FindFile = FileOnDisk,
            });
            if (request.Refusal != null) return FailedResult(request.Refusal);
            if (request.Writes && WritesNeedOwnKey && !request.CarriesKey)
                return FailedResult("API_KEY: nothing was sent, because none of the tokens in this call names a stored key. account_list and vault_list show the names there are; "
                    + StewardDesktopInteractionPolicy.ApiHowTo);

            string what = $"{request.Shape}" + (actingAgentID == "commander" ? "" : $" by {actingAgentID}");
            Func<bool?, string?>? settle = null;
            if (request is { Writes: true, CostUsd: > 0 } && HoldMoney != null)
            {
                (string? tooMuch, settle) = HoldMoney(request.CostUsd, uri.Host, what);
                if (tooMuch != null) return FailedResult(tooMuch);
            }
            foreach (var (use, _) in request.KeysSent) KeySent?.Invoke(use, uri.Host);

            (string Text, string? Note) Read(int status, System.Net.Http.Headers.HttpResponseHeaders? headers, string text)
            {
                bool? happened = status is 0 or >= 500 ? null : status is >= 200 and < 300;
                var notes = new List<string>();
                if (request.Keep(a, text, (name, value) => vault.Save(steward.StewardID, name, value)) is { } kept) notes.Add(kept);
                if (headers?.Location is { } location)
                    notes.Add($"It redirects to {location}." + (request.CarriesKey ? " A request with a key does not follow redirects." : ""));
                if (headers?.RetryAfter is { } wait)
                    notes.Add($"The service asks to wait until {(DateTimeOffset.UtcNow + (wait.Delta ?? (wait.Date - DateTimeOffset.UtcNow) ?? TimeSpan.Zero)):yyyy-MM-dd HH:mm:ss} UTC before the next call.");
                if (settle != null)
                {
                    if (settle(happened) is { } money) notes.Add(money);
                    settle = null;
                }
                if (request.Writes && happened == null)
                    notes.Add("Whether this was carried out is not known. Read the current state from the API before you send it again.");
                if (request is { Writes: true, CarriesKey: true } && happened != false
                    && (request.CostUsd > 0 || request.CouldSpend || StewardApiRequest.FirstToday(steward.StewardID, request.Shape, DateTime.UtcNow)))
                    StewardExternalActions.Record(eventLog, steward.StewardID, wakeID, actingAgentID, "system",
                        request.CostUsd > 0 ? "purchase_made" : "other", uri.Host,
                        $"API call {request.Shape}" + (request.CostUsd > 0 ? $" for ${request.CostUsd:0.00}" : request.CouldSpend ? ", said to cost nothing" : " (first of the day of its kind)"),
                        status == 0 ? "no answer in time, outcome unknown" : $"HTTP {status}");
                return (request.WithoutKeys(text), notes.Count == 0 ? null : request.WithoutKeys(string.Join("\n", notes)));
            }

            try
            {
                return await SendBoundedAsync(request.CarriesKey ? keyedHttp : publicHttp, request.Message,
                    request.HasFiles ? HttpUploadBudget : request.Writes ? HttpWriteBudget : HttpRequestBudget, ct,
                    text => FitAsync("http_request", text, ct), Read);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (FindPrivateTargetRefusal(ex) is { } refused) { settle?.Invoke(false); settle = null; return FailedResult(refused.Message); }
            catch (Exception ex)
            {
                // Without a connection nothing was sent; a connection that broke later may have carried it out.
                bool neverSent = ex is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError };
                string? money = settle?.Invoke(neverSent ? false : null);
                settle = null;
                return FailedResult(request.WithoutKeys($"HTTP request failed: {ex.Message}")
                    + (request.Writes && !neverSent ? " Whether it was carried out is not known. Read the current state from the API before you send it again." : "")
                    + (money == null ? "" : "\n" + money));
            }
            finally { settle?.Invoke(null); } // the wake was stopped while it was on its way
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

        private (List<(string Shown, string OnDisk)> Files, string? Error) FilesToSend(JToken? files)
        {
            var found = new List<(string, string)>();
            var paths = files is JArray list ? list.Select(x => x.ToString()) : files?.Type == JTokenType.String ? new[] { files.Value<string>()! } : Enumerable.Empty<string>();
            foreach (string path in paths.Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).Take(10))
            {
                var (onDisk, error) = FileOnDisk(path);
                if (onDisk == null) return (new(), error);
                found.Add((StewardWorkspaceLocator.ContainerPath(Path.GetRelativePath(VolumeRoot(), onDisk).Replace('\\', '/')), onDisk));
            }
            return (found, null);
        }

        /// <summary>What to tell the agent about the files of its reply; empty when there were none.</summary>
        private async Task<string> SendFilesAsync(List<(string Shown, string OnDisk)> files)
        {
            if (files.Count == 0) return "";
            if (SendFilesToKlivesAsync == null) return "Discord is not connected, so no file was attached; he can open them under Files on the website. ";
            IReadOnlyList<string?> problems;
            try { problems = await SendFilesToKlivesAsync(files); }
            catch (Exception ex) { return $"The files could not be attached on Discord ({ex.Message}); he can open them under Files on the website. "; }
            var attached = files.Where((_, i) => i < problems.Count && problems[i] == null).Select(x => x.Shown).ToList();
            var not = files.Select((x, i) => (x.Shown, Why: i < problems.Count ? problems[i] : "not sent")).Where(x => x.Why != null).Select(x => $"{x.Shown} ({x.Why})").ToList();
            return (attached.Count == 0 ? "" : $"Attached on Discord: {string.Join(", ", attached)}. ")
                + (not.Count == 0 ? "" : $"Not attached: {string.Join(", ", not)}; he can open them under Files on the website. ");
        }
    }
}
