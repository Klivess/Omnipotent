using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.AccountRegistry;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Code-side reading of the two desktop inputs that can cost Klives a login or money, whatever the
    /// model decides to call them: a stored login typed into a page, and a click, key or script that
    /// commits a purchase. Nothing here ever asks Klives: a login aimed at the wrong site is refused with
    /// what to do instead (<see cref="StewardSecretResolver"/>; which site is right is <see cref="LoginSitePolicy"/>), and a purchase is charged to the
    /// Steward's money budget, stopping only when the budget is reached (<see cref="StewardPurchaseLedger"/>).
    /// Pure functions, so the rules are testable without a desktop.
    /// </summary>
    internal static class StewardSensitiveInputPolicy
    {
        // ── stored secrets ──

        /// <summary>A placeholder that resolves to a secret. ServiceKey is the account's service for
        /// {account:…} tokens and null for Steward vault tokens, which are bound to no site.</summary>
        internal sealed record SecretUse(string Token, string? ServiceKey, string? Username = null);

        private static readonly Regex AccountToken = new(@"\{account:([^{}]+)\}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex VaultToken = new(@"\{([A-Za-z0-9_\-\.]+)\}", RegexOptions.Compiled);

        /// <summary>Whether this call types its text into a page. Other calls resolve secrets too —
        /// op=solve_challenge reads solver API keys, which go to the solver and never to the page.</summary>
        internal static bool TypesIntoPage(string toolName, JObject args) => toolName switch
        {
            "computer_type" => true,
            "computer_cdp" => Lower(args["action"]) == "type",
            "computer_browser_action" => Lower(args["op"]) is "fill" or "type" or "select" or "fill_form",
            _ => false,
        };

        /// <summary>Every secret placeholder in one piece of text that is about to be typed.</summary>
        internal static List<SecretUse> FindSecretUses(string? text, Func<string, bool> isVaultSecret)
        {
            var found = new List<SecretUse>();
            if (string.IsNullOrEmpty(text) || !text.Contains('{')) return found;
            foreach (Match m in AccountToken.Matches(text))
            {
                string[] parts = m.Groups[1].Value.Split('/', StringSplitOptions.TrimEntries);
                found.Add(new SecretUse(m.Value, AccountRegistryStore.NormalizeService(parts[0]),
                    parts.Length == 3 ? parts[1] : null));
            }
            foreach (Match m in VaultToken.Matches(text))
                if (isVaultSecret(m.Groups[1].Value)) found.Add(new SecretUse(m.Value, null));
            return found.DistinctBy(x => x.Token, StringComparer.Ordinal).ToList();
        }

        internal static string? HostOf(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                ? uri.Host.ToLowerInvariant()
                : null;

        /// <summary>Hosts that take payments for many unrelated shops, so two orders can meet there.</summary>
        private static readonly string[] PaymentProviders =
        {
            "paypal.com", "paypal.me", "venmo.com", "stripe.com", "adyen.com", "klarna.com", "checkout.com", "squareup.com", "square.link",
            "braintreegateway.com", "braintree-api.com", "worldpay.com", "opayo.eu", "sagepay.com", "authorize.net", "cybersource.com",
            "mollie.com", "2checkout.com", "paddle.com", "lemonsqueezy.com", "fastspring.com", "razorpay.com", "payu.com", "gocardless.com",
            "trustly.com", "afterpay.com", "clearpay.co.uk", "affirm.com", "sezzle.com", "skrill.com", "cash.app", "bitpay.com",
            "commerce.coinbase.com", "shop.app", "pay.google.com", "payments.google.com", "pay.amazon.com", "payments.amazon.com",
        };

        internal static bool IsPaymentProvider(string? host) =>
            PaymentProviders.Any(p => host == p || host?.EndsWith("." + p, StringComparison.Ordinal) == true);

        /// <summary>Where payment providers run their test modes. Exact names: a provider can give a shop
        /// a name like "sandbox.provider.com" of its own.</summary>
        private static readonly string[] ProviderTestHosts =
        {
            "sandbox.paypal.com", "sandbox-checkout.paddle.com", "sandbox-buy.paddle.com", "sandbox-vendors.paddle.com", "sandbox-pay.paddle.io",
            "sandbox.squareup.com", "squareupsandbox.com", "sandbox.square.link", "sandbox.braintreegateway.com", "sandbox.braintree-api.com",
            "checkoutshopper-test.adyen.com", "test.adyen.com", "ca-test.adyen.com", "playground.klarna.com", "sandbox.checkout.com",
            "sandbox.gocardless.com", "pay-sandbox.gocardless.com", "manage-sandbox.gocardless.com", "secure-test.worldpay.com", "try.access.worldpay.com",
            "sandbox.opayo.eu", "test.sagepay.com", "test.authorize.net", "sandbox.authorize.net", "testsecureacceptance.cybersource.com",
            "sandbox.2checkout.com", "secure.snd.payu.com", "test.payu.in", "sandbox.trustly.com", "test.trustly.com", "sandbox.afterpay.com",
            "portal.sandbox.afterpay.com", "sandbox.affirm.com", "sandbox.sezzle.com", "sandbox.venmo.com", "test.bitpay.com", "sandbox.cash.app",
            "test.onfastspring.com",
        };

        /// <summary>
        /// A page whose shop takes no real money: one on this machine or a private network (the Steward's own site
        /// under development), or a payment provider's test mode. Judged by the address alone, which a shop cannot
        /// fake; a page that merely says "test" is a real one.
        /// </summary>
        internal static bool IsTestShop(string? url)
        {
            if (IsTestPayment(url)) return true;
            if (HostOf(url) is not { } host) return false;
            host = host.Trim('[', ']', '.');
            if (IPAddress.TryParse(host, out var address))
            {
                if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
                if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;
                byte[] b = address.GetAddressBytes();
                return b.Length == 4
                    ? b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254
                    : (b[0] & 0xFE) == 0xFC || address.IsIPv6LinkLocal;
            }
            // A name without a dot is another container, or a machine on the local network.
            return !host.Contains('.') || new[] { ".localhost", ".local", ".test", ".internal" }.Any(end => host.EndsWith(end, StringComparison.Ordinal));
        }

        /// <summary>A payment page in a provider's test mode, by its address.</summary>
        internal static bool IsTestPayment(string? url)
        {
            if (HostOf(url) is not { } host) return false;
            if (ProviderTestHosts.Any(p => host == p || host.EndsWith("." + p, StringComparison.Ordinal))) return true;
            return (host == "stripe.com" || host.EndsWith(".stripe.com", StringComparison.Ordinal))
                && new Uri(url!).AbsolutePath.Split('/').Any(part => part == "test" || part.StartsWith("test_", StringComparison.Ordinal) || part.StartsWith("cs_test_", StringComparison.Ordinal));
        }

        // ── which page a call acts on ──

        internal sealed record BrowserTab(string ID, string Url, bool Active);

        /// <summary>The open tabs in the browser helper's own order, from its mode=tabs answer; null when unreadable.</summary>
        internal static List<BrowserTab>? ParseTabs(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
                return document.RootElement.EnumerateArray().Select(tab => new BrowserTab(Str(tab, "id") ?? "", Str(tab, "url") ?? "",
                    tab.ValueKind == JsonValueKind.Object && tab.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True)).ToList();
            }
            catch (JsonException) { return null; }
        }

        /// <summary>
        /// The tab a computer tool call will act on, resolved the way the browser helper does it: a
        /// control ref names its own tab, then an explicit tabIndex, then the tab in front. Null when it
        /// cannot be told; callers must not assume the front tab instead.
        /// <paramref name="args"/> must carry the expanded ref, not the short alias.
        /// </summary>
        internal static BrowserTab? ActedTab(string toolName, JObject args, IReadOnlyList<BrowserTab>? tabs)
        {
            if (tabs == null || tabs.Count == 0) return null;
            if (toolName is "computer_browser_action" or "computer_click_browser_control" or "computer_cdp" or "computer_navigate")
            {
                if (toolName == "computer_cdp")
                {
                    string target = ((string?)args["target"] ?? "").Trim();
                    if (target is not ("" or "page")) return tabs.FirstOrDefault(t => t.ID == target);
                }
                else if (toolName == "computer_browser_action" && Lower(args["op"]) == "fill_form")
                {
                    // The refs are in the fields, and one that names no tab, or two that disagree, tell nothing.
                    var ids = (args["fields"] as JArray ?? new JArray()).OfType<JObject>()
                        .Select(field => field["ref"]?.Type == JTokenType.String ? (string?)field["ref"] : null)
                        .Where(fieldRef => !string.IsNullOrEmpty(fieldRef)).Select(fieldRef => TabOfRef(fieldRef!)).Distinct().ToList();
                    if (ids.Count > 0) return ids.Count > 1 || ids[0] == null ? null : tabs.FirstOrDefault(t => t.ID == ids[0]);
                }
                else if (toolName != "computer_navigate" && (string?)args["ref"] is { Length: > 0 } reference)
                {
                    string? id = TabOfRef(reference);
                    return id == null ? null : tabs.FirstOrDefault(t => t.ID == id);
                }
                int? index = args["tabIndex"] switch
                {
                    null or { Type: JTokenType.Null } => null,
                    { Type: JTokenType.Integer } number => (int)Math.Clamp((long)number, -1, 200),
                    { Type: JTokenType.String } text when int.TryParse((string?)text, out int parsed) => Math.Clamp(parsed, -1, 200),
                    // Not a number the adapter reads, so it acts on its fallback. Do not guess which.
                    _ => int.MaxValue,
                };
                if (index >= 0) return index < tabs.Count ? tabs[index.Value] : null;
            }
            return tabs.FirstOrDefault(t => t.Active) ?? (tabs.Count == 1 ? tabs[0] : null);
        }

        private const string RefPrefix = "kref1_";

        /// <summary>The tab ID inside a browser control ref (base64url JSON written by the helper).</summary>
        internal static string? TabOfRef(string reference) =>
            DecodeRef(reference)?["tab"] is JValue { Type: JTokenType.String } tab && (string?)tab is { Length: > 0 } id ? id : null;

        internal static JObject? DecodeRef(string reference)
        {
            if (!reference.StartsWith(RefPrefix, StringComparison.Ordinal)) return null;
            try
            {
                string body = reference[RefPrefix.Length..].Replace('-', '+').Replace('_', '/');
                body += new string('=', (4 - body.Length % 4) % 4);
                return JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(body)));
            }
            catch (Exception ex) when (ex is FormatException or Newtonsoft.Json.JsonException) { return null; }
        }

        private static string? Str(JsonElement value, string name) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String
                ? item.GetString() : null;

        private static string Lower(JToken? value) => ((string?)value ?? "").Trim().ToLowerInvariant();

        // ── purchases ──

        private static readonly HashSet<string> CheckoutPathSegments = new(StringComparer.Ordinal)
        {
            "payment", "payments", "pay", "billing", "purchase", "placeorder", "place-order", "place_order",
            "buy", "order-review", "review-order", "confirm-order", "donate", "sendmoney", "send-money",
        };

        private static readonly string[] CheckoutHostPrefixes = { "checkout.", "pay.", "payment.", "payments.", "billing.", "buy." };

        /// <summary>Words an address also has where payments are only listed: a shop owner's dashboard, old invoices.</summary>
        private static readonly HashSet<string> ListingWords = new(StringComparer.Ordinal) { "payment", "payments", "billing" };

        /// <summary>A page whose clicks can commit a payment: a checkout, payment or billing page.</summary>
        internal static bool IsCheckoutUrl(string? url) => CheckoutWords(url).Any();

        /// <summary>A page that is a checkout by its address only through a word like "payments", so it may just list them.</summary>
        internal static bool MayOnlyListPayments(string? url)
        {
            var words = CheckoutWords(url).ToList();
            return words.Count > 0 && words.All(ListingWords.Contains);
        }

        /// <summary>The parts of an address that make it a checkout.</summary>
        private static IEnumerable<string> CheckoutWords(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) yield break;
            string host = uri.Host.ToLowerInvariant();
            if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
            if (CheckoutHostPrefixes.FirstOrDefault(p => host.StartsWith(p, StringComparison.Ordinal)) is { } prefix) yield return prefix.TrimEnd('.');
            foreach (string raw in uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                string segment = Uri.UnescapeDataString(raw).ToLowerInvariant();
                if (segment.StartsWith("checkout", StringComparison.Ordinal) || CheckoutPathSegments.Contains(segment))
                    yield return segment;
            }
        }

        private static readonly Regex StepWords = new(
            @"^\W*(subscribe|confirm|continue|submit|start\s+(my\s+|your\s+)?(free\s+)?(trial|plan)|pay|proceed|upgrade|renew|activate|buy|order|purchase|top\s+up|add\s+funds)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>A control that takes a payment one step further, where the label alone does not commit it.</summary>
        internal static bool IsPaymentStep(string? label) => StepWords.IsMatch(label ?? "");

        private static readonly Regex LookWords = new(@"\b(view|see|show|open|details?|invoices?|receipts?|statements?|history|download|export|print)\b|\d",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>A control that reads like one row of a list or a link to it, or that has no name. Not one whose
        /// label could not be read (null).</summary>
        internal static bool OnlyLooks(string? label) => label != null && !IsPaymentStep(label) && (label.Trim().Length == 0 || LookWords.IsMatch(label));

        /// <summary>How surely a control's label is the one that spends the money.</summary>
        internal enum PurchaseLabel
        {
            None,
            /// <summary>Usually leads to a checkout or a payment method ("Buy now", "Pay with card").</summary>
            Opener,
            /// <summary>Commits the payment ("Place order", "Pay £12.99").</summary>
            Commit,
        }

        private static readonly Regex CommitWords = new(
            @"\b(place\s+(your\s+|my\s+|the\s+|an\s+)?order|pay\s+now|pay\s*[$£€]|pay\s+([a-z]{3}\s+)?\d|"
            + @"complete\s+(your\s+|my\s+)?(purchase|order|payment|booking|checkout)|confirm\s+((and|&)\s*pay|purchase|order|payment|booking)|"
            + @"submit\s+(your\s+)?(order|payment)|authori[sz]e\s+payment)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex OpenerWords = new(
            @"\b(buy\s+(it\s+)?now|order\s+now|pay\s+with|make\s+(a\s+)?payment|purchase(?!\s*(history|orders?\b|protection|details|date|s\b))|start\s+(my\s+|your\s+)?(paid\s+)?subscription|"
            + @"subscribe\s+now|donate|book\s+now|reserve\s+now|add\s+funds|top\s+up|send\s+money|place\s+bid|bid\s+now)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex OnlyPay = new(@"^\s*pay\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex BuyNow = new(@"\bbuy\s+(it\s+)?now\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>The same label on a checkout page, where "Buy now" is the last press, not the first.</summary>
        internal static PurchaseLabel LabelKind(string? text, bool onCheckout) =>
            onCheckout && BuyNow.IsMatch(text ?? "") ? PurchaseLabel.Commit : LabelKind(text);

        internal static PurchaseLabel LabelKind(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return PurchaseLabel.None;
            string normalized = Regex.Replace(text, @"[-_]+", " ");
            return CommitWords.IsMatch(normalized) || OnlyPay.IsMatch(normalized) ? PurchaseLabel.Commit
                : OpenerWords.IsMatch(normalized) ? PurchaseLabel.Opener
                : PurchaseLabel.None;
        }

        /// <summary>Whether a control's label reads like a button that spends money.</summary>
        internal static bool IsPurchaseText(string? text) => LabelKind(text) != PurchaseLabel.None;

        private static readonly Regex ScriptedCommit = new(
            @"\.click\s*\(|\.submit\s*\(|requestSubmit|dispatchEvent|method['""]?\s*:\s*['""]post", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>The page script a call runs, or "".</summary>
        private static string ScriptOf(string toolName, JObject args) => toolName switch
        {
            "computer_browser_action" when Lower(args["op"]) == "script" => (string?)args["script"] ?? "",
            "computer_cdp" when Lower(args["action"]) == "evaluate" => (string?)args["expression"] ?? "",
            "computer_cdp" when Lower(args["action"]) == "send"
                && ((string?)args["method"] ?? "").StartsWith("Runtime.", StringComparison.Ordinal) => args["params"]?.ToString() ?? "",
            _ => "",
        };

        /// <summary>The purchase-like label this call names directly (by text, name or selector, or
        /// inside a script that presses something), or null.</summary>
        internal static string? PurchaseTarget(string toolName, JObject args)
        {
            if (!IsCommitInput(toolName, args)) return null;
            string script = ScriptOf(toolName, args);
            if (script.Length > 0)
            {
                string readable = Regex.Replace(script, @"[-_]+", " ");
                var match = CommitWords.Match(readable);
                if (!match.Success) match = BuyNow.Match(readable);
                return match.Success ? match.Value : null;
            }
            return toolName is "computer_click_text" or "computer_click_browser_control" or "computer_browser_action" or "computer_cdp"
                ? TargetLabels(args).OrderByDescending(l => LabelKind(l)).FirstOrDefault(IsPurchaseText)
                : null;
        }

        private static IEnumerable<string?> TargetLabels(JObject args) => new[]
        {
            (string?)args["name"], (string?)args["text"], (string?)args["label"], (string?)args["testId"], (string?)args["css"], (string?)args["selector"],
        };

        /// <summary>The words a click names its control by, or null when it names none.</summary>
        internal static string? NamedTarget(string toolName, JObject args) =>
            toolName is "computer_click_text" or "computer_click_browser_control"
                || toolName == "computer_browser_action" && (Lower(args["op"]) == "click" || PressesToDownload(args))
                || toolName == "computer_cdp" && Lower(args["action"]) == "click"
                ? TargetLabels(args).Take(3).FirstOrDefault(label => !string.IsNullOrWhiteSpace(label)) : null;

        /// <summary>True for a click that picks its control through the browser helper, so the helper
        /// can also say what that control is called before it is pressed.</summary>
        internal static bool TargetsPageControl(string toolName, JObject args) =>
            (toolName == "computer_click_browser_control"
                || toolName == "computer_browser_action" && (Lower(args["op"]) is "click" or "press" || PressesToDownload(args))
                // Given a point as well, the helper clicks the point and ignores the locator.
                || toolName == "computer_cdp" && Lower(args["action"]) == "click"
                    && (args["x"] == null || args["y"] == null) && (args["viewportX"] == null || args["viewportY"] == null))
            && NamesControl(args);

        private static bool NamesControl(JObject args) =>
            new[] { "ref", "name", "text", "role", "tag", "css", "selector", "label", "placeholder", "testId" }
                .Any(field => !string.IsNullOrWhiteSpace((string?)args[field]));

        /// <summary>op=download clicks the control it is given, so it is a click. With an address it presses nothing.</summary>
        private static bool PressesToDownload(JObject args) =>
            Lower(args["op"]) == "download" && string.IsNullOrWhiteSpace((string?)args["url"]) && NamesControl(args);

        private const string Quote = @"\\?['""`]";

        /// <summary>A call or assignment of object.member in a script, also written object?.member or object["member"].</summary>
        private static string Member(string of, string names) => $@"\b{of}\s*(?:\??\.\s*|\[\s*{Quote})(?:{names})(?:{Quote}\s*\])?\s*";

        private static readonly Regex ScriptedNavigation = new(
            @"(?<!\b(?:const|let|var)\s+)\blocation\s*=(?![=>])|" + Member("location", "href|pathname|search|host|hostname") + "=(?![=>])|"
            + Member("location", "assign|replace") + @"\(|" + Member("navigation", "navigate") + @"\(|\bopen\s*\([^)]*_(?:self|top|parent)\b", RegexOptions.Compiled);

        private static readonly Regex ScriptedLeave = new(
            Member("history", "back|forward|go") + @"\(|" + Member("location", "reload") + @"\(|"
            + Member("navigation", "back|forward|reload|traverseTo") + @"\(|" + Member("window", "close") + @"\(", RegexOptions.Compiled);

        /// <summary>The keys a call presses together, named and joined as the desktop adapter and the browser
        /// helper read them ('key' wins over 'keys'); empty for other calls.</summary>
        private static HashSet<string> Chord(string toolName, JObject args)
        {
            bool presses = toolName is "computer_key" or "computer_key_down"
                || toolName == "computer_cdp" && Lower(args["action"]) == "key"
                || toolName == "computer_browser_action" && Lower(args["op"]) == "press";
            string chord = !presses ? ""
                : args["key"] is JValue { Type: JTokenType.String } key ? (string)key!
                : toolName == "computer_key" && args["keys"] is JArray keys
                    ? string.Join("+", keys.Where(k => k.Type == JTokenType.String).Select(k => (string?)k)) : "";
            return chord.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(k => k.ToLowerInvariant() switch
            {
                "control" => "ctrl",
                "option" => "alt",
                "arrowleft" => "left",
                "arrowright" => "right",
                var name => name,
            }).ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>A browser shortcut that goes back or forward, reloads, or closes the tab or window.</summary>
        private static bool IsLeavingShortcut(HashSet<string> chord) =>
            chord.Overlaps(new[] { "f5", "browserback", "browserforward", "browserrefresh", "browserhome", "goback", "goforward", "xf86back", "xf86forward", "xf86reload", "xf86refresh", "xf86homepage" })
            || chord.Contains("alt") && chord.Overlaps(new[] { "left", "right", "home", "f4" })
            || chord.Contains("ctrl") && chord.Overlaps(new[] { "r", "w", "q", "f4" });

        /// <summary>A tool that opens an address. The browser launcher goes there in the tab in front.</summary>
        private static bool OpensAddress(string toolName, JObject args) => toolName switch
        {
            "computer_navigate" => true,
            "computer_open_browser" => !string.IsNullOrWhiteSpace((string?)args["url"]),
            "computer_launch_app" => Lower(args["args"]).StartsWith("http", StringComparison.Ordinal),
            _ => false,
        };

        /// <summary>The agent itself leaves the page: whatever it shows next says nothing about an earlier press.</summary>
        internal static bool LeavesPage(string toolName, JObject args) => toolName switch
        {
            "computer_navigate" or "computer_open_browser" or "computer_launch_app" => OpensAddress(toolName, args),
            "computer_browser_action" when Lower(args["op"]) is "back" or "forward" or "reload" or "close_tab" => true,
            "computer_cdp" when Lower(args["action"]) == "send"
                && Lower(args["method"]) is "page.navigate" or "page.reload" or "page.navigatetohistoryentry" or "page.close" or "target.closetarget" => true,
            _ => IsLeavingShortcut(Chord(toolName, args))
                || ScriptOf(toolName, args) is { Length: > 0 } script && (ScriptedNavigation.IsMatch(script) || ScriptedLeave.IsMatch(script)),
        };

        /// <summary>The page is opened in a tab of its own, so the others stay as they are.</summary>
        internal static bool OpensOwnTab(string toolName, JObject args) =>
            toolName == "computer_navigate" && args["newTab"] is JValue { Value: true };

        /// <summary>The agent takes a tab to an address of its own choosing, or puts the cursor in the address
        /// bar to do so. Going back or reloading is not that: it stays with the same order.</summary>
        internal static bool GoesToAnotherAddress(string toolName, JObject args)
        {
            if (OpensAddress(toolName, args)) return !OpensOwnTab(toolName, args);
            if (toolName == "computer_cdp" && Lower(args["action"]) == "send" && Lower(args["method"]) == "page.navigate") return true;
            var chord = Chord(toolName, args);
            return chord.Contains("f6") || chord.Contains("alt") && chord.Overlaps(new[] { "d", "home" })
                || chord.Contains("ctrl") && chord.Overlaps(new[] { "l", "k", "e" })
                || ScriptedNavigation.IsMatch(ScriptOf(toolName, args));
        }

        /// <summary>Ctrl or Alt is held down for the next key, which may be a shortcut that leaves the page.</summary>
        internal static bool HoldsShortcutKey(string toolName, JObject args) =>
            toolName == "computer_key_down" && Chord(toolName, args).Overlaps(new[] { "ctrl", "alt" });

        private static bool IsCommitKey(string? key) =>
            Regex.IsMatch(key ?? "", @"\b(return|enter|kp_enter|space)\b", RegexOptions.IgnoreCase) || key == " ";

        /// <summary>Input sent as a key press, so it acts on whatever has focus.</summary>
        internal static bool IsKeyInput(string toolName, JObject args) =>
            toolName is "computer_key" or "computer_key_down" or "computer_type"
            || toolName == "computer_cdp" && Lower(args["action"]) == "key";

        /// <summary>
        /// Input that can commit a form on the page it lands on: a click, Enter or Space (a typed line
        /// break included), a script that presses or submits something, or accepting a dialog. Typing,
        /// scrolling, hovering and reading do not.
        /// </summary>
        internal static bool IsCommitInput(string toolName, JObject args)
        {
            switch (toolName)
            {
                case "computer_click":
                case "computer_click_text":
                case "computer_click_browser_control":
                case "computer_mouse_up":
                    return true;
                case "computer_key":
                case "computer_key_down":
                    return IsCommitKey((string?)args["key"])
                        || (args["keys"] as JArray)?.Any(k => k.Type == JTokenType.String && IsCommitKey((string?)k)) == true;
                case "computer_type":
                    return ((string?)args["text"] ?? "").AsSpan().IndexOfAny('\n', '\r') >= 0;
                case "computer_browser_action":
                    return Lower(args["op"]) switch
                    {
                        "click" => true,
                        "download" => PressesToDownload(args),
                        "press" => IsCommitKey((string?)args["key"]),
                        "script" => ScriptedCommit.IsMatch(ScriptOf(toolName, args)),
                        _ => false,
                    };
                case "computer_cdp":
                    return Lower(args["action"]) switch
                    {
                        "click" => true,
                        "key" => IsCommitKey((string?)args["key"]),
                        "evaluate" => ScriptedCommit.IsMatch(ScriptOf(toolName, args)),
                        "dialog" => args["accept"]?.Type != JTokenType.Boolean || (bool)args["accept"]!,
                        "send" => ((string?)args["method"] ?? "").StartsWith("Input.", StringComparison.Ordinal)
                            || ScriptedCommit.IsMatch(ScriptOf(toolName, args)),
                        _ => false,
                    };
                default:
                    return false;
            }
        }

        private static readonly Regex LandedOn = new(
            @"(?:It landed on|received the click \(on|the page received it \(on|Physically clicked visible browser control)\s+(?:[\w-]+\s+)?'(?<label>[^'\r\n]{1,130})'", RegexOptions.Compiled);
        private static readonly Regex LandedControl = new(
            @"""(?:control|element|actionable)"":\s*\{[^{}]*?""name"":\s*""(?<label>(?:[^""\\]|\\.){1,400})""", RegexOptions.Compiled);

        private static readonly Regex LandedOnNothing = new(
            @"Nothing clickable is at \(|browser's own tab strip/toolbar|""(?:control|element)"":\s*\{", RegexOptions.Compiled);

        /// <summary>The label of the control a completed click reports having hit: "" when it hit
        /// something without one, null when the result does not say. A physical click aimed by
        /// coordinates is only identified this way.</summary>
        internal static string? LandedLabel(string? resultText)
        {
            if (string.IsNullOrEmpty(resultText)) return null;
            var labels = LandedOn.Matches(resultText).Concat(LandedControl.Matches(resultText))
                .Select(m => m.Groups["label"].Value).ToList();
            return labels.Count > 0 ? labels.OrderByDescending(l => LabelKind(l)).First()
                : LandedOnNothing.IsMatch(resultText) ? "" : null;
        }
    }
}
