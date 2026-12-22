using System.Text.RegularExpressions;
using Omnipotent.Services.AccountRegistry;

namespace Omnipotent.Services.HostControl
{
    /// <summary>
    /// Where a stored secret may be typed on the host. A registry login ({account:service/field}) goes only
    /// into a page of its account's own site (<see cref="LoginSitePolicy"/>). An encrypted-vault value ({Name}) belongs to no site, so it may
    /// go into any web page, and the page is logged. Nothing goes into the address bar, a terminal or another
    /// app. A refusal says what to do instead; Klives is never asked.
    /// </summary>
    internal static class HostSecretPolicy
    {
        private static readonly Regex AnyToken = new(@"\{account:[^{}]+\}|\{[A-Za-z0-9_\-\.]+\}", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>One stretch of the text to type: literal text, or a single secret reference.</summary>
        internal readonly record struct Piece(string Text, bool IsSecret);

        /// <summary>Splits the text at its secret references, so the focus can be checked before each one.</summary>
        internal static List<Piece> Split(string text, Func<string, bool> inVault)
        {
            var pieces = new List<Piece>();
            int from = 0;
            foreach (Match m in AnyToken.Matches(text))
            {
                if (!IsAccountRef(m.Value) && !inVault(m.Value[1..^1])) continue;
                if (m.Index > from) pieces.Add(new Piece(text[from..m.Index], false));
                pieces.Add(new Piece(m.Value, true));
                from = m.Index + m.Length;
            }
            if (from < text.Length) pieces.Add(new Piece(text[from..], false));
            return pieces;
        }

        internal static bool IsAccountRef(string text) => text.Contains("{account:", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The hosts of the focused page and of every frame around the focus, from their addresses (innermost
        /// first), or null when the page itself is not a web site. All of them must belong to the secret's
        /// site: a frame of another site would receive the keys, and the page around a frame can lie about it.
        /// </summary>
        internal static List<string>? PageHosts(IReadOnlyList<string> urlsInnermostFirst)
        {
            if (urlsInnermostFirst.Count == 0 || WebHost(urlsInnermostFirst[^1]) == null) return null;
            return urlsInnermostFirst.Select(WebHost).OfType<string>().Distinct().ToList();
        }

        private static string? WebHost(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && uri.Host.Length > 0
                ? uri.IdnHost.TrimEnd('.').ToLowerInvariant() : null;

        /// <summary>
        /// Why the secrets in this text may not be typed where the focus is, or null when they may.
        /// <paramref name="accountsFor"/> looks up a service's accounts; an account the registry does not hold
        /// is left to the registry, whose own error names it.
        /// </summary>
        internal static string? Refusal(string text, List<string>? pageHosts, Func<string, IEnumerable<RegisteredAccount>> accountsFor)
        {
            if (pageHosts == null)
                return "a stored secret may only be typed into a field of a web page, and the keyboard focus is not inside a web page whose address can be read "
                    + "(it may be in the address bar, a terminal, another app, or a page still loading). Open the secret's own site in the browser with computer_navigate, click the field on the page, then type it.";
            foreach (var (service, username) in LoginSitePolicy.AccountRefs(text))
            {
                var accounts = accountsFor(service).Where(a => username == null || string.Equals(a.Username, username, StringComparison.OrdinalIgnoreCase)).ToList();
                foreach (var account in accounts)
                    if (pageHosts.FirstOrDefault(h => !LoginSitePolicy.AccountMatchesHost(account.ServiceKey, account.Notes, h)) is { } other)
                        return WrongSite(account, other, pageHosts);
            }
            return null;
        }

        private static string WrongSite(RegisteredAccount account, string other, List<string> pageHosts)
        {
            string why = $"this is the login for {account.ServiceKey}, and the keyboard focus is in a page or frame of {other}. ";
            if (pageHosts.Select(LoginSitePolicy.SiteOf).Distinct().Count() > 1)
                why += $"The field is in a frame, and the page and all its frames ({string.Join(" in ", pageHosts)}) must be on the login's site: open the sign-in page by itself, not embedded in another site. ";
            return why + LoginSitePolicy.WayForward(account, other, LoginSitePolicy.ByServiceAndUsername(account));
        }
    }
}
