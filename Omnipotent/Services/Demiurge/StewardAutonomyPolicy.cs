using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Klives' hard limits for one Steward — the "never" and "ask first" columns of what an agent may do
    /// on its own. The escalation bar in the prompt covers judgement calls; these are switches enforced at
    /// tool dispatch, so they hold even when a model talks itself past the prompt:
    ///   • blocked sites: navigation, fetches and HTTP calls to them are refused outright;
    ///   • ask-first sites: the first use opens an approval card, and an approval lasts a day;
    ///   • host shell/scripts, outbound email and new account registration can each be switched off.
    /// Defaults change nothing, so existing Stewards behave exactly as before until Klives sets a limit.
    /// </summary>
    public static class StewardAutonomyPolicy
    {
        /// <summary>Tools that run code on Omnipotent's own host rather than in the agent's container.</summary>
        public static readonly IReadOnlySet<string> HostShellTools =
            new HashSet<string>(StringComparer.Ordinal) { "run_powershell", "run_bash", "execute_csharp", "run_script" };

        /// <summary>Tools whose `url` argument takes an agent to a website.</summary>
        private static readonly IReadOnlySet<string> UrlTools =
            new HashSet<string>(StringComparer.Ordinal) { "computer_navigate", "computer_open_browser", "web_fetch", "http_request" };

        public static readonly TimeSpan AskFirstApprovalLifetime = TimeSpan.FromHours(24);

        // Steward|domain → approval expiry. In memory on purpose: a restart asks again, which is the safe
        // direction for a limit Klives set.
        private static readonly ConcurrentDictionary<string, DateTime> Approved = new(StringComparer.OrdinalIgnoreCase);

        internal static void ResetForTests() => Approved.Clear();

        /// <summary>
        /// The refusal to return instead of running the tool, or null when the call is within limits.
        /// <paramref name="askFirstDomain"/> is set when the call targets an ask-first site that Klives
        /// has not approved recently; the caller opens the approval card.
        /// </summary>
        public static string? FindViolation(string stewardID, StewardSettings settings, string toolName, string? argsJson,
            out string? askFirstDomain)
        {
            askFirstDomain = null;
            if (!settings.AllowHostShell && (HostShellTools.Contains(toolName) || IsScriptHook(toolName, argsJson)))
                return "AUTONOMY_POLICY: Klives has switched off host shell and script tools for this Steward. " +
                       "Do the work inside your own desktop (computer_terminal runs any shell there) or with the Steward file tools.";
            if (!settings.AllowOutboundEmail && toolName == "klivemail_send")
                return "AUTONOMY_POLICY: Klives has switched off outbound email for this Steward. Draft the message into /project " +
                       "and tell him it is ready (reply_to_klives); do not try another way to send it.";
            if (!settings.AllowAccountCreation && toolName == "account_register")
                return "AUTONOMY_POLICY: Klives has switched off creating new accounts for this Steward. Use an account already in " +
                       "the registry (account op:list), or ask him through request_user_approval.";

            // A page script can navigate (location.href=…, window.open) to any site, however the target is
            // spelled, so on a Steward with blocked sites the page-script escape hatches are refused outright.
            if (settings.BlockedDomains.Count > 0 && IsPageScript(toolName, argsJson))
                return $"AUTONOMY_POLICY: this Steward has a blocked-sites list ({string.Join(", ", settings.BlockedDomains)}), so " +
                       $"page scripts through {toolName} are refused: a script could load one of those sites. Use the structured " +
                       "browser operations (computer_navigate, computer_browser_action click/fill/…) instead.";

            string? url = UrlTools.Contains(toolName) || IsDownload(toolName, argsJson) ? UrlOf(argsJson)
                : toolName == "computer_cdp" ? CdpNavigationUrlOf(argsJson)
                : null;
            // javascript:, data:, blob: … run a script in the page, and a URL whose host cannot be read
            // cannot be checked against the list.
            if (settings.BlockedDomains.Count > 0 && toolName == "computer_cdp" && !IsPlainWebUrl(url))
                return $"AUTONOMY_POLICY: this Steward has a blocked-sites list ({string.Join(", ", settings.BlockedDomains)}), so " +
                       "computer_cdp may only open a normal http:// or https:// address (or about:blank): any other kind of URL " +
                       "could load one of those sites. Navigate to the page's own address with computer_navigate instead.";
            string? host = StewardSitePlaybookStore.NormalizeDomain(url);
            if (host == null) return null;
            string? blocked = Match(host, settings.BlockedDomains);
            if (blocked != null)
                return $"AUTONOMY_POLICY: {blocked} is on this Steward's blocked-sites list, so {toolName} to {host} was refused. " +
                       "Choose another route to the goal; do not reach the site another way.";
            string? askFirst = Match(host, settings.AskFirstDomains);
            if (askFirst != null && !IsApproved(stewardID, askFirst)) askFirstDomain = askFirst;
            return null;
        }

        public static void RecordApproval(string stewardID, string domain) =>
            Approved[stewardID + "|" + domain] = DateTime.UtcNow + AskFirstApprovalLifetime;

        public static bool IsApproved(string stewardID, string domain) =>
            Approved.TryGetValue(stewardID + "|" + domain, out var until) && DateTime.UtcNow < until;

        /// <summary>The policy as the agent should read it at the top of a wake, or "" when nothing is limited.</summary>
        public static string Describe(StewardSettings settings)
        {
            var lines = new List<string>();
            if (settings.BlockedDomains.Count > 0)
                lines.Add("Never use these sites (refused at dispatch): " + string.Join(", ", settings.BlockedDomains) +
                    ". Page scripts (computer_cdp evaluate, browser op=script) are refused while this list is set.");
            if (settings.AskFirstDomains.Count > 0)
                lines.Add("Ask first (your first use opens an approval card for Klives; approval lasts 24h): " + string.Join(", ", settings.AskFirstDomains) + ".");
            if (!settings.AllowHostShell) lines.Add("Host shell/script tools are OFF, script stimulus hooks included — work inside your own desktop instead.");
            if (!settings.AllowOutboundEmail) lines.Add("Outbound email is OFF — draft messages for Klives instead of sending them.");
            if (!settings.AllowAccountCreation) lines.Add("Creating new accounts is OFF — reuse registered accounts or ask Klives.");
            return string.Join("\n", lines);
        }

        /// <summary>Normalised, de-duplicated domain list from an array or a comma/newline separated string.</summary>
        public static List<string> ParseDomains(JToken? value)
        {
            IEnumerable<string?> raw = value switch
            {
                JArray array => array.Values<string?>(),
                null => Array.Empty<string?>(),
                _ => (value.Type == JTokenType.String ? value.Value<string>() ?? "" : value.ToString())
                    .Split(new[] { '\r', '\n', ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries),
            };
            return raw.Select(StewardSitePlaybookStore.NormalizeDomain).Where(d => d != null).Select(d => d!)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();
        }

        private static string? Match(string host, IEnumerable<string> domains) =>
            domains.FirstOrDefault(d => string.Equals(host, d, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// A script stimulus hook compiles its C# body and runs it inside Omnipotent on every poll, so it is
        /// host code exactly like execute_csharp.
        /// </summary>
        internal static bool IsScriptHook(string toolName, string? argsJson)
        {
            if (toolName != "create_stimulus_hook") return false;
            if (string.IsNullOrWhiteSpace(argsJson)) return false;
            try
            {
                return string.Equals(((string?)JObject.Parse(argsJson)["sourceKind"] ?? "").Trim(), "script",
                    StringComparison.OrdinalIgnoreCase);
            }
            // Unparseable arguments cannot be told apart from a script hook; refuse rather than guess.
            catch { return true; }
        }

        private static readonly IReadOnlySet<string> PageScriptCdpMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Runtime.evaluate", "Runtime.callFunctionOn", "Runtime.compileScript", "Runtime.runScript",
            "Page.addScriptToEvaluateOnNewDocument", "Page.setDocumentContent", "Debugger.setScriptSource", "Debugger.evaluateOnCallFrame",
        };

        /// <summary>Tool calls that run JavaScript in the agent's live browser page.</summary>
        private static bool IsPageScript(string toolName, string? argsJson)
        {
            if (toolName is not ("computer_cdp" or "computer_browser_action")) return false;
            JObject args;
            try { args = JObject.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson); }
            catch { return true; }
            if (toolName == "computer_browser_action")
                return string.Equals(((string?)args["op"] ?? "").Trim(), "script", StringComparison.OrdinalIgnoreCase);
            string action = ((string?)args["action"] ?? "").Trim();
            if (string.Equals(action, "evaluate", StringComparison.OrdinalIgnoreCase)) return true;
            return string.Equals(action, "send", StringComparison.OrdinalIgnoreCase)
                && PageScriptCdpMethods.Contains(((string?)args["method"] ?? "").Trim());
        }

        /// <summary>browser op=download with an address opens it, as a navigation does.</summary>
        private static bool IsDownload(string toolName, string? argsJson)
        {
            if (toolName != "computer_browser_action" || string.IsNullOrWhiteSpace(argsJson)) return false;
            try { return string.Equals(((string?)JObject.Parse(argsJson)["op"] ?? "").Trim(), "download", StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        private static string? UrlOf(string? argsJson)
        {
            if (string.IsNullOrWhiteSpace(argsJson)) return null;
            try { return (string?)JObject.Parse(argsJson)["url"]; }
            catch { return null; }
        }

        /// <summary>
        /// The page a raw CDP call would open — Page.navigate or Target.createTarget through
        /// computer_cdp's "send" — so the escape hatch cannot step around a blocked site. Params may
        /// arrive as an object or as a JSON string (the adapter accepts both).
        /// </summary>
        private static string? CdpNavigationUrlOf(string? argsJson)
        {
            if (string.IsNullOrWhiteSpace(argsJson)) return null;
            try
            {
                var args = JObject.Parse(argsJson);
                string method = ((string?)args["method"] ?? "").Trim();
                if (!string.Equals(method, "Page.navigate", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(method, "Target.createTarget", StringComparison.OrdinalIgnoreCase))
                    return null;
                JToken? parameters = args["params"];
                if (parameters?.Type == JTokenType.String) parameters = JToken.Parse((string?)parameters ?? "{}");
                // Read it as Chromium does: tabs and newlines inside a URL and control characters or spaces
                // around it are dropped, so "java\tscript:" is javascript:.
                return Regex.Replace(Regex.Replace((string?)parameters?["url"] ?? "", @"[\t\r\n]", ""), @"^[\x00-\x20]+|[\x00-\x20]+$", "");
            }
            catch { return null; }
        }

        /// <summary>
        /// True for a URL that opens the page it names: http(s) with a readable host, about:blank, or no
        /// scheme at all (Chromium refuses that itself, or it is a bare host the domain check reads).
        /// </summary>
        private static bool IsPlainWebUrl(string? url)
        {
            if (string.IsNullOrEmpty(url) || url.Equals("about:blank", StringComparison.OrdinalIgnoreCase)) return true;
            if (!Regex.IsMatch(url, @"^[a-z][a-z0-9+.\-]*:", RegexOptions.IgnoreCase)) return true;
            return Regex.IsMatch(url, @"^https?://", RegexOptions.IgnoreCase)
                && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0;
        }
    }
}
