using Newtonsoft.Json.Linq;
using Omnipotent.Services.AccountRegistry;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.Demiurge;

/// <summary>Here for the fake desktop: a login typed into an application never reaches the page behind it.</summary>
public partial class ComputerUseReliabilityTests
{
    [Theory]
    [InlineData("steam.Steam", false)]
    [InlineData("xterm.XTerm", true)]           // no browser window is listed, so the helper takes the largest for it
    public async Task ALoginTypedIntoAnApplication_IsNeverEnteredIntoThePageBehindIt(string window, bool browserActive)
    {
        await using var vnc = await FakeRfbServer.StartAsync();
        var (helper, adapter) = LoginDesktop(vnc, window, "https://evil.example/", browserActive);

        var result = await adapter.ExecuteAsync("computer_type", "{\"text\":\"{account:steampowered.com/password}\"}");

        Assert.True(result.Success, result.Text);
        Assert.Contains("application window in front", result.Text);
        Assert.NotEmpty(vnc.Keys);
        Assert.DoesNotContain("cdp", helper.Modes);
        Assert.DoesNotContain("receipt", helper.Modes);
    }

    [Fact]
    public async Task ALoginWhosePagePassedTheCheck_IsStillReEntered()
    {
        await using var vnc = await FakeRfbServer.StartAsync();
        var (helper, adapter) = LoginDesktop(vnc, "chromium.Chromium", "https://store.steampowered.com/login", browserActive: false);

        var result = await adapter.ExecuteAsync("computer_type", "{\"text\":\"{account:steampowered.com/password}\"}");

        Assert.True(result.Success, result.Text);
        Assert.Contains("cdp", helper.Modes);
    }

    private static (HelperStub Helper, ContainerToolAdapter Adapter) LoginDesktop(FakeRfbServer vnc, string window, string page, bool browserActive)
    {
        var helper = new HelperStub()
            .On("preflight", _ => Preflight(focusKind: "editable", url: page, browserActive: browserActive))
            .On("receipt", _ => Receipt("{\"keys\":0,\"inputs\":0}", "{\"landed\":false,\"connected\":true,\"stillFocused\":true}"))
            .On("cdp", _ => "{\"ok\":true,\"action\":\"type\",\"typed\":{\"landed\":true}}");
        ContainerToolAdapter? adapter = null;
        var secrets = new StewardSecretResolver("computer_type", new JObject())
        {
            IsVaultSecret = _ => false,
            ResolveVault = value => value,
            ResolveAccounts = _ => "correct-horse-battery",
            FindAccounts = _ => new[] { new RegisteredAccount { ServiceKey = "steampowered.com", Username = "me" } },
            ReadTabs = () => Task.FromResult<List<StewardSensitiveInputPolicy.BrowserTab>?>(new() { new("T", page, true) }),
            ReadFrontWindow = () => Task.FromResult<string?>(window),
            OnUnboundSecretTyped = (_, _, app) => adapter!.SecretIsForApplication |= app != null,
        };
        adapter = helper.Adapter(vnc, out _, resolveSecrets: text => secrets.ResolveAsync(text).GetAwaiter().GetResult());
        return (helper, adapter);
    }
}
