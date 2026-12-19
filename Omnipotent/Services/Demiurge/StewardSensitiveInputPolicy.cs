using System.Text.Json;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.AccountRegistry;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Code-side classification of the two desktop inputs that can cost Klives money or a login,
    /// whatever the model decides to call them: a stored secret typed into a page, and a click or
    /// key that commits a purchase. Prompt advice and the voluntary confirm tools stay as they are;
    /// this only decides when Demiurge must ask Klives before the input is sent.
    /// Pure functions, so the rules are testable without a desktop.
    /// </summary>
    internal static class StewardSensitiveInputPolicy
    {
        /// <summary>A placeholder that resolves to a secret. ServiceKey is the account's site for
        /// {account:…} tokens and null for Steward vault tokens, which are bound to no site.</summary>
        internal sealed record SecretUse(string Token, string? ServiceKey);

        private static readonly Regex AccountToken = new(@"\{account:([^{}]+)\}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex VaultToken = new(@"\{([A-Za-z0-9_\-\.]+)\}", RegexOptions.Compiled);

        /// <summary>The text arguments a computer tool types after resolving placeholders in them.</summary>
        internal static IEnumerable<string> TypedTexts(string toolName, JObject args)
        {
            switch (toolName)
            {
                case "computer_type":
                    yield return (string?)args["text"] ?? "";
                    break;
                case "computer_cdp":
                    if (string.Equals((string?)args["action"], "type", StringComparison.OrdinalIgnoreCase))
                        yield return (string?)args["text"] ?? "";
                    break;
                case "computer_browser_action":
                    string op = ((string?)args["op"] ?? "").Trim().ToLowerInvariant();
                    if (op is not ("fill" or "type" or "select")) break;
                    yield return (string?)args["value"] ?? "";
                    if (args["values"] is JArray values)
                        foreach (var value in values)
                            if (value.Type == JTokenType.String) yield return (string?)value ?? "";
                    break;
            }
        }

        internal static List<SecretUse> FindSecretUses(string toolName, JObject args, Func<string, bool> isVaultSecret)
        {
            var found = new List<SecretUse>();
            foreach (string text in TypedTexts(toolName, args))
                found.AddRange(FindSecretUses(text, isVaultSecret));
            return found.DistinctBy(x => x.Token, StringComparer.Ordinal).ToList();
        }

        /// <summary>Every secret placeholder in one piece of text that is about to be typed.</summary>
        internal static List<SecretUse> FindSecretUses(string? text, Func<string, bool> isVaultSecret)
        {
            var found = new List<SecretUse>();
            if (string.IsNullOrEmpty(text) || !text.Contains('{')) return found;
            foreach (Match m in AccountToken.Matches(text))
            {
                string service = m.Groups[1].Value.Split('/', StringSplitOptions.TrimEntries)[0];
                found.Add(new SecretUse(m.Value, AccountRegistryStore.NormalizeService(service)));
            }
            foreach (Match m in VaultToken.Matches(text))
                if (isVaultSecret(m.Groups[1].Value)) found.Add(new SecretUse(m.Value, null));
            return found.DistinctBy(x => x.Token, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Whether a stored login may be typed on this host without asking: the host is the
        /// account's own domain or a subdomain of it. A bare service name ("paypal") names no site,
        /// so it never matches by itself — lookalikes such as paypal.example.net share the word.
        /// </summary>
        internal static bool AccountMatchesHost(string? serviceKey, string? host)
        {
            if (string.IsNullOrWhiteSpace(serviceKey) || string.IsNullOrWhiteSpace(host)) return false;
            string service = serviceKey.Trim().TrimEnd('.').ToLowerInvariant();
            string h = host.Trim().TrimEnd('.').ToLowerInvariant();
            if (!service.Contains('.') || service.StartsWith('.')) return false;
            return h == service || h.EndsWith("." + service, StringComparison.Ordinal);
        }

        internal static string? HostOf(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                ? uri.Host.ToLowerInvariant()
                : null;

        /// <summary>The active tab's URL from the desktop daemon's /browser/state, or null when it is not known.</summary>
        internal static string? ActiveTabUrl(string? browserStateJson)
        {
            if (string.IsNullOrWhiteSpace(browserStateJson)) return null;
            try
            {
                using var document = JsonDocument.Parse(browserStateJson);
                var root = document.RootElement;
                string? activeID = root.TryGetProperty("activeTabId", out var active) && active.ValueKind == JsonValueKind.String
                    ? active.GetString() : null;
                if (!root.TryGetProperty("tabs", out var tabs) || tabs.ValueKind != JsonValueKind.Array) return null;
                var pages = new List<(string ID, string Url)>();
                foreach (var tab in tabs.EnumerateArray())
                {
                    string Str(string name) => tab.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    string url = Str("url");
                    if (url.Length == 0 || url.StartsWith("chrome-extension://", StringComparison.Ordinal)) continue;
                    pages.Add((Str("id"), url));
                }
                if (activeID != null)
                    foreach (var page in pages)
                        if (page.ID == activeID) return page.Url;
                return pages.Count == 1 ? pages[0].Url : null;
            }
            catch (JsonException) { return null; }
        }

        // ── purchases ──

        private static readonly HashSet<string> CheckoutPathSegments = new(StringComparer.Ordinal)
        {
            "payment", "payments", "pay", "billing", "purchase", "placeorder", "place-order", "place_order",
            "buy", "order-review", "review-order", "confirm-order", "donate", "sendmoney", "send-money",
        };

        private static readonly string[] CheckoutHostPrefixes = { "checkout.", "pay.", "payment.", "payments.", "billing.", "buy." };

        /// <summary>A page whose clicks can commit a payment: a checkout, payment or billing page.</summary>
        internal static bool IsCheckoutUrl(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return false;
            string host = uri.Host.ToLowerInvariant();
            if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
            if (CheckoutHostPrefixes.Any(p => host.StartsWith(p, StringComparison.Ordinal))) return true;
            foreach (string raw in uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                string segment = Uri.UnescapeDataString(raw).ToLowerInvariant();
                if (segment.StartsWith("checkout", StringComparison.Ordinal) || CheckoutPathSegments.Contains(segment))
                    return true;
            }
            return false;
        }

        private static readonly Regex PurchaseWords = new(
            @"\b(place\s+(your\s+)?order|buy\s+(it\s+)?now|pay\s+now|pay\s+with|pay\s*[$£€]|pay\s+\d|make\s+(a\s+)?payment|"
            + @"complete\s+(your\s+)?(purchase|order|payment|booking)|confirm\s+(and\s+pay|purchase|order|payment|booking)|"
            + @"submit\s+(your\s+)?(order|payment)|authori[sz]e\s+payment|purchase|start\s+(my\s+|your\s+)?(paid\s+)?subscription|"
            + @"subscribe\s+now|donate|book\s+now|reserve\s+now|add\s+funds|top\s+up|send\s+money|place\s+bid|bid\s+now)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex OnlyPay = new(@"^\s*pay\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Whether a control's label reads like the button that spends money.</summary>
        internal static bool IsPurchaseText(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string normalized = Regex.Replace(text, @"[-_]+", " ");
            return PurchaseWords.IsMatch(normalized) || OnlyPay.IsMatch(normalized);
        }

        /// <summary>The purchase-like label a click names directly (by text, name or selector), or null.</summary>
        internal static string? PurchaseTarget(string toolName, JObject args)
        {
            IEnumerable<string?> labels = toolName switch
            {
                "computer_click_text" => new[] { (string?)args["text"] },
                "computer_browser_action" when IsClickOp((string?)args["op"]) => TargetLabels(args),
                "computer_cdp" when string.Equals((string?)args["action"], "click", StringComparison.OrdinalIgnoreCase) => TargetLabels(args),
                _ => Array.Empty<string?>(),
            };
            return labels.FirstOrDefault(IsPurchaseText);
        }

        private static IEnumerable<string?> TargetLabels(JObject args) => new[]
        {
            (string?)args["name"], (string?)args["text"], (string?)args["label"], (string?)args["testId"], (string?)args["css"],
        };

        private static bool IsClickOp(string? op) =>
            (op ?? "").Trim().ToLowerInvariant() is "click" or "press" or "check" or "submit";

        /// <summary>
        /// Input that can commit a form on the page in front of it: a click, Enter or Space, a page
        /// script, or a dialog answer. Typing, scrolling, hovering and reading do not.
        /// </summary>
        internal static bool IsCommitInput(string toolName, JObject args)
        {
            switch (toolName)
            {
                case "computer_click":
                case "computer_click_text":
                case "computer_mouse_up":
                    return true;
                case "computer_key":
                    string key = ((string?)args["key"] ?? "") + " " + string.Join(" ", (args["keys"] as JArray)?.Select(k => (string?)k) ?? Array.Empty<string?>());
                    return Regex.IsMatch(key, @"\b(return|enter|kp_enter|space)\b", RegexOptions.IgnoreCase);
                case "computer_browser_action":
                    string op = ((string?)args["op"] ?? "").Trim().ToLowerInvariant();
                    return IsClickOp(op) || op == "script";
                case "computer_cdp":
                    string action = ((string?)args["action"] ?? "").Trim().ToLowerInvariant();
                    if (action is "click" or "key" or "evaluate" or "dialog") return true;
                    if (action != "send") return false;
                    string method = (string?)args["method"] ?? "";
                    return method.StartsWith("Input.", StringComparison.Ordinal)
                        || method.StartsWith("Runtime.", StringComparison.Ordinal)
                        || method.StartsWith("DOM.", StringComparison.Ordinal);
                default:
                    return false;
            }
        }
    }
}
