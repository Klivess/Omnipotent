using Omnipotent.Services.AccountRegistry;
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
    [InlineData("paypal", "www.paypal.com", true)]
    [InlineData("paypal", "paypal.com.evil.io", false)]
    [InlineData("shop.example.co.uk", "login.example.co.uk", true)]
    [InlineData("one.co.uk", "two.co.uk", false)]
    [InlineData("me.github.io", "you.github.io", false)]
    [InlineData("me.github.io", "github.io", true)]
    [InlineData("gmail.com", "accounts.google.com", true)]
    [InlineData("outlook.com", "login.live.com", true)]
    [InlineData("localhost", "localhost", true)]
    [InlineData("paypal.com", null, false)]
    public void StoredLogin_IsTyped_OnlyOnItsOwnSite(string service, string? host, bool expected)
        => Assert.Equal(expected, LoginSitePolicy.AccountMatchesHost(service, null, host));

    [Fact]
    public void FindsAccountAndVaultSecrets_InTypedText()
    {
        var typed = StewardSensitiveInputPolicy.FindSecretUses(
            "{account:www.PayPal.com/password} and {account:github.com/me/password} and {card_cvv} and {not_a_secret}", name => name == "card_cvv");
        Assert.Equal(3, typed.Count);
        Assert.Contains(typed, s => s.ServiceKey == "paypal.com" && s.Username == null);
        Assert.Contains(typed, s => s.ServiceKey == "github.com" && s.Username == "me");
        Assert.Contains(typed, s => s.Token == "{card_cvv}" && s.ServiceKey == null);
    }

    [Theory]
    [InlineData("computer_type", "{}", true)]
    [InlineData("computer_cdp", "{\"action\":\"type\"}", true)]
    [InlineData("computer_browser_action", "{\"op\":\"fill\"}", true)]
    [InlineData("computer_browser_action", "{\"op\":\"select\"}", true)]
    [InlineData("computer_browser_action", "{\"op\":\"solve_challenge\"}", false)]
    [InlineData("computer_browser_action", "{\"op\":\"click\"}", false)]
    [InlineData("computer_terminal", "{}", false)]
    public void OnlyTypingCalls_PutASecretOnAPage(string tool, string args, bool expected)
        => Assert.Equal(expected, StewardSensitiveInputPolicy.TypesIntoPage(tool, JObject.Parse(args)));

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
        Assert.Equal("Pay £12.99", StewardSensitiveInputPolicy.PurchaseTarget("computer_click_browser_control",
            JObject.Parse("{\"name\":\"Pay £12.99\"}")));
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
        Assert.True(StewardSensitiveInputPolicy.IsCommitInput("computer_click_browser_control", new JObject()));
        Assert.True(StewardSensitiveInputPolicy.IsCommitInput("computer_key_down", JObject.Parse("{\"key\":\"Enter\"}")));
        Assert.True(StewardSensitiveInputPolicy.IsCommitInput("computer_key_down", JObject.Parse("{\"key\":\"space\"}")));
        Assert.False(StewardSensitiveInputPolicy.IsCommitInput("computer_key_down", JObject.Parse("{\"key\":\"shift\"}")));
        Assert.True(StewardSensitiveInputPolicy.IsCommitInput("computer_type", JObject.Parse("{\"text\":\"4242\\n\"}")));
        Assert.True(StewardSensitiveInputPolicy.IsCommitInput("computer_browser_action",
            JObject.Parse("{\"op\":\"script\",\"script\":\"document.forms[0].submit()\"}")));
        Assert.False(StewardSensitiveInputPolicy.IsCommitInput("computer_browser_action",
            JObject.Parse("{\"op\":\"script\",\"script\":\"return document.title\"}")));
    }

    private static readonly List<StewardSensitiveInputPolicy.BrowserTab> TwoTabs = StewardSensitiveInputPolicy.ParseTabs(
        "[{\"id\":\"a\",\"url\":\"https://one.example\",\"active\":false},{\"id\":\"b\",\"url\":\"https://TWO.example/pay\",\"active\":true}]")!;

    [Theory]
    [InlineData("computer_type", "{}", "b")]
    [InlineData("computer_type", "{\"tabIndex\":0}", "b")] // the keyboard goes to the tab in front
    [InlineData("computer_browser_action", "{}", "b")]
    [InlineData("computer_browser_action", "{\"tabIndex\":-1}", "b")]
    [InlineData("computer_browser_action", "{\"tabIndex\":0}", "a")]
    [InlineData("computer_browser_action", "{\"tabIndex\":\"0\"}", "a")]
    [InlineData("computer_browser_action", "{\"tabIndex\":7}", null)]
    [InlineData("computer_browser_action", "{\"tabIndex\":true}", null)]
    [InlineData("computer_browser_action", "{\"ref\":\"garbage\"}", null)]
    [InlineData("computer_click_browser_control", "{\"tabIndex\":0}", "a")]
    [InlineData("computer_cdp", "{\"tabIndex\":0}", "a")]
    [InlineData("computer_cdp", "{\"target\":\"a\"}", "a")]
    [InlineData("computer_cdp", "{\"target\":\"browser\"}", null)]
    public void ACall_IsJudgedByTheTabItActsOn(string tool, string args, string? expected)
        => Assert.Equal(expected, StewardSensitiveInputPolicy.ActedTab(tool, JObject.Parse(args), TwoTabs)?.ID);

    [Fact]
    public void AControlRef_NamesItsOwnTab_WhateverTabIndexSays()
    {
        string reference = "kref1_" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"tab\":\"a\",\"path\":[1]}"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var args = new JObject { ["ref"] = reference, ["tabIndex"] = 1 };
        Assert.Equal("a", StewardSensitiveInputPolicy.ActedTab("computer_browser_action", args, TwoTabs)?.ID);
    }

    [Fact]
    public void UnreadableTabs_AreNeverGuessed()
    {
        Assert.Null(StewardSensitiveInputPolicy.ParseTabs("not json"));
        Assert.Null(StewardSensitiveInputPolicy.ParseTabs("{\"ok\":false}"));
        Assert.Null(StewardSensitiveInputPolicy.ActedTab("computer_type", new JObject(), null));
        Assert.Null(StewardSensitiveInputPolicy.ActedTab("computer_type", new JObject(),
            new[] { new StewardSensitiveInputPolicy.BrowserTab("a", "https://a.example", false), new StewardSensitiveInputPolicy.BrowserTab("b", "https://b.example", false) }));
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
    public void DiscordMessages_HaveNoCapBeforeTheyAreMatchedToAHook()
        // A busy channel used to drop messages here, so a hook could miss the one it was waiting for.
        // The per-hook limit belongs after matching (StimulusAdapters).
        => Assert.DoesNotContain(typeof(Omnipotent.Services.Demiurge.Demiurge).GetNestedTypes(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic),
            t => t.Name.Contains("Limiter", StringComparison.Ordinal));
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
    public void AnsweredChat_IsArchived_SoAWriteAfter256MessagesStillWorks()
    {
        const string stewardID = "p005-chat-cap";
        var store = new StewardDirectiveStore(_ => { }, root);
        var constraint = store.Create(stewardID, "Never post anything on Twitter without a picture.", StewardDirectiveKind.Steering);
        store.MarkResponded(stewardID, constraint.DirectiveID, "commander", "Understood.", 1);
        var rule = store.Create(stewardID, "Always use GBP.", StewardDirectiveKind.Rule);
        var task = store.Create(stewardID, "Open task.", StewardDirectiveKind.Task);
        var unanswered = store.Create(stewardID, "How is it going?", StewardDirectiveKind.Steering);
        for (int i = 4; i < StewardDirectiveStore.MaxDirectivesPerSteward; i++)
        {
            var d = store.Create(stewardID, $"What did chapter {i} say?", StewardDirectiveKind.Steering);
            store.MarkResponded(stewardID, d.DirectiveID, "commander", "Answered.", i);
        }
        Assert.Equal(StewardDirectiveStore.MaxDirectivesPerSteward, store.List(stewardID).Count);

        var fresh = store.Create(stewardID, "One more message.", StewardDirectiveKind.Steering);

        foreach (var kept in new[] { fresh, constraint, rule, task, unanswered })
            Assert.NotNull(store.Get(stewardID, kept.DirectiveID));
        Assert.True(store.List(stewardID).Count < StewardDirectiveStore.MaxDirectivesPerSteward);
        Assert.True(File.Exists(store.GetArchivePath(stewardID)));
    }

    [Fact]
    public void SupersededDirectives_AreArchivedBeforeAnsweredChat()
    {
        const string stewardID = "p005-superseded";
        var store = new StewardDirectiveStore(_ => { }, root);
        var answered = store.Create(stewardID, "What time is it?", StewardDirectiveKind.Steering);
        store.MarkResponded(stewardID, answered.DirectiveID, "commander", "Noon.", 1);
        var replacement = store.Create(stewardID, "The current plan.", StewardDirectiveKind.Task);
        for (int i = 2; i < StewardDirectiveStore.MaxDirectivesPerSteward; i++)
        {
            var d = store.Create(stewardID, $"Plan version {i}.", StewardDirectiveKind.Task);
            store.Supersede(stewardID, d.DirectiveID, replacement.DirectiveID);
        }

        store.Create(stewardID, "Another instruction.", StewardDirectiveKind.Task);

        Assert.NotNull(store.Get(stewardID, replacement.DirectiveID));
        Assert.NotNull(store.Get(stewardID, answered.DirectiveID));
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
