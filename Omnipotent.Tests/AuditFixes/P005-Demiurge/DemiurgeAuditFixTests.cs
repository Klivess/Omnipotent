using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.AuditFixes.P005_Demiurge;

public sealed class SensitiveInputPolicyTests
{
    [Theory]
    [InlineData("paypal.com", "www.paypal.com", true)]
    [InlineData("paypal.com", "paypal.com", true)]
    [InlineData("github.com", "gist.github.com", true)]
    [InlineData("paypal.com", "paypal.com.evil.io", false)]
    [InlineData("paypal.com", "evil-paypal.com", false)]
    [InlineData("paypal", "paypal.evil.com", false)]
    [InlineData("paypal", "www.paypal.com", false)]
    [InlineData("paypal.com", null, false)]
    public void StoredLogin_IsTypedWithoutAsking_OnlyOnItsOwnSite(string service, string? host, bool expected)
        => Assert.Equal(expected, StewardSensitiveInputPolicy.AccountMatchesHost(service, host));

    [Fact]
    public void FindsAccountAndVaultSecrets_InEveryTypingTool()
    {
        Func<string, bool> vault = name => name == "card_cvv";
        var typed = StewardSensitiveInputPolicy.FindSecretUses("computer_type",
            JObject.Parse("{\"text\":\"{account:www.PayPal.com/password} and {card_cvv} and {not_a_secret}\"}"), vault);
        Assert.Equal(2, typed.Count);
        Assert.Contains(typed, s => s.ServiceKey == "paypal.com");
        Assert.Contains(typed, s => s.Token == "{card_cvv}" && s.ServiceKey == null);

        var fill = StewardSensitiveInputPolicy.FindSecretUses("computer_browser_action",
            JObject.Parse("{\"op\":\"fill\",\"value\":\"{account:github.com/me/password}\"}"), vault);
        Assert.Equal("github.com", Assert.Single(fill).ServiceKey);

        var cdp = StewardSensitiveInputPolicy.FindSecretUses("computer_cdp",
            JObject.Parse("{\"action\":\"type\",\"text\":\"{card_cvv}\"}"), vault);
        Assert.Single(cdp);

        // A click carries no typed text, whatever its selector says.
        Assert.Empty(StewardSensitiveInputPolicy.FindSecretUses("computer_browser_action",
            JObject.Parse("{\"op\":\"click\",\"value\":\"{card_cvv}\"}"), vault));
    }

    [Theory]
    [InlineData("https://www.amazon.co.uk/gp/buy/spc/handlers/display.html", true)]
    [InlineData("https://shop.example.com/checkout/payment", true)]
    [InlineData("https://www.paypal.com/checkoutnow?token=x", true)]
    [InlineData("https://checkout.stripe.com/c/pay/cs_live", true)]
    [InlineData("https://example.com/account/billing", true)]
    [InlineData("https://www.amazon.co.uk/dp/B000", false)]
    [InlineData("https://news.example.com/articles/how-to-pay-less", false)]
    [InlineData(null, false)]
    public void CheckoutPages_AreRecognisedFromTheUrl(string? url, bool expected)
        => Assert.Equal(expected, StewardSensitiveInputPolicy.IsCheckoutUrl(url));

    [Theory]
    [InlineData("Place your order", true)]
    [InlineData("Buy now", true)]
    [InlineData("Pay", true)]
    [InlineData("Pay £12.99", true)]
    [InlineData("place-order-button", true)]
    [InlineData("Confirm and pay", true)]
    [InlineData("Add to basket", false)]
    [InlineData("PayPal", false)]
    [InlineData("Sign in", false)]
    public void PurchaseButtons_AreRecognisedFromTheirLabel(string label, bool expected)
        => Assert.Equal(expected, StewardSensitiveInputPolicy.IsPurchaseText(label));

    [Fact]
    public void PurchaseTarget_ComesFromSemanticClicksOnly()
    {
        Assert.Equal("Buy now", StewardSensitiveInputPolicy.PurchaseTarget("computer_browser_action",
            JObject.Parse("{\"op\":\"click\",\"name\":\"Buy now\"}")));
        Assert.Equal("Place order", StewardSensitiveInputPolicy.PurchaseTarget("computer_click_text",
            JObject.Parse("{\"text\":\"Place order\"}")));
        Assert.Null(StewardSensitiveInputPolicy.PurchaseTarget("computer_browser_action",
            JObject.Parse("{\"op\":\"fill\",\"name\":\"Buy now\"}")));
    }

    [Fact]
    public void CommitInput_IsClicksEnterAndScripts_NotTypingOrReading()
    {
        Assert.True(StewardSensitiveInputPolicy.IsCommitInput("computer_click", new JObject()));
        Assert.True(StewardSensitiveInputPolicy.IsCommitInput("computer_key", JObject.Parse("{\"key\":\"Return\"}")));
        Assert.True(StewardSensitiveInputPolicy.IsCommitInput("computer_cdp", JObject.Parse("{\"action\":\"send\",\"method\":\"Input.dispatchMouseEvent\"}")));
        Assert.False(StewardSensitiveInputPolicy.IsCommitInput("computer_cdp", JObject.Parse("{\"action\":\"send\",\"method\":\"Page.getLayoutMetrics\"}")));
        Assert.False(StewardSensitiveInputPolicy.IsCommitInput("computer_key", JObject.Parse("{\"key\":\"Tab\"}")));
        Assert.False(StewardSensitiveInputPolicy.IsCommitInput("computer_type", JObject.Parse("{\"text\":\"hello\"}")));
        Assert.False(StewardSensitiveInputPolicy.IsCommitInput("computer_screenshot", new JObject()));
    }

