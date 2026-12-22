using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Reads what a purchase costs, and whether it went through, from what a page shows. Everything it
    /// reads is page text, so it is used only to charge a budget, never as an instruction.
    /// </summary>
    internal static class StewardPurchaseReader
    {
        internal sealed record Money(double Amount, string Currency, double Usd)
        {
            public override string ToString() => Currency == "USD"
                ? "$" + Usd.ToString("0.00", CultureInfo.InvariantCulture)
                : $"{Amount.ToString("0.00", CultureInfo.InvariantCulture)} {Currency} (about ${Usd.ToString("0.00", CultureInfo.InvariantCulture)})";
        }

        /// <summary>US dollars per unit, rounded up a little. Budgets are in dollars and a checkout is
        /// not; an approximate charge is worth far more than none. record_money_spend corrects it.</summary>
        private static readonly Dictionary<string, double> UsdPer = new(StringComparer.Ordinal)
        {
            ["USD"] = 1, ["GBP"] = 1.36, ["EUR"] = 1.18, ["CAD"] = 0.74, ["AUD"] = 0.68, ["NZD"] = 0.61, ["CHF"] = 1.27,
            ["JPY"] = 0.0068, ["CNY"] = 0.143, ["INR"] = 0.0117, ["SEK"] = 0.108, ["NOK"] = 0.101, ["DKK"] = 0.158,
            ["PLN"] = 0.28, ["CZK"] = 0.049, ["HUF"] = 0.0031, ["BRL"] = 0.19, ["MXN"] = 0.057, ["SGD"] = 0.79,
            ["HKD"] = 0.129, ["KRW"] = 0.00072, ["ZAR"] = 0.06, ["AED"] = 0.273, ["ILS"] = 0.31, ["TRY"] = 0.025,
        };

        private static readonly Dictionary<string, string> Symbols = new(StringComparer.OrdinalIgnoreCase)
        {
            ["$"] = "USD", ["US$"] = "USD", ["£"] = "GBP", ["€"] = "EUR", ["CA$"] = "CAD", ["C$"] = "CAD", ["A$"] = "AUD", ["AU$"] = "AUD",
            ["NZ$"] = "NZD", ["HK$"] = "HKD", ["S$"] = "SGD", ["R$"] = "BRL", ["MX$"] = "MXN", ["¥"] = "JPY", ["₹"] = "INR", ["₩"] = "KRW",
            ["₺"] = "TRY", ["₪"] = "ILS", ["zł"] = "PLN", ["kr"] = "SEK",
        };

        private const string Number = @"\d{1,3}(?:[.,'\u00A0\u202F]\d{3})+(?:[.,]\d{1,2})?|\d+(?:[.,]\d{1,2})?";
        private const string Codes = "USD|GBP|EUR|CAD|AUD|NZD|CHF|JPY|CNY|INR|SEK|NOK|DKK|PLN|CZK|HUF|BRL|MXN|SGD|HKD|KRW|ZAR|AED|ILS|TRY";
        private static readonly Regex MoneyPattern = new(
            $@"(?<![\w$£€])(?<unit>(?:US|CA|AU|NZ|HK|MX|[CASR])?\$|[£€¥₹₩₺₪]|(?:{Codes})(?![A-Z]))\s?(?<number>{Number})(?![\d])"
            + $@"|(?<![\d.,])(?<number>{Number})\s?(?<unit>[£€₺₪]|zł|kr\b|(?:{Codes})\b)",
            RegexOptions.Compiled);

        /// <summary>The amounts written in a piece of text, in order.</summary>
        internal static List<Money> AllMoney(string? text)
        {
            var found = new List<Money>();
            foreach (Match match in MoneyPattern.Matches(text ?? ""))
            {
                string unit = match.Groups["unit"].Value;
                string currency = Symbols.TryGetValue(unit, out var mapped) ? mapped : unit.ToUpperInvariant();
                if (UsdPer.TryGetValue(currency, out double rate) && ParseNumber(match.Groups["number"].Value, currency) is { } amount)
                    found.Add(new Money(amount, currency, Math.Round(amount * rate, 2)));
            }
            return found;
        }

        internal static Money? ParseMoney(string? text) => AllMoney(text).FirstOrDefault();

        private static double? ParseNumber(string raw, string currency)
        {
            string n = raw.Replace("'", "").Replace("\u00A0", "").Replace("\u202F", "");
            int dot = n.LastIndexOf('.'), comma = n.LastIndexOf(',');
            int last = Math.Max(dot, comma);
            if (last >= 0)
            {
                bool both = dot >= 0 && comma >= 0;
                bool repeated = n.Count(c => c == n[last]) > 1;
                bool threeAfter = n.Length - last - 1 == 3;
                bool grouping = repeated || !both && threeAfter && !(n[last] == '.' && currency is "USD" or "GBP");
                n = grouping
                    ? n.Replace(".", "").Replace(",", "")
                    : n[..last].Replace(".", "").Replace(",", "") + "." + n[(last + 1)..];
            }
            return double.TryParse(n, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value)
                ? value : null;
        }

        private static readonly Regex DueNow = new(
            @"\b(total\s+due|amount\s+due|due\s+(today|now)|(order|grand|basket|cart|booking|payment)\s+total|total\s+(to\s+pay|payable|charge|amount|cost|price)|"
            + @"amount\s+to\s+pay|payment\s+amount|you('ll|\s+will)?\s+pay|pay\s+today|today['’]?s\s+total|billed\s+(today|now)|balance\s+due)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex PlainTotal = new(@"(?<!sub[\s-]?)\btotal\b(?!\s*(savings?|saved|discount|items?|spent|rewards?|points))", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// What the page says this order comes to, or null. An explicit "due now"/"order total" wins over
        /// a bare "total"; among equals the largest is taken, so a budget is never overshot by a misread.
        /// </summary>
        internal static Money? FindTotal(string? pageText)
        {
            string[] lines = (pageText ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
            foreach (var heading in new[] { DueNow, PlainTotal })
            {
                Money? best = null;
                for (int i = 0; i < lines.Length; i++)
                {
                    var match = heading.Match(lines[i]);
                    if (!match.Success) continue;
                    var money = AllMoney(lines[i][match.Index..]).LastOrDefault();
                    // The amount is often its own element, so its own line.
                    for (int next = i + 1; money == null && next <= i + 2 && next < lines.Length; next++)
                        if (lines[next].Length <= 40) money = ParseMoney(lines[next]);
                    if (money != null && (best == null || money.Usd > best.Usd)) best = money;
                }
                if (best != null) return best;
            }
            return null;
        }

        private static readonly Regex Confirmation = new(
            @"\bthank(s|\s+you)\s+for\s+(your\s+)?(order|purchas\w*|payment|booking|donat\w*|shopping)|\border\s+(is\s+|was\s+|has\s+been\s+)?(confirmed|complete[d]?|received)\b|"
            + @"\border\s+((is|was|has\s+been)\s+placed\b|placed\s*[,!.])|\bpayment\s+(is\s+|was\s+|has\s+been\s+)?(successful|succeeded|received|complete[d]?|accepted|approved|confirmed)\b|"
            + @"\bpurchase\s+(is\s+|was\s+|has\s+been\s+)?(successful|complete[d]?|confirmed)\b|\bbooking\s+(is\s+|was\s+|has\s+been\s+)?confirmed\b|"
            + @"\bsuccessfully\s+(purchased|paid|subscribed|topped\s+up|donated)|\byou(['’]ve|\s+have)\s+(successfully\s+)?(paid|purchased|donated)\b|\bsubscription\s+(is\s+)?(now\s+)?active\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex Failure = new(
            @"\b(card|payment|transaction|purchase)\s+(was\s+|has\s+been\s+|has\s+|is\s+)?(declined|failed|rejected|not\s+(accepted|completed|processed))\b|"
            + @"\b(could\s+not|couldn['’]t|unable\s+to|can['’]t|cannot)\s+(process|complete|take)\s+(your\s+|the\s+|this\s+)?(payment|order|purchase|transaction|card)\b|\binsufficient\s+(funds|balance)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static bool SaysConfirmed(string? text) => Confirmation.IsMatch(text ?? "");
        internal static bool SaysFailed(string? text) => Failure.IsMatch(text ?? "");

        private static readonly Regex PurchaseIntent = new(
            @"\b(buy(ing)?|purchas\w*|pay(ing|ment|ments)?|spend(ing)?|order(ing)?|subscri\w*|licen[cs]e\w*|renew\w*|register\w*|top(ping)?[\s-]*up|donat\w*|book(ing)?|rent(ing)?|hire|hiring|upgrad\w*|check\s?out|fund(ing)?|deposit|bid)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>The amount of the purchase an approval card asked for, or null when it was about something else or
        /// named none. An "Ask-first site" card approves the one input it holds back, which goes out by itself.</summary>
        internal static Money? ApprovedPurchase(string? title, string? description)
        {
            if (title?.StartsWith("Ask-first site:", StringComparison.Ordinal) == true || !PurchaseIntent.IsMatch(title + "\n" + description)) return null;
            var amount = FindTotal(title) ?? AllMoney(title).MaxBy(m => m.Usd) ?? FindTotal(description) ?? ParseMoney(description);
            return amount is { Usd: > 0 } ? amount : null;
        }

        private static readonly Regex AlreadyPaid = new(
            @"(?<!\b(?:be|not|been|yet|get|getting)\s)\bpaid\b(?!\s+(plans?|by|with|via|using|subscriptions?|features?|tiers?|version|monthly|annually|yearly))|\bsucceeded\b|\brefunded\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Whether a page or a row's label tells of payments already made.</summary>
        internal static bool TellsOfPastPayments(string? text) => AlreadyPaid.IsMatch(text ?? "") || SaysConfirmed(text);

        private static readonly Regex TestBanner = new(@"^\W*(test\s+mode(\s+is\s+(on|enabled|active))?|sandbox(\s+(mode|environment))?)\W*$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

        /// <summary>Whether a payment provider's page has its test-mode banner. Only a provider's page is believed, and
        /// not Stripe's, whose address says it (<see cref="StewardSensitiveInputPolicy.IsTestShop"/>): any other shop
        /// could write the words to be left off the budget.</summary>
        internal static bool ShowsTestMode(PageView? page) =>
            page != null && StewardSensitiveInputPolicy.HostOf(page.Url) is { } host && StewardSensitiveInputPolicy.IsPaymentProvider(host)
            && host != "stripe.com" && !host.EndsWith(".stripe.com", StringComparison.Ordinal) && TestBanner.IsMatch(page.Text);

        // ── the page itself ──

        /// <summary>What a page showed at one moment. FocusLabel is the control Enter or Space would
        /// press ("" when none, null when it is inside another frame and cannot be read).</summary>
        internal sealed record PageView(string Url, string Text, IReadOnlyList<string> Buttons, string? FocusLabel, bool PaymentFrame)
        {
            public bool OffersPurchase => PaymentFrame || Buttons.Any(StewardSensitiveInputPolicy.IsPurchaseText);
            /// <summary>One of its buttons places an order, rather than leading to a checkout.</summary>
            public bool OffersCommit => Buttons.Any(b => StewardSensitiveInputPolicy.LabelKind(b) == StewardSensitiveInputPolicy.PurchaseLabel.Commit);
        }

        /// <summary>Run in an isolated world by the browser helper. Reads text and button labels only;
        /// never a field's value, which could be a password or a card number.</summary>
        internal const string PageScript = """
            (() => {
              const clip = (s, n) => String(s == null ? '' : s).replace(/[ \t]+/g, ' ').trim().slice(0, n);
              const isPress = e => e.tagName === 'INPUT' && ['submit', 'button', 'image'].includes((e.getAttribute('type') || '').toLowerCase());
              const label = e => !e ? '' : clip(e.getAttribute('aria-label') || (isPress(e) ? e.value : e.innerText) || e.getAttribute('title') || '', 160).replace(/\s+/g, ' ');
              const shown = e => { const r = e.getBoundingClientRect(); return r.width > 2 && r.height > 2; };
              const all = String(document.body ? document.body.innerText : '').split('\n').map(x => clip(x, 200)).filter(Boolean);
              const wanted = /total|due|pay|amount|charge|order|purchase|book|subscri|thank|success|confirm|declin|fail|insufficient|unable|could|donat|topped|paid|succeed|refund|test mode|sandbox|\d/i;
              const lines = []; let size = 0;
              for (const line of all) {
                if (!wanted.test(line)) continue;
                size += line.length + 1;
                if (size > 9000) break;
                lines.push(line);
              }
              const buttons = Array.from(document.querySelectorAll('button,[role=button],input[type=submit],input[type=button],a[class*=btn],a[class*=button]'))
                .filter(shown).map(label).filter(Boolean).slice(0, 80);
              let focus = document.activeElement, focusLabel = '';
              while (focus && focus.shadowRoot && focus.shadowRoot.activeElement) focus = focus.shadowRoot.activeElement;
              if (focus && focus.tagName === 'IFRAME') focusLabel = null;
              else if (focus && focus !== document.body) {
                const pressed = focus.tagName === 'BUTTON' || focus.tagName === 'A' || isPress(focus) || focus.getAttribute('role') === 'button';
                focusLabel = pressed ? label(focus) : focus.tagName === 'TEXTAREA' ? ''
                  : label(focus.form && focus.form.querySelector('button[type=submit],input[type=submit],input[type=image],button:not([type])'));
              }
              const paymentFrame = Array.from(document.querySelectorAll('iframe[src]')).some(f => shown(f)
                && /js\.stripe\.com|checkoutshopper|adyen|braintree|paypal\.com|checkout\.com|squareup|klarna/i.test(f.src));
              return {title: clip(document.title, 200), text: lines.join('\n'), buttons: buttons.map(b => b.slice(0, 60)), focus: focusLabel, paymentFrame};
            })()
            """;

        /// <summary>Reads the helper's {"ok":true,"value":{…}} answer to <see cref="PageScript"/>.</summary>
        internal static PageView? ParsePage(string? helperJson, string url)
        {
            if (string.IsNullOrWhiteSpace(helperJson)) return null;
            try
            {
                using var document = JsonDocument.Parse(helperJson);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("value", out var value)
                    || value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("text", out var text)
                    || text.ValueKind != JsonValueKind.String) return null;
                string title = value.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
                var buttons = value.TryGetProperty("buttons", out var b) && b.ValueKind == JsonValueKind.Array
                    ? b.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : new List<string>();
                return new PageView(url, title + "\n" + text.GetString(), buttons,
                    value.TryGetProperty("focus", out var focus) && focus.ValueKind == JsonValueKind.String ? focus.GetString() : null,
                    value.TryGetProperty("paymentFrame", out var frame) && frame.ValueKind == JsonValueKind.True);
            }
            catch (JsonException) { return null; }
        }
    }
}
