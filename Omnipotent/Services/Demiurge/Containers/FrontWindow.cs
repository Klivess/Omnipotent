using System.Globalization;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>Reads which window has the keyboard from a computer_window_state listing.</summary>
    internal static class FrontWindow
    {
        private static readonly Regex WindowLine = new(@"^(?<mark>[* ])\s*id=(?<id>\S+).*?\sclass=(?<class>\S+)", RegexOptions.Compiled);
        private static readonly Regex Browsers = new("chrom|firefox|navigator|brave|msedge|microsoft-edge|opera|vivaldi|epiphany|librewolf|waterfox|falkon|midori|browser",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// The class of the active window, or null when the listing does not show it. The active-id line carries
        /// xdotool's decimal window id and the list wmctrl's zero-padded hex ones, so they are compared as numbers;
        /// the listing's own '*' (a text comparison, which those two forms never pass) is only the fallback.
        /// </summary>
        internal static string? ClassOf(string? windowState)
        {
            var lines = (windowState ?? "").Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            long? active = lines.FirstOrDefault(l => l.StartsWith("active-id=", StringComparison.Ordinal)) is { } first
                ? WindowId(first["active-id=".Length..]) : null;
            var windows = lines.Select(l => WindowLine.Match(l)).Where(m => m.Success).ToList();
            return (active != null
                ? windows.FirstOrDefault(m => WindowId(m.Groups["id"].Value) == active)
                : windows.FirstOrDefault(m => m.Groups["mark"].Value == "*"))?.Groups["class"].Value;
        }

        internal static bool IsBrowser(string? windowClass) => windowClass != null && Browsers.IsMatch(windowClass);

        private static long? WindowId(string text)
        {
            text = text.Trim();
            return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? long.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, null, out long hex) ? hex : null
                : long.TryParse(text, NumberStyles.None, null, out long number) ? number : null;
        }
    }
}
