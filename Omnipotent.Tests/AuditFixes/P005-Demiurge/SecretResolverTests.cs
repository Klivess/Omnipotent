using Newtonsoft.Json.Linq;
using Omnipotent.Services.AccountRegistry;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.AuditFixes.P005_Demiurge;

public sealed class SecretResolverTests : IDisposable
{
    private const string OwnTab = "{\"id\":\"own\",\"url\":\"https://www.paypal.com/signin\",\"active\":true}";
    private const string OtherTab = "{\"id\":\"other\",\"url\":\"https://paypal.example.net/signin\",\"active\":false}";

    private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-p005-secrets", Guid.NewGuid().ToString("N"));
    private readonly AccountRegistryStore registry;
    private readonly List<(string Token, string? Host)> noted = new();
    private readonly Dictionary<string, string> vault = new() { ["card_cvv"] = "123" };
    private int tabReads;

    public SecretResolverTests()
    {
        Directory.CreateDirectory(root);
        registry = new AccountRegistryStore(_ => { }, Path.Combine(root, "accounts.json"), Path.Combine(root, "root.key"));
    }

    private RegisteredAccount Register(string service, string secret = "hunter2") =>
        registry.Register(service, "me", null, new Dictionary<string, string> { ["password"] = secret }, null, "commander", "steward:p1", false, null).Account!;

    private Task<string> Resolve(string tool, string args, string text, string? tabs) =>
        new StewardSecretResolver(tool, JObject.Parse(args))
        {
            IsVaultSecret = vault.ContainsKey,
            ResolveVault = value => vault.Aggregate(value, (filled, secret) => filled.Replace("{" + secret.Key + "}", secret.Value)),
            ResolveAccounts = value => registry.ResolveAccountPlaceholders(value, "steward:p1"),
            FindAccounts = service => registry.List(service),
            ReadTabs = () => { tabReads++; return Task.FromResult(StewardSensitiveInputPolicy.ParseTabs(tabs)); },
            ReadFrontWindow = () => Task.FromResult<string?>("chromium.Chromium"),
            OnUnboundSecretTyped = (use, host, app) => noted.Add((use.Token, host)),
        }.ResolveAsync(text);

    [Fact]
    public async Task ALogin_IsTypedOnItsOwnSite()
    {
        Register("paypal.com");
        Assert.Equal("hunter2", await Resolve("computer_type", "{}", "{account:paypal.com/password}", $"[{OwnTab},{OtherTab}]"));
        Assert.Empty(noted);
    }

