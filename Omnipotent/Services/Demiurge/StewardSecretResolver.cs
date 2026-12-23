using Newtonsoft.Json.Linq;
using Omnipotent.Services.AccountRegistry;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Resolves the secret placeholders of one computer tool call. When the call types into a page, a
    /// stored login is only released on its account's own site: the page is read again at that moment,
    /// from the tab the call will really act on. Anywhere else the call fails with what the agent should
    /// do instead. Klives is never asked, and nothing is refused that the agent cannot put right.
    /// A Steward vault secret belongs to no site, and an application's own window has none, so there a secret
    /// is typed and written to the Steward's log.
    /// </summary>
    internal sealed class StewardSecretResolver
    {
        private readonly string toolName;
        private readonly JObject args;

        public required Func<string, bool> IsVaultSecret { get; init; }
        public required Func<string, string> ResolveVault { get; init; }
        /// <summary>Null when the account registry is not running; account tokens are then left as they are.</summary>
        public Func<string, string>? ResolveAccounts { get; init; }
        public required Func<string, IReadOnlyList<RegisteredAccount>> FindAccounts { get; init; }
        /// <summary>The open tabs, or null when they cannot be read.</summary>
        public required Func<Task<List<StewardSensitiveInputPolicy.BrowserTab>?>> ReadTabs { get; init; }
        /// <summary>The class of the window that has the keyboard, or null when it cannot be read.</summary>
        public required Func<Task<string?>> ReadFrontWindow { get; init; }
        /// <summary>(token, host, application window) of a vault secret, of a login typed on a site taken from the
        /// account's notes, or of a login typed into an application. The window is null for a web page.</summary>
        public Action<StewardSensitiveInputPolicy.SecretUse, string?, string?>? OnUnboundSecretTyped { get; init; }
        /// <summary>The ID of the tab whose site was checked, empty when it could not be told. Not called for an
        /// application's window.</summary>
        public Action<string>? OnPageChecked { get; init; }

        private (bool Read, string? Host, string? App, bool WindowUnknown) page;

        /// <param name="args">The call's arguments with short control refs already expanded.</param>
        public StewardSecretResolver(string toolName, JObject args)
        {
            this.toolName = toolName;
            this.args = args;
        }

        public async Task<string> ResolveAsync(string text)
        {
            string filled = ResolveVault(text);
            // A vault value may hold an account token, or complete one, and it is expanded all the same: so
            // the accounts are looked for in the text that will be expanded, not in what the agent wrote.
            bool fromVault = StewardSensitiveInputPolicy.FindSecretUses(filled, _ => false).Any(use => !text.Contains(use.Token, StringComparison.Ordinal));
            if (StewardSensitiveInputPolicy.TypesIntoPage(toolName, args))
            {
                foreach (var use in StewardSensitiveInputPolicy.FindSecretUses(filled, _ => false))
                    // What the vault put into the token is a secret of its own: name the service only.
                    await CheckAsync(text.Contains(use.Token, StringComparison.Ordinal) ? use : use with { Token = $"{{account:{use.ServiceKey}/…}} (from a vault value)" });
                foreach (var use in StewardSensitiveInputPolicy.FindSecretUses(text, IsVaultSecret).Where(use => use.ServiceKey == null))
                    await CheckAsync(use);
            }
            if (ResolveAccounts == null) return filled;
            try { return ResolveAccounts(filled); }
            catch (InvalidOperationException) when (fromVault)
            {
                throw new ArgumentException("An account token made up from a vault value could not be resolved. Write the {account:service/field} token itself in the call.");
            }
        }

        private async Task CheckAsync(StewardSensitiveInputPolicy.SecretUse use)
        {
            if (!page.Read)
            {
                // computer_type goes to whatever window has the keyboard, which need not be the browser.
                string? window = toolName == "computer_type" ? await ReadFrontWindow() : null;
                if (window != null && !FrontWindow.IsBrowser(window)) page = (true, null, window, false);
                else
                {
                    var tab = StewardSensitiveInputPolicy.ActedTab(toolName, args, await ReadTabs());
                    OnPageChecked?.Invoke(tab?.ID ?? "");
                    page = (true, StewardSensitiveInputPolicy.HostOf(tab?.Url), null, toolName == "computer_type" && window == null);
                }
            }
            if (use.ServiceKey == null || page.App != null)
            {
                OnUnboundSecretTyped?.Invoke(use, page.Host, page.App);
                return;
            }

            var accounts = FindAccounts(use.ServiceKey)
                .Where(a => use.Username == null || string.Equals(a.Username, use.Username, StringComparison.OrdinalIgnoreCase)).ToList();
            // No account, or several: the registry's own error says so better than a refusal here.
            if (accounts.Count != 1) return;

            string forApp = !page.WindowUnknown ? ""
                : $" If you are typing into an application's own window and not the browser, bring {use.ServiceKey}'s site to the front in the browser, focus the application's window again and retry.";
            // ArgumentException, because the adapter reads any other type as a broken desktop.
            if (page.Host == null)
                throw new ArgumentException(
                    $"SECRET_HOST_GATE: {use.Token} was not typed, because the web page this call would type into could not be identified. "
                    + $"Run browser op:inspect mode=tabs, bring the {use.ServiceKey} tab to the front (or pass the tabIndex it lists), then retry the same call." + forApp);
            switch (LoginSitePolicy.MatchHost(use.ServiceKey, accounts[0].Notes, page.Host))
            {
                case LoginSitePolicy.Match.OwnSite: return;
                case LoginSitePolicy.Match.NotedSite: OnUnboundSecretTyped?.Invoke(use, page.Host, null); return;
            }
            throw new ArgumentException($"SECRET_HOST_GATE: {use.Token} was not typed. It is the login for {use.ServiceKey}, and this call would type it on {page.Host}. "
                + LoginSitePolicy.WayForward(accounts[0], page.Host, $"accountID={accounts[0].AccountID}") + forApp);
        }
    }
}
