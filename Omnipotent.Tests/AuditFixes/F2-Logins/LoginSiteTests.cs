using Newtonsoft.Json.Linq;
using Omnipotent.Services.AccountRegistry;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.HostControl;
using Omnipotent.Services.KliveAgent;

namespace Omnipotent.Tests.AuditFixes.F2Logins;

/// <summary>One rule decides where a login may be typed, for the Stewards, KliveAgent and the host desktop.</summary>
public sealed class LoginSiteTests
{
    [Theory]
    [InlineData("google.com", "accounts.google.com", true)]
    [InlineData("google.com", "mail.google.com", true)]
    [InlineData("google.com", "docs.google.com", false)]     // anyone's form
    [InlineData("google.com", "script.google.com", false)]
    [InlineData("google.com", "sites.google.com", false)]
    [InlineData("microsoft.com", "login.microsoftonline.com", true)]
    [InlineData("microsoft", "login.live.com", true)]
    [InlineData("microsoft.com", "portal.azure.com", true)]
    [InlineData("microsoft.com", "www.office.com", true)]
    [InlineData("microsoft.com", "account.microsoft.com", true)]
    [InlineData("outlook.com", "login.live.com", true)]
    [InlineData("microsoft.com", "forms.office.com", false)] // anyone's form
    [InlineData("outlook.com", "forms.office.com", false)]
    [InlineData("microsoft", "forms.microsoft.com", false)]
    [InlineData("microsoft.com", "customervoice.microsoft.com", false)]
    [InlineData("microsoft.com", "evil.eastus.cloudapp.azure.com", false)]
    [InlineData("outlook.com", "evil.eastus.cloudapp.azure.com", false)]
    [InlineData("azure", "evil.azurewebsites.net", false)]
    [InlineData("atlassian.com", "evil.atlassian.net", false)]
    [InlineData("atlassian.net", "evil.atlassian.net", false)]
    [InlineData("me.atlassian.net", "evil.atlassian.net", false)]
    [InlineData("me.atlassian.net", "me.atlassian.net", true)]
    [InlineData("me.atlassian.net", "id.atlassian.com", true)]
    [InlineData("me.tumblr.com", "www.tumblr.com", true)]
    [InlineData("tumblr.com", "evil.tumblr.com", false)]
    [InlineData("a.us.auth0.com", "b.us.auth0.com", false)]
    [InlineData("auth0.com", "evil.us.auth0.com", false)]
    [InlineData("fiverr", "www.fiverr.com", true)]
    [InlineData("etsy", "www.etsy.com", true)]
    [InlineData("fiverr", "fiverr.example.net", false)]
    [InlineData("twitch", "www.twitch.tv", true)]
    [InlineData("steam", "steamcommunity.com", true)]
    [InlineData("localhost:3000", "localhost", true)]
    [InlineData("shop.co.uk", "other.co.uk", false)]
    public async Task EveryDesktopAgrees(string service, string host, bool allowed)
    {
        var account = new RegisteredAccount { ServiceKey = service, Username = "me" };
        string text = $"{{account:{service}/password}}";
        // {account:localhost:3000/..} and the like are looked up by the test, not by the registry.
        Assert.Equal(allowed, LoginSitePolicy.AccountMatchesHost(service, null, host));
        Assert.Equal(allowed, HostSecretPolicy.Refusal(text, new() { host }, _ => new[] { account }) == null);
        Assert.Equal(allowed, await Types(() => OnContainer(account, text, host)));
        Assert.Equal(allowed, await Types(() => OnKliveAgentsDesktop(account, text, host)));
    }

