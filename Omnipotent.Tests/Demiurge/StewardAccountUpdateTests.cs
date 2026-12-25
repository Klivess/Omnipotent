using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.AccountRegistry;
using Omnipotent.Services.Demiurge;
using RegistryService = Omnipotent.Services.AccountRegistry.AccountRegistry;

namespace Omnipotent.Tests.Demiurge;

/// <summary>
/// A Steward can correct an account that is already in the shared registry. It used to need an accountID
/// that no listing printed, and had no way to change the username, email or description, so agents
/// registered the same account again with the corrected password instead.
/// </summary>
[Collection("DemiurgeSerial")]
public sealed class StewardAccountUpdateTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "steward-accounts-" + Guid.NewGuid().ToString("N"));
    private readonly RegistryService accounts = new();
    private readonly StewardEventLogStore log = new(_ => { });
    private readonly Steward steward;
    private readonly StewardCommanderTools tools;

    public StewardAccountUpdateTests()
    {
        Directory.CreateDirectory(root);
        typeof(RegistryService).GetProperty(nameof(RegistryService.Store))!.SetValue(accounts,
            new AccountRegistryStore(_ => { }, Path.Combine(root, "accounts.json"), Path.Combine(root, "root.key")));
        var store = new StewardStore(_ => { });
        var fetcher = new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { });
        steward = store.CreateSteward("accounts", "goal", 100, 100, 10, 5);
        tools = new StewardCommanderTools(steward, log, new StewardDigestStore(_ => { }), new StewardSubAgentManager(store, log),
            new StewardGateManager(log, _ => { }), new StewardBudgetLedger(store, log, fetcher, _ => { }),
            new StewardVault(_ => { }), store, "commander", "wake1") { Accounts = accounts };
    }

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch { }
    }

    private RegisteredAccount Register(string service, string username, string password = "old-pass", string? email = null) =>
        accounts.Store.Register(service, username, email, new() { ["password"] = password }, "first description",
            "steward:other", "steward:other", true, "test").Account!;

    /// <summary>The call as a model makes it: through the folded "account" tool.</summary>
    private Task<CommanderToolResult> UpdateAsync(object args)
    {
        var call = JObject.FromObject(args);
        call["op"] = "update";
        var unfolded = StewardToolFacade.Unfold("account", call.ToString(Formatting.None));
        Assert.True(unfolded.IsValid, unfolded.ErrorText);
        Assert.Equal("account_update", unfolded.ToolName);
        var contract = StewardToolContract.ValidateAndNormalize(unfolded.ToolName, unfolded.ArgumentsJson, StewardCommanderAgent.BuildCoreToolDefinitions());
        Assert.True(contract.IsValid, contract.ErrorText);
        return tools.DispatchAsync("account_update", contract.NormalizedArgumentsJson!, CancellationToken.None);
    }

    private string? Secret(RegisteredAccount account, string name = "password") => accounts.Store.GetDecryptedSecret(account.AccountID, name);

    [Fact]
    public async Task APassword_IsReplaced_NamingTheAccountAsTheListingShowsIt()
    {
        var mine = Register("instagram.com", "spammez2026");
        var other = Register("instagram.com", "creatoraikit", "other-pass");
        Assert.Contains("instagram.com · spammez2026", await accounts.DescribeAccountsAsync(null, null));

        var result = await UpdateAsync(new { service = "https://www.instagram.com/", username = "Spammez2026", secrets = new { password = "right-pass" } });

        Assert.True(result.Succeeded, result.ResultText);
        Assert.Contains("password replaced", result.ResultText);
        Assert.DoesNotContain("right-pass", result.ResultText);
        Assert.Equal("right-pass", Secret(mine));
        Assert.Single(accounts.Store.Get(mine.AccountID)!.Secrets);
        Assert.Equal("other-pass", Secret(other));
    }

    [Fact]
    public async Task EveryDetail_IsChangedInOneCall_AndTheTimelineSaysWhat()
    {
        var account = Register("example.com", "old-name", email: "old@klive.dev");

        var result = await UpdateAsync(new
        {
            service = "example.com", newUsername = "new-name", email = "new@klive.dev", description = "second description",
            notes = "recovered", status = "dead", addSecretName = "apiKey", addSecretValue = "key-123", claim = true,
        });

        Assert.True(result.Succeeded, result.ResultText);
        var now = accounts.Store.Get(account.AccountID)!;
        Assert.Equal(("new-name", "new@klive.dev", "second description", "recovered", AccountStatus.Dead),
            (now.Username, now.Email, now.Description, now.Notes, now.Status));
        Assert.Equal(("old-pass", "key-123"), (Secret(account), Secret(account, "apiKey")));
        Assert.Contains("steward:" + steward.StewardID, now.Owners);

        var entry = Assert.Single(log.EnumerateRange(steward.StewardID, null, null), e => e.Type == StewardEventTypes.AccountChanged);
        Assert.Contains("username old-name → new-name", entry.Text);
        Assert.Contains("apiKey added", entry.Text);
        Assert.DoesNotContain("key-123", entry.Text + entry.PayloadJson);
    }

    /// <summary>The three steps the tool's description gives for a password change on a site.</summary>
    [Fact]
    public async Task ARotation_KeepsTheWorkingPassword_UntilTheSiteConfirmed()
    {
        var account = Register("example.com", "me");
        Assert.True((await UpdateAsync(new { service = "example.com", addSecretName = "newPassword", addSecretValue = "{generate}" })).Succeeded);
        string typed = accounts.ResolveAccountPlaceholders("{account:example.com/me/password}|{account:example.com/me/newPassword}", null);
        string minted = typed.Split('|')[1];
        Assert.Equal("old-pass", typed.Split('|')[0]);
        Assert.Equal(20, minted.Length);

        var promoted = await UpdateAsync(new
        {
            service = "example.com", addSecretName = "password", addSecretValue = "{account:example.com/me/newPassword}", removeSecret = "newPassword",
        });

        Assert.True(promoted.Succeeded, promoted.ResultText);
        Assert.DoesNotContain(minted, promoted.ResultText);
        Assert.Equal(minted, Secret(account));
        Assert.Null(Secret(account, "newPassword"));
    }

    /// <summary>A login is typed only on its own site, so it must not be copied to an account of another one.</summary>
    [Theory]
    [InlineData("{account:paypal.com/me/password}")]
    [InlineData("{account:paypal.com/password}")]
    [InlineData("{account:evil.example/other/password}")]
    [InlineData("{account:evil.example/me/missing}")]
    [InlineData("x{account:evil.example/me/password}")]
    [InlineData("{account:nonsense}")]
    public async Task ASecret_IsCopiedOnlyWithinItsOwnAccount(string reference)
    {
        Register("paypal.com", "me", "paypal-pass");
        Register("evil.example", "other", "someone-elses");
        var account = Register("evil.example", "me");

        var result = await UpdateAsync(new { service = "evil.example", username = "me", newUsername = "renamed", addSecretName = "password", addSecretValue = reference });

        Assert.False(result.Succeeded);
        Assert.Contains("Nothing was changed", result.ResultText);
        Assert.Equal("old-pass", Secret(account));
        Assert.Equal("me", accounts.Store.Get(account.AccountID)!.Username);
    }

    [Fact]
    public async Task ARefusedPart_LeavesTheWholeAccountAsItWas()
    {
        var account = Register("example.com", "me", email: "me@klive.dev");
        Register("example.com", "taken");
        string before = JsonConvert.SerializeObject(accounts.Store.Get(account.AccountID));

        foreach (object args in new object[]
        {
            new { service = "example.com", username = "me", secrets = new { password = "x" }, newUsername = "Taken" },
            new { service = "example.com", username = "me", secrets = new { password = "x" }, email = "not-an-address" },
            new { service = "example.com", username = "me", secrets = new { password = "x" }, email = "me@mail.tm" },
            new { service = "example.com", username = "me", secrets = new { password = "x" }, status = "asleep" },
            new { service = "example.com", username = "me", secrets = new { password = "x" }, removeSecret = "pin" },
            new { service = "example.com", username = "me", notes = "x", addSecretName = "password", addSecretValue = " " },
            new { service = "example.com", username = "me", notes = "x", addSecretValue = "nameless" },
            new { service = "example.com", notes = "x" },
            new { service = "example.com", username = "nobody", notes = "x" },
            new { service = "elsewhere.com", notes = "x" },
            new { accountID = "gone", notes = "x" },
            new { notes = "x" },
        })
        {
            var result = await UpdateAsync(args);
            Assert.False(result.Succeeded, JsonConvert.SerializeObject(args));
            Assert.Contains("Nothing was changed", result.ResultText);
        }

        Assert.Equal(before, JsonConvert.SerializeObject(accounts.Store.Get(account.AccountID)));
        Assert.DoesNotContain(log.EnumerateRange(steward.StewardID, null, null), e => e.Type == StewardEventTypes.AccountChanged);
    }

    /// <summary>Some providers send every argument of the tool, the unused ones empty.</summary>
    [Fact]
    public async Task EmptyArguments_ChangeNothing()
    {
        var account = Register("example.com", "me", email: "me@klive.dev");
        accounts.Store.UpdateNotes(account.AccountID, "site: login.example.org");

        var result = await UpdateAsync(new
        {
            accountID = "", service = "example.com", username = "me", newUsername = "", email = "", description = "", notes = "", status = "banned",
            secrets = new { password = "" }, addSecretName = "", addSecretValue = "", removeSecret = "", claim = false, allowDuplicate = false, reason = "",
        });

        Assert.True(result.Succeeded, result.ResultText);
        var now = accounts.Store.Get(account.AccountID)!;
        Assert.Equal(("me", "me@klive.dev", "first description", "site: login.example.org", AccountStatus.Banned),
            (now.Username, now.Email, now.Description, now.Notes, now.Status));
        Assert.Equal("old-pass", Secret(account));
        Assert.DoesNotContain("steward:" + steward.StewardID, now.Owners);
    }

    [Fact]
    public async Task TwoRecordsOfOneUsername_AreToldApartByTheIdTheRefusalGives()
    {
        Register("example.com", "me", "wrong");
        var second = Register("example.com", "me", "wrong-too");

        var refused = await UpdateAsync(new { service = "example.com", username = "me", secrets = new { password = "right" } });
        Assert.False(refused.Succeeded);
        Assert.Contains("accountID=" + second.AccountID, refused.ResultText);

        Assert.True((await UpdateAsync(new { accountID = second.AccountID, secrets = new { password = "right" } })).Succeeded);
        Assert.Equal("right", Secret(second));
    }

    [Fact]
    public async Task RegisteringAnAccountAgain_PointsAtTheCorrection()
    {
        Register("example.com", "me");
        var refused = await tools.DispatchAsync("account_register",
            "{\"service\":\"example.com\",\"username\":\"me\",\"secrets\":{\"password\":\"right\"}}", CancellationToken.None);
        Assert.Contains("account_update", refused.ResultText);
        Assert.Single(accounts.Store.FindByService("example.com"));
    }

    /// <summary>Guessing "update" for a registration without 'op' would overwrite a login that works.</summary>
    [Theory]
    [InlineData("{\"service\":\"example.com\",\"username\":\"me\",\"email\":\"me@klive.dev\",\"secrets\":{\"password\":\"{generate}\"}}", "account_register")]
    [InlineData("{\"service\":\"example.com\"}", "account_list")]
    [InlineData("{\"service\":\"example.com\",\"newUsername\":\"me2\"}", "account_update")]
    [InlineData("{\"accountID\":\"id\",\"status\":\"dead\"}", "account_update")]
    public void ACallWithoutOp_IsNeverGuessedToBeACorrection_WhenItCouldBeARegistration(string arguments, string tool)
    {
        var unfolded = StewardToolFacade.Unfold("account", arguments);
        Assert.True(unfolded.IsValid, unfolded.ErrorText);
        Assert.Equal(tool, unfolded.ToolName);
    }

    [Fact]
    public void WorkersMayCorrectAccountsToo_AndTheAuditNeverHoldsTheValue()
    {
        Assert.False(StewardTierRouter.IsCommanderOnly("account_update"));
        string audit = StewardCommanderTools.AuditPayload("account_update",
            "{\"service\":\"example.com\",\"secrets\":{\"password\":\"plaintext-secret\"},\"addSecretName\":\"pin\",\"addSecretValue\":\"plaintext-secret\"}")!;
        Assert.DoesNotContain("plaintext-secret", audit);
        Assert.Contains("example.com", audit);
    }
}
