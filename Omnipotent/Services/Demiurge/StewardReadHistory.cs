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
        private static bool ReadsScreen(string toolName) => toolName is "computer_browser_inspect" or "computer_browser_action" or "computer_cdp"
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
            foreach (string secret in secrets.Where(s => s.Length >= 4).OrderByDescending(s => s.Length))
                seen = seen.Replace(secret, "[masked:secret]", StringComparison.Ordinal);
            seen = guard.MaskText(seen) ?? "";
            seen = CardNumber.Replace(seen, m => PassesCardCheck(m.Value) ? "[masked:card]" : m.Value);
            seen = CardCode.Replace(seen, "$1[masked:code]");
            seen = OneTimeCode.Replace(seen, m => SaysCode.IsMatch(Around(seen, m)) ? "[masked:code]" : m.Value);
            return cut || seen.Length > Kept ? Data_Handling.UnicodeText.Prefix(seen, Kept) + $"… (the beginning of {text.Length:N0} characters)" : seen;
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
        private static readonly Regex CardNumber = new(@"(?<!\d)\d(?:[ -]?\d){12,18}(?!\d)", RegexOptions.Compiled, Limit);
        private static readonly Regex CardCode = new(@"(\b(?:cvv|cvc|cvn|security code)\b\D{0,24})\d{3,4}(?!\d)", RegexOptions.Compiled | RegexOptions.IgnoreCase, Limit);
        private static readonly Regex OneTimeCode = new(@"(?<![\d.,:/\p{L}])(?:[A-Z]{1,3}-)?(?:\d{3}[ -]\d{3}|\d{4,8})(?![\d/:\p{L}]|[.,]\d)", RegexOptions.Compiled, Limit);
        private static readonly Regex SaysCode = new(@"\b(?:code|codes|otp|passcode|pin|2fa|one[- ]time|verif\w*|authenticat\w*|c[oó]digo|kod|codice)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase, Limit);
    }
}