    [Fact]
    public async Task ALogin_IsRefusedWhenTabIndexPointsAtAnotherSite_ThoughTheTabInFrontIsItsOwn()
    {
        Register("paypal.com");
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => Resolve("computer_browser_action",
            "{\"op\":\"fill\",\"tabIndex\":1}", "{account:paypal.com/password}", $"[{OwnTab},{OtherTab}]"));
        Assert.Contains("paypal.com", refused.Message);
        Assert.Contains("paypal.example.net", refused.Message);
        Assert.Contains("computer_navigate", refused.Message);
        Assert.DoesNotContain("Klives", refused.Message);
        Assert.DoesNotContain("hunter2", refused.Message);
    }

    [Theory]
    [InlineData("{\"op\":\"fill\",\"tabIndex\":9}", "[" + OwnTab + "]")]
    [InlineData("{\"op\":\"fill\"}", null)]
    public async Task APageThatCannotBeIdentified_IsARetryableRefusal(string args, string? tabs)
    {
        Register("paypal.com");
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => Resolve("computer_browser_action", args, "{account:paypal.com/password}", tabs));
        Assert.Contains("retry", refused.Message);
        Assert.Contains("mode=tabs", refused.Message);
    }

    [Fact]
    public async Task ASolverKey_StillResolvesWhileAnUnrelatedPageIsOpen()
    {
        Register("capsolver", "CAP-KEY");
        Assert.Equal("CAP-KEY", await Resolve("computer_browser_action", "{\"op\":\"solve_challenge\"}",
            "{account:capsolver/password}", $"[{OwnTab}]"));
        Assert.Equal(0, tabReads);
    }

    [Fact]
    public async Task ABareName_WorksOnItsDotCom_AndOnTheSiteInItsNotes()
    {
        Register("paypal");
        Assert.Equal("hunter2", await Resolve("computer_type", "{}", "{account:paypal/password}", $"[{OwnTab}]"));

        var account = Register("ourforum", "forum-pass");
        const string forum = "[{\"id\":\"f\",\"url\":\"https://login.talk.example.org/\",\"active\":true}]";
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => Resolve("computer_type", "{}", "{account:ourforum/password}", forum));
        Assert.Contains(account.AccountID, refused.Message);
        Assert.Contains("site: ", refused.Message);

        registry.UpdateNotes(account.AccountID, "Made in March. site: example.org");
        Assert.Equal("forum-pass", await Resolve("computer_type", "{}", "{account:ourforum/password}", forum));
        Assert.Equal(("{account:ourforum/password}", "login.talk.example.org"), Assert.Single(noted));
    }

    [Fact]
    public async Task ANoteAdmitsAnotherSite_AlsoForALoginThatNamesItsDomain_AndTheUseIsRecorded()
    {
        var account = Register("paypal.com");
        string front = "[" + OtherTab.Replace("false", "true") + "]";
        await Assert.ThrowsAsync<ArgumentException>(() => Resolve("computer_type", "{}", "{account:paypal.com/password}", front));
        registry.UpdateNotes(account.AccountID, "site: paypal.example.net");
        Assert.Equal("hunter2", await Resolve("computer_type", "{}", "{account:paypal.com/password}", front));
        Assert.Equal(("{account:paypal.com/password}", "paypal.example.net"), Assert.Single(noted));
    }

    [Theory]
    [InlineData("[" + OwnTab + "]", "www.paypal.com")]
    [InlineData(null, null)]
    public async Task AVaultSecret_IsTypedAndRecorded_NeverRefused(string? tabs, string? host)
    {
        Assert.Equal("123", await Resolve("computer_type", "{}", "{card_cvv}", tabs));
        Assert.Equal(("{card_cvv}", host), Assert.Single(noted));
    }

    [Theory]
    [InlineData("{x}", "{account:paypal.com/password}")]
    [InlineData("{account:paypal.com/{x}}", "password")]
    [InlineData("{account:{x}/password}", "paypal.com")]
    [InlineData("{{x}", "account:paypal.com/password}")]
    public async Task AVaultValueThatMakesUpAnAccountToken_IsHeldToTheAccountsSite(string text, string value)
    {
        Register("paypal.com");
        vault["x"] = value;
        Assert.Equal("hunter2", await Resolve("computer_type", "{}", text, $"[{OwnTab}]"));
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => Resolve("computer_type", "{}", text, "[" + OtherTab.Replace("false", "true") + "]"));
        Assert.Contains("paypal.example.net", refused.Message);
        Assert.DoesNotContain("hunter2", refused.Message);
        // The solver never types into the page, so its keys may come from the vault as before.
        Assert.Equal("hunter2", await Resolve("computer_browser_action", "{\"op\":\"solve_challenge\"}", text, null));
    }

    [Fact]
    public async Task ABrokenTokenFromTheVault_DoesNotRepeatTheVaultsValue()
    {
        Register("paypal.com");
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => Resolve("computer_type", "{}", "{account:paypal.com/{card_cvv}}", $"[{OwnTab}]"));
        Assert.DoesNotContain("123", refused.Message);
        refused = await Assert.ThrowsAsync<ArgumentException>(() => Resolve("computer_type", "{}", "{account:paypal.com/{card_cvv}}", "[" + OtherTab.Replace("false", "true") + "]"));
        Assert.DoesNotContain("123", refused.Message);
    }

    [Fact]
    public async Task AnUnknownAccount_KeepsTheRegistrysOwnError()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Resolve("computer_type", "{}", "{account:nowhere.com/password}", $"[{OwnTab}]"));
        Assert.Contains("account_register", error.Message);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
