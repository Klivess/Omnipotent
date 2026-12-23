using Newtonsoft.Json.Linq;
using Omnipotent.Services.AccountRegistry;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;
using Omnipotent.Services.KliveAgent;

namespace Omnipotent.Tests.Demiurge;

/// <summary>Here for the fake desktop: two browser windows are open, and the field the helper looked at is not
/// always on the page whose site was checked.</summary>
public partial class ComputerUseReliabilityTests
{
    private const string Popup = "https://accounts.google.com/signin", Opener = "https://shop.example/login";

    [Theory]
    [InlineData(false, "editable")]
    [InlineData(false, "other")]     // the button that opened the popup; no reason to refuse the typing
    [InlineData(true, "editable")]
    [InlineData(true, "other")]
    public async Task ALoginLostInThePopup_IsNeverEnteredIntoThePageThatOpenedIt(bool kliveAgent, string openerFocus)
    {
        await using var vnc = await FakeRfbServer.StartAsync();
        var (helper, adapter) = TwoWindows(vnc, kliveAgent, checkedTab: "popup", openerFocus);

        var result = await adapter.ExecuteAsync("computer_type", "{\"text\":\"{account:google.com/password}\"}");

        Assert.True(result.Success, result.Text);
        Assert.NotEmpty(vnc.Keys);
        Assert.DoesNotContain("cdp", helper.Modes);
        Assert.DoesNotContain("receipt", helper.Modes);
        Assert.Contains("op=fill", result.Text);
        Assert.DoesNotContain("verified", result.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALoginLostOnTheCheckedPage_IsEnteredThereAgain(bool kliveAgent)
    {
        await using var vnc = await FakeRfbServer.StartAsync();
        var (helper, adapter) = TwoWindows(vnc, kliveAgent, checkedTab: "T", "editable");

        var result = await adapter.ExecuteAsync("computer_type", "{\"text\":\"{account:google.com/password}\"}");

        Assert.True(result.Success, result.Text);
        Assert.Contains("cdp", helper.Modes);
        Assert.Contains("re-entered", result.Text);
    }

    [Fact]
    public async Task OrdinaryText_IsStillReEntered()
    {
        await using var vnc = await FakeRfbServer.StartAsync();
        var (helper, adapter) = TwoWindows(vnc, kliveAgent: false, checkedTab: "popup", "editable");

        var result = await adapter.ExecuteAsync("computer_type", "{\"text\":\"me@example.com\"}");

        Assert.True(result.Success, result.Text);
        Assert.Contains("cdp", helper.Modes);
    }

    /// <summary>The preflight always reports tab "T". The Google page is <paramref name="checkedTab"/>, in front.</summary>
    private static (HelperStub Helper, ContainerToolAdapter Adapter) TwoWindows(FakeRfbServer vnc, bool kliveAgent, string checkedTab, string focus)
    {
        string other = checkedTab == "T" ? "opener" : "T";
        var helper = new HelperStub()
            .On("getactivewindow", _ => "active-id=16\n  id=0x00000010 desktop=0 x=0 y=0 w=320 h=200 class=chromium.Chromium title=Sign in")
            .On("tabs", _ => new JArray(
                new JObject { ["index"] = 0, ["id"] = checkedTab, ["url"] = Popup, ["active"] = true },
                new JObject { ["index"] = 1, ["id"] = other, ["url"] = Opener, ["active"] = false }).ToString())
            .On("preflight", _ => Preflight(focusKind: focus, url: checkedTab == "T" ? Popup : Opener))
            .On("receipt", _ => Receipt("{\"keys\":0,\"inputs\":0}", "{\"landed\":false,\"connected\":true,\"stillFocused\":true}"))
            .On("cdp", _ => "{\"ok\":true,\"action\":\"type\",\"typed\":{\"landed\":true}}");
        var account = new RegisteredAccount { ServiceKey = "google.com", Username = "me" };
        ContainerToolAdapter? adapter = null;
        var steward = new StewardSecretResolver("computer_type", new JObject())
        {
            IsVaultSecret = _ => false,
            ResolveVault = value => value,
            ResolveAccounts = _ => "correct-horse-battery",
            FindAccounts = _ => new[] { account },
            ReadTabs = async () => StewardSensitiveInputPolicy.ParseTabs((await adapter!.ExecuteAsync("computer_browser_inspect", "{\"mode\":\"tabs\"}")).Text),
            ReadFrontWindow = async () => FrontWindow.ClassOf((await adapter!.ExecuteAsync("computer_window_state", "{}")).Text),
            OnPageChecked = tabID => adapter!.SecretCheckedTabID = tabID,
        };
        Task<string> Resolve(string text) => !kliveAgent ? steward.ResolveAsync(text)
            : KliveAgentComputer.ResolveForDestinationAsync(text, _ => false,
                () => KliveAgentComputer.ProbeTypingDestinationAsync(adapter, KliveAgentComputer.TypingDestination("computer_type", "{}", null)!, CancellationToken.None),
                Task.FromResult, _ => "correct-horse-battery", _ => new[] { account });
        adapter = helper.Adapter(vnc, out _, resolveSecrets: text => Task.Run(() => Resolve(text)).GetAwaiter().GetResult());
        return (helper, adapter);
    }
}