    /// <summary>Whatever was refused can be typed after the agent did what the refusal says.</summary>
    [Theory]
    [InlineData("ourforum", null, "talk.example.org")]
    [InlineData("ourforum", "made in March", "talk.example.org")]
    [InlineData("minecraft.net", null, "login.live.com")]
    [InlineData("shop.example", "site: old.example", "intranet")]
    public async Task ARefusalNamesAWayOut_ThatWorksOnEveryDesktop(string service, string? notes, string host)
    {
        var account = new RegisteredAccount { ServiceKey = service, Username = "me", Notes = notes };
        string text = $"{{account:{service}/password}}";
        string byID = (await Assert.ThrowsAsync<ArgumentException>(() => OnContainer(account, text, host))).Message;
        string byName = (await Assert.ThrowsAsync<InvalidOperationException>(() => OnKliveAgentsDesktop(account, text, host))).Message;
        string onHost = HostSecretPolicy.Refusal(text, new() { host }, _ => new[] { account })!;
        Assert.Contains($"account_update accountID={account.AccountID} notes=\"site: <domain>", byID);
        foreach (string refusal in new[] { byName, onHost })
            Assert.Contains($"account_update service=\"{service}\" username=\"me\" notes=\"site: <domain>", refusal);
        foreach (string refusal in new[] { byID, byName, onHost })
        {
            Assert.DoesNotContain("Klives", refusal);
            if (notes != null) Assert.Contains("; " + notes + "\"", refusal); // the note replaces the notes
        }

        account.Notes = $"site: {LoginSitePolicy.SiteOf(host)}; {notes}";
        Assert.Equal("pw", await OnContainer(account, text, host));
        Assert.Equal("pw", await OnKliveAgentsDesktop(account, text, host));
        Assert.Null(HostSecretPolicy.Refusal(text, new() { host }, _ => new[] { account }));
        Assert.False(LoginSitePolicy.AccountMatchesHost(service, account.Notes, "evil.example.net"));
    }

    [Fact]
    public async Task KliveAgentsNotedSite_IsReported_AndOwnSitesAreNot()
    {
        var account = new RegisteredAccount { ServiceKey = "ourforum", Username = "me", Notes = "site: example.org" };
        var used = new List<string>();
        await OnKliveAgentsDesktop(account, "{account:ourforum/password}", "ourforum.com", used);
        Assert.Empty(used);
        await OnKliveAgentsDesktop(account, "{account:ourforum/password}", "talk.example.org", used);
        Assert.Equal("ourforum on talk.example.org", Assert.Single(used));
    }

    [Theory]
    [InlineData("steam.Steam", "a", "steam")]
    [InlineData("xterm.XTerm", "a", "steam")]
    public async Task TypingIntoAnApplication_IsNotJudgedByTheBrowserTabBehindIt(string window, string openPage, string service)
    {
        var account = new RegisteredAccount { ServiceKey = service, Username = "me" };
        var used = new List<string?>();
        Assert.Equal("pw", await OnContainer(account, $"{{account:{service}/password}}", openPage + ".example.net", window, used));
        Assert.Equal(window, Assert.Single(used));
        // The browser's own window is judged by its page, and so is a fill, which never goes to a window.
        await Assert.ThrowsAsync<ArgumentException>(() => OnContainer(account, $"{{account:{service}/password}}", openPage + ".example.net", "chromium.Chromium"));
        await Assert.ThrowsAsync<ArgumentException>(() => OnContainer(account, $"{{account:{service}/password}}", openPage + ".example.net", window, null,
            "computer_browser_action", "{\"op\":\"fill\"}"));
    }

    [Fact]
    public async Task AWindowThatCannotBeRead_KeepsTheCheck_AndSaysHowAnApplicationIsSignedInTo()
    {
        var account = new RegisteredAccount { ServiceKey = "steam", Username = "me" };
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => OnContainer(account, "{account:steam/password}", "a.example.net", window: null));
        Assert.Contains("application's own window", refused.Message);
        refused = await Assert.ThrowsAsync<ArgumentException>(() => OnContainer(account, "{account:steam/password}", "a.example.net"));
        Assert.DoesNotContain("application's own window", refused.Message);
    }

    private static async Task<bool> Types(Func<Task<string>> type)
    {
        try { return await type() == "pw"; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }

    private static Task<string> OnContainer(RegisteredAccount account, string text, string host, string? window = "chromium.Chromium",
        List<string?>? used = null, string tool = "computer_type", string args = "{}") =>
        new StewardSecretResolver(tool, JObject.Parse(args))
        {
            IsVaultSecret = _ => false,
            ResolveVault = value => value,
            ResolveAccounts = _ => "pw",
            FindAccounts = _ => new[] { account },
            ReadTabs = () => Task.FromResult<List<StewardSensitiveInputPolicy.BrowserTab>?>(new() { new("t", $"https://{host}/login", true) }),
            ReadFrontWindow = () => Task.FromResult(window),
            OnUnboundSecretTyped = (_, _, app) => used?.Add(app),
        }.ResolveAsync(text);

    private static Task<string> OnKliveAgentsDesktop(RegisteredAccount account, string text, string host, List<string>? used = null) =>
        KliveAgentComputer.ResolveForDestinationAsync(text, _ => false, () => Task.FromResult<(string?, string)>((host, host)),
            Task.FromResult, _ => "pw", _ => new[] { account }, (a, on) => used?.Add($"{a.ServiceKey} on {on}"));
}
