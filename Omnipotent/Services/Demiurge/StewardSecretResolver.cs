using Newtonsoft.Json.Linq;
using Omnipotent.Services.AccountRegistry;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Resolves the secret placeholders of one computer tool call. When the call types into a page, a
    /// stored login is only released on its account's own site: the page is read again at that moment,
    /// from the tab the call will really act on. Anywhere else the call fails with what the agent should
    /// do instead. Klives is never asked, and nothing is refused that the agent cannot put right.
    /// A Steward vault secret belongs to no site, so it is typed and written to the Steward's log.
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
        /// <summary>(token, host) of a vault secret, or of a login typed on a site taken from the account's notes.</summary>
        public Action<StewardSensitiveInputPolicy.SecretUse, string?>? OnUnboundSecretTyped { get; init; }

        private (bool Read, string? Host) page;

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
                page = (true, StewardSensitiveInputPolicy.HostOf(
                    StewardSensitiveInputPolicy.ActedTab(toolName, args, await ReadTabs())?.Url));
            if (use.ServiceKey == null)
            {
                OnUnboundSecretTyped?.Invoke(use, page.Host);
                return;
            }

            var accounts = FindAccounts(use.ServiceKey)
                .Where(a => use.Username == null || string.Equals(a.Username, use.Username, StringComparison.OrdinalIgnoreCase)).ToList();
            // No account, or several: the registry's own error says so better than a refusal here.
            if (accounts.Count != 1) return;

            // ArgumentException, because the adapter reads any other type as a broken desktop.
            if (page.Host == null)
                throw new ArgumentException(
                    $"SECRET_HOST_GATE: {use.Token} was not typed, because the web page this call would type into could not be identified. "
                    + $"Run browser op:inspect mode=tabs, bring the {use.ServiceKey} tab to the front (or pass the tabIndex it lists), then retry the same call.");
            string? noted = StewardSensitiveInputPolicy.NotedSite(accounts[0].Notes);
            if (StewardSensitiveInputPolicy.AccountMatchesHost(use.ServiceKey, page.Host))
                return;
            if (StewardSensitiveInputPolicy.AccountMatchesHost(use.ServiceKey, page.Host, noted))
            {
                OnUnboundSecretTyped?.Invoke(use, page.Host);
                return;
            }
            throw new ArgumentException(Refusal(use, accounts[0], noted, page.Host));
        }

        internal static string Refusal(StewardSensitiveInputPolicy.SecretUse use, RegisteredAccount account, string? noted, string host)
        {
            string start = $"SECRET_HOST_GATE: {use.Token} was not typed. It is the login for {noted ?? use.ServiceKey}, and this call would type it on {host}. ";
            if (use.ServiceKey!.Contains('.'))
                return start + $"Go to {use.ServiceKey} (computer_navigate) and sign in there. A page elsewhere that asks for this login is not to be trusted with it. "
                    + $"If {use.ServiceKey} really does sign in on {host}, use its password reset to set a new password and record that login "
                    + $"with account_register service={StewardSensitiveInputPolicy.SiteOf(host)}.";
            return start + $"Go to the service's own site if this is not it. If you know from the service itself (not from this page) that its real site is a different domain, "
                + $"record it once: account_update accountID={account.AccountID} with notes containing \"site: <domain>\""
                + (string.IsNullOrWhiteSpace(account.Notes) ? "" : " (notes are replaced, so repeat the existing ones)")
                + ", then retry. The login can then be typed on that domain too.";
        }
    }
}
