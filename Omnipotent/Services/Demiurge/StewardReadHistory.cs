using System.Text.RegularExpressions;
using Omnipotent.Services.KliveAgent;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// What an agent read on its screen, as its history keeps it: the beginning, without anything that opens a door. The
    /// history used to say only that something had been read, so an agent whose conversation was renewed opened the
    /// same pages again to learn what it had known a minute before.
    /// </summary>
    internal static class StewardReadHistory
    {
        internal const int Kept = 1600;

        /// <summary>Tools whose answer is what stands on the screen. A clipboard is not one: what lies in it is as a rule a
        /// password on its way somewhere, and nothing around it says so.</summary>
        private static bool ReadsScreen(string toolName) => toolName is "computer_browser_inspect" or "computer_browser_action"
            or "computer_read_screen" or "computer_window_state";

        /// <summary>The text for the history, or null to keep the result as it is.</summary>
        public static string? For(string toolName, string? text, KliveAgentSecretGuard guard, Func<IEnumerable<string>> vault)
        {
            if (toolName == "computer_clipboard_get") return "computer_clipboard_get succeeded; what the clipboard held is not kept, since it is often a password.";
            if (!ReadsScreen(toolName) || string.IsNullOrEmpty(text)) return null;
            try { return Clean(text, guard, vault()); }
            // Not knowing what is secret is a reason to keep nothing.
            catch (Exception) { return $"{toolName} succeeded; its content is not kept, because it could not be checked for passwords and codes."; }
        }

        internal static string Clean(string text, KliveAgentSecretGuard guard, IEnumerable<string> secrets)
        {
            // More than is kept, so that a secret across the cut is seen whole.
            bool cut = text.Length > Kept;
            string seen = text.Length > Kept * 3 ? text[..(Kept * 3)] : text;
            foreach (string secret in secrets.Where(s => s.Length >= 4).SelectMany(AsWritten).Distinct(StringComparer.Ordinal).OrderByDescending(s => s.Length))
                seen = seen.Replace(secret, "[masked:secret]", StringComparison.Ordinal);
            seen = guard.MaskText(seen) ?? "";
            seen = Field.Replace(seen, field => SecretWord.IsMatch(FieldValue.Replace(field.Value, "")) ? FieldValue.Replace(field.Value, "$1[masked:secret]$2") : field.Value);
            seen = AfterSecretWord.Replace(seen, m => m.Groups["said"].Value.AsSpan().IndexOfAny(':', '=') >= 0 || m.Groups["value"].Value.TrimEnd('.', ':', '?', '!', ')', '\u2026').Any(c => !char.IsLetter(c) && c is not ('-' or '\'' or '\u2019' or '/'))
                ? m.Groups["said"].Value + "[masked:secret]" : m.Value);
            seen = LongToken.Replace(seen, m => LooksRandom(m.Value) && !InAddressPath(seen, m.Index) ? "[masked:token]" : m.Value);
            seen = CardNumber.Replace(seen, m => PassesCardCheck(m.Value) ? "[masked:card]" : m.Value);
            seen = CardCode.Replace(seen, "$1[masked:code]");
            seen = CodeAfterWord.Replace(seen, "$1[masked:code]");
            seen = LetterCode.Replace(seen, m => SaysCode.IsMatch(Around(seen, m)) ? "[masked:code]" : m.Value);
            seen = OneTimeCode.Replace(seen, m => SaysCode.IsMatch(Around(seen, m)) ? "[masked:code]" : m.Value);
            return cut || seen.Length > Kept ? Data_Handling.UnicodeText.Prefix(seen, Kept) + $"… (the beginning of {text.Length:N0} characters)" : seen;
        }

        /// <summary>A page or an address does not write a password the way the vault does.</summary>
        private static IEnumerable<string> AsWritten(string secret) => new[]
        {
            secret, Newtonsoft.Json.JsonConvert.ToString(secret)[1..^1], Uri.EscapeDataString(secret),
            System.Net.WebUtility.UrlEncode(secret), System.Net.WebUtility.HtmlEncode(secret),
        };

        /// <summary>Letters and digits in no order: a key or a token. Words joined by dashes change kind far less often.</summary>
        private static bool LooksRandom(string text)
        {
            int changes = 0, before = 0, letters = 0, digits = 0;
            foreach (char c in text)
            {
                int kind = char.IsAsciiDigit(c) ? 1 : char.IsAsciiLetterUpper(c) ? 2 : char.IsAsciiLetterLower(c) ? 3 : 0;
                if (kind == 0) continue;
                if (kind == 1) digits++; else letters++;
                if (before != 0 && kind != before) changes++;
                before = kind;
            }
            return digits >= 2 && letters >= 2 && changes * 5 >= letters + digits;
        }

        /// <summary>What stands in the path of an address says which page it is; what stands behind the question mark may let someone in.</summary>
        private static bool InAddressPath(string text, int index)
        {
            int start = index;
            while (start > 0 && !char.IsWhiteSpace(text[start - 1]) && text[start - 1] is not ('"' or '\'' or '<' or '>' or '(')) start--;
            var address = text.AsSpan(start, index - start);
            return address.Contains("://", StringComparison.Ordinal) && address.IndexOfAny('?', '#', '@') < 0;
        }

        private static string Around(string text, Match m)
        {
            // Four digits are a year, a price or a count far more often than a code: only right beside the word.
            bool four = m.Length == 4;
            int from = Math.Max(0, m.Index - (four ? 16 : 60)), to = Math.Min(text.Length, m.Index + m.Length + (four ? 8 : 30));
            return text[from..to];
        }

        private static bool PassesCardCheck(string text)
        {
            int sum = 0, place = 0;
            for (int i = text.Length - 1; i >= 0; i--)
            {
                if (!char.IsAsciiDigit(text[i])) continue;
                int digit = text[i] - '0';
                if (place++ % 2 == 1 && (digit *= 2) > 9) digit -= 9;
                sum += digit;
            }
            return place is >= 13 and <= 19 && sum % 10 == 0;
        }

        private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);
        private const string SecretWords = @"pass(?:word|wort|code|phrase)|passwd|pwd|secret|token|(?:api|access|private|secret|license|encryption|security)[ _-]?key|(?:recovery|backup|reset)[ _-]?(?:code|key|phrase)s?|contrase[nñ]a|mot de passe";
        private static readonly Regex SecretWord = new(@"(?<!\p{L})(?:" + SecretWords + @")", RegexOptions.Compiled | RegexOptions.IgnoreCase, Limit);
        /// <summary>"Password: x", "client_secret=x", or the word on one line and x on the next.</summary>
        private static readonly Regex AfterSecretWord = new(@"(?<said>(?<!\p{L})(?:" + SecretWords + @")[""']?(?:[ \t]*(?:is\b|[:=])[\s""']*|\s*[\r\n]\s*|[ \t]+))(?<value>(?!\[masked)[^\s""'<>,;]{6,})",
            RegexOptions.Compiled | RegexOptions.IgnoreCase, Limit);
        /// <summary>One field as the page helper describes it: its label may stand before or after what is in it.</summary>
        private static readonly Regex Field = new(@"\{[^{}]{1,2000}\}", RegexOptions.Compiled, Limit);
        private static readonly Regex FieldValue = new(@"(""(?:value|text)""\s*:\s*"")(?!\[masked)(?:[^""\\]|\\.)+("")", RegexOptions.Compiled, Limit);
        private static readonly Regex LongToken = new(@"(?<![A-Za-z0-9_-])[A-Za-z0-9_-]{20,}(?![A-Za-z0-9_-])", RegexOptions.Compiled, Limit);
        private static readonly Regex CodeAfterWord = new(@"((?i:(?<!\p{L})(?:code|passcode|otp|pin)\b(?:[ \t]+is\b)?[\s:=""'\u2013-]{1,6}))(?=[A-Z0-9-]*[A-Z])[A-Z0-9]{4,10}(?:-[A-Z0-9]{3,10}){0,4}(?![\p{L}\d])", RegexOptions.Compiled, Limit);
        /// <summary>A code of letters and digits, so with at least one of each.</summary>
        private static readonly Regex LetterCode = new(@"(?<![\p{L}\d./:_-])(?=[A-Za-z-]*\d)(?=[\d-]*[A-Za-z])[A-Za-z0-9]{4,12}(?:-[A-Za-z0-9]{3,10}){0,4}(?![\p{L}\d/_])", RegexOptions.Compiled, Limit);
        private static readonly Regex CardNumber = new(@"(?<!\d)\d(?:[ -]?\d){12,18}(?!\d)", RegexOptions.Compiled, Limit);
        private static readonly Regex CardCode = new(@"(\b(?:cvv|cvc|cvn|security code)\b\D{0,24})\d{3,4}(?!\d)", RegexOptions.Compiled | RegexOptions.IgnoreCase, Limit);
        private static readonly Regex OneTimeCode = new(@"(?<![\d.,:/\p{L}])(?:[A-Z]{1,3}-)?(?:\d{3}[ -]\d{3}|\d{4,8})(?![\d/:\p{L}]|[.,]\d)", RegexOptions.Compiled, Limit);
        private static readonly Regex SaysCode = new(@"\b(?:code|codes|otp|passcode|pin|2fa|one[- ]time|verif\w*|authenticat\w*|c[oó]digo|kod|codice)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase, Limit);
    }
}