    [Fact]
    public void ActiveTab_IsReadFromBrowserState()
    {
        const string state = "{\"activeTabId\":\"b\",\"tabs\":[{\"id\":\"a\",\"url\":\"https://one.example\"},{\"id\":\"b\",\"url\":\"https://two.example/pay\"}]}";
        Assert.Equal("https://two.example/pay", StewardSensitiveInputPolicy.ActiveTabUrl(state));
        Assert.Null(StewardSensitiveInputPolicy.ActiveTabUrl("{\"tabs\":[{\"id\":\"a\",\"url\":\"https://one.example\"},{\"id\":\"b\",\"url\":\"https://two.example\"}]}"));
        Assert.Null(StewardSensitiveInputPolicy.ActiveTabUrl("not json"));
        Assert.Equal("two.example", StewardSensitiveInputPolicy.HostOf("https://TWO.example/pay"));
    }
}

public sealed class DemiurgeDecisionTests
{
    [Theory]
    [InlineData("Klives Approve: fine", true, true)]
    [InlineData("Klives Approve: ", true, true)]
    [InlineData("Klives Deny: not approved, wrong item", true, false)]
    [InlineData("Klives Discuss: approve only if under $20", true, false)]
    [InlineData("Klives Approve: quoted from an already-pending gate", false, false)]
    public void OnlyTheApproveDecision_LetsAGatedActionThrough(string text, bool succeeded, bool expected)
        => Assert.Equal(expected, Omnipotent.Services.Demiurge.Demiurge.IsGateApproved(
            new CommanderToolResult(text) { Succeeded = succeeded }));

    [Fact]
    public void KeepaliveCountsOnlyTheCommandersOwnOutcomes()
    {
        Assert.True(Omnipotent.Services.Demiurge.Demiurge.IsCommanderEvent(new StewardEvent { AgentID = "commander" }));
        Assert.True(Omnipotent.Services.Demiurge.Demiurge.IsCommanderEvent(new StewardEvent { AgentID = null }));
        Assert.False(Omnipotent.Services.Demiurge.Demiurge.IsCommanderEvent(new StewardEvent { AgentID = "a1b2c3d4e5f6" }));
    }

    [Fact]
    public void RuleRedelivery_SkipsAgentsItAlreadyReached()
    {
        var rule = new StewardDirective { Kind = StewardDirectiveKind.Rule };
        rule.Deliveries.Add(new StewardDirectiveDelivery { AgentID = "Commander", WakeID = "w" });
        Assert.True(Omnipotent.Services.Demiurge.Demiurge.WasDeliveredTo(rule, "commander"));
        Assert.False(Omnipotent.Services.Demiurge.Demiurge.WasDeliveredTo(rule, "worker1"));
    }

    [Fact]
    public void DiscordStimuli_AreLimitedPerChannel()
    {
        var limiter = new Omnipotent.Services.Demiurge.Demiurge.SlidingWindowLimiter(3, TimeSpan.FromMinutes(1));
        var t0 = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(limiter.TryTake("c1", t0));
        Assert.True(limiter.TryTake("c1", t0.AddSeconds(1)));
        Assert.True(limiter.TryTake("c1", t0.AddSeconds(2)));
        Assert.False(limiter.TryTake("c1", t0.AddSeconds(3)));
        Assert.True(limiter.TryTake("c2", t0.AddSeconds(3)));
        Assert.True(limiter.TryTake("c1", t0.AddSeconds(61)));
    }
}

public sealed class DirectiveStoreAuditFixTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-p005-directives", Guid.NewGuid().ToString("N"));

    [Fact]
    public void FinishedDirectives_AreArchived_SoTheCapNeverBlocksNewInstructions()
    {
        const string stewardID = "p005-cap";
        var store = new StewardDirectiveStore(_ => { }, root);
        for (int i = 0; i < StewardDirectiveStore.MaxDirectivesPerSteward; i++)
        {
            var d = store.Create(stewardID, $"Task {i}", StewardDirectiveKind.Task);
            store.Revoke(stewardID, d.DirectiveID, "done");
        }

        var fresh = store.Create(stewardID, "A new instruction after months of chat.", StewardDirectiveKind.Task);

        Assert.NotNull(store.Get(stewardID, fresh.DirectiveID));
        Assert.True(store.List(stewardID).Count < StewardDirectiveStore.MaxDirectivesPerSteward);
        Assert.True(File.Exists(store.GetArchivePath(stewardID)));
        // A reload sees exactly what was saved.
        var reloaded = new StewardDirectiveStore(_ => { }, root);
        Assert.Equal(store.List(stewardID).Count, reloaded.List(stewardID).Count);
    }

    [Fact]
    public void LiveDirectives_StillHitTheCap()
    {
        const string stewardID = "p005-live-cap";
        var store = new StewardDirectiveStore(_ => { }, root);
        for (int i = 0; i < StewardDirectiveStore.MaxDirectivesPerSteward; i++)
            store.Create(stewardID, $"Task {i}", StewardDirectiveKind.Task);
        Assert.Throws<InvalidOperationException>(() => store.Create(stewardID, "One too many.", StewardDirectiveKind.Task));
    }

    [Fact]
    public void CachedDocument_FollowsAnOutsideRewriteOfTheFile()
    {
        const string stewardID = "p005-cache";
        var store = new StewardDirectiveStore(_ => { }, root);
        store.Create(stewardID, "First.", StewardDirectiveKind.Task);
        Assert.Single(store.List(stewardID));

        var other = new StewardDirectiveStore(_ => { }, root);
        other.Create(stewardID, "Second, written by another instance.", StewardDirectiveKind.Task);

        Assert.Equal(2, store.List(stewardID).Count);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
