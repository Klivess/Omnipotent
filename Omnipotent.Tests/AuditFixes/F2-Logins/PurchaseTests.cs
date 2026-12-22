using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;
using static Omnipotent.Services.Demiurge.StewardPurchaseReader;
using static Omnipotent.Services.Demiurge.StewardSensitiveInputPolicy;

namespace Omnipotent.Tests.AuditFixes.F2Logins;

public sealed class PurchaseTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-f2-purchases", Guid.NewGuid().ToString("N"));
    private StewardPurchaseLedger ledger;
    private readonly List<double> charges = new(), givenBack = new();
    private readonly List<string> notices = new();
    private double spent, budget = 100;
    private string url = "https://shop.example/checkout", text = "Order total $20.00", agent = "commander";
    private string? focus = "", located;
    private bool frame;
    private string[] buttons = { "Place order" };

    public PurchaseTests() => ledger = new StewardPurchaseLedger(root, _ => { });

    private StewardPurchaseGuard.Call Call(string tool, string args) => new()
    {
        StewardID = "s1", AgentID = agent, ToolName = tool, Args = JObject.Parse(args),
        ReadTabs = () => Task.FromResult<List<BrowserTab>?>(new() { new BrowserTab("t", url, true) }),
        ReadPage = tab => Task.FromResult<PageView?>(new PageView(tab.Url, text, buttons, focus, frame)),
        ReadLabel = _ => Task.FromResult(located),
        ReadBudget = () => (spent, budget),
        Charge = (usd, _) => Spend(usd),
        Notify = notices.Add,
        Delay = _ => Task.CompletedTask,
    };

    private void Spend(double usd) { spent += usd; charges.Add(usd); }

    private Task<(string? Refusal, string? Money)> Press(string label, Action page) =>
        Send("computer_click_text", new JObject { ["text"] = label }.ToString(), page);

    private async Task<(string? Refusal, string? Money)> Send(string tool, string args, Action page)
    {
        var guard = new StewardPurchaseGuard(ledger);
        var call = Call(tool, args);
        var attempt = await guard.BeforeAsync(call);
        if (attempt?.Refusal != null) return (attempt.Refusal, null);
        page();
        return (null, await guard.AfterAsync(call, attempt, true, default, "Clicked."));
    }

    private (bool Ok, string Text)? Record(double amount, string? purchase = null, string? by = null) => new StewardPurchaseRecorder(ledger)
    {
        Spend = (_, usd, _) => Spend(usd),
        GiveBack = (_, usd, _) => { spent -= usd; givenBack.Add(usd); },
        DescribeBudget = _ => "",
    }.Handle("s1", by ?? agent, new JObject { ["amount"] = amount, ["description"] = "a lamp", ["purchase"] = purchase }.ToString());

    /// <summary>A spend the recorder leaves to the usual way, where it is recorded and remembered.</summary>
    private void Announce(double amount, string? purchase = null)
    {
        Assert.Null(Record(amount, purchase));
        Spend(amount);
        ledger.RememberRecorded("s1", agent, amount, "a lamp", DateTime.UtcNow, separate: purchase == "new");
    }

    private Task<string?> LookAgain() => new StewardPurchaseGuard(ledger).LookAgainAsync(Call("computer_screenshot", "{}"));

    private static string IDIn(string? text) => System.Text.RegularExpressions.Regex.Match(text ?? "", @"purchase=(p[0-9a-f]{6})\b").Groups[1].Value;

    private void Placed(string page = "Thank you for your order") { url = "https://shop.example/thanks"; text = page; buttons = Array.Empty<string>(); }

    // ── shops that take no money ──

    [Theory]
    [InlineData("http://localhost:3000/checkout")]
    [InlineData("http://127.0.0.1:8080/checkout")]
    [InlineData("http://[::1]:8080/checkout")]
    [InlineData("http://192.168.1.20/checkout")]
    [InlineData("http://10.0.0.4/checkout")]
    [InlineData("http://172.20.0.3/checkout")]
    [InlineData("http://web:3000/checkout")]
    [InlineData("http://shop.test/checkout")]
    [InlineData("https://checkout.stripe.com/c/pay/cs_test_a1b2")]
    [InlineData("https://buy.stripe.com/test_a1b2")]
    [InlineData("https://www.sandbox.paypal.com/checkoutnow?token=x")]
    [InlineData("https://sandbox-checkout.paddle.com/checkout/x")]
    public async Task AShopUnderDevelopment_IsNoPurchase(string address)
    {
        (url, text, budget) = (address, "Order total $500.00", 5);
        Assert.Equal((null, null), await Press("Place order", () => text = "Thank you for your order\nOrder total $500.00"));
        Assert.Empty(charges);
        Assert.Empty(notices);
    }

    [Theory]
    [InlineData("https://shop.example/checkout?mode=test")]
    [InlineData("https://test.shop.example/checkout")]
    [InlineData("https://localhost.shop.example/checkout")]
    [InlineData("https://sandbox.paypal.com.shop.example/checkout")]
    [InlineData("https://checkout.stripe.com/c/pay/cs_live_a1b2")]
    [InlineData("https://checkout.stripe.com/c/pay/cs_live_a1b2?x=cs_test_a")]
    [InlineData("http://172.40.0.3/checkout")]
    public async Task ARealShop_IsChargedWhateverItSaysOfItself(string address)
    {
        (url, text) = (address, "TEST MODE\nOrder total $20.00");
        await Press("Place order", () => Placed("Thank you for your order\nTEST MODE"));
        Assert.Equal(20, Assert.Single(charges));
    }

    [Fact]
    public async Task AProvidersTestBanner_IsBelieved()
    {
        (url, text) = ("https://www.paypal.com/checkoutnow", "Sandbox\nOrder total $20.00");
        Assert.Equal((null, null), await Press("Pay now", () => text = "Sandbox\nThank you for your order"));
        Assert.Empty(charges);
    }

    [Fact]
    public async Task ALivePaymentThatReturnsToTheSiteUnderDevelopment_IsCharged()
    {
        url = "https://checkout.stripe.com/c/pay/cs_live_a1b2";
        await Press("Pay now", () => { url = "http://localhost:3000/thanks"; text = "Thank you for your order"; });
        Assert.Equal(20, Assert.Single(charges));
    }

    // ── pages that list payments ──

    [Theory]
    [InlineData("View")]
    [InlineData("Continue to details")]
    [InlineData("Payment $49.00 succeeded")]
    public async Task LookingAtPayments_IsNoPurchase(string label)
    {
        (url, text, buttons) = ("https://dashboard.shop.example/payments", "Payments\nTotal $49.00\nPayment $49.00 Succeeded", new[] { "Export" });
        var (refusal, money) = await Press(label, () => { url += "/pay_1"; text = "Payment successful\nTotal $49.00"; });
        Assert.Null(refusal);
        // "Continue" could have been a step, so the agent is told how to record it if it was.
        Assert.Equal(label.StartsWith("Continue"), money != null);
        Assert.Empty(charges);
        Assert.Empty(notices);
    }

    [Fact]
    public async Task SubscribingOnABillingPage_IsStillCharged()
    {
        (url, text, buttons) = ("https://saas.example/settings/billing", "Pro plan\nTotal due today: $20.00", new[] { "Subscribe now" });
        await Press("Subscribe now", () => text = "Payment successful");
        Assert.Equal(20, Assert.Single(charges));
    }

    [Theory]
    [InlineData("Subscribe")]
    [InlineData("Save and pay")]
    [InlineData(null)] // Enter inside the provider's card form, whose button cannot be read
    public async Task PayingBesideOldInvoices_IsCharged(string? label)
    {
        (url, text, buttons, frame, focus) = ("https://saas.example/settings/billing",
            "Total due today: $49.00\nUnused months are refunded\nInvoice 11 Paid", new[] { "Subscribe" }, true, null);
        void Pays() => text = "Payment successful";
        await (label == null ? Send("computer_key", "{\"key\":\"Return\"}", Pays) : Press(label, Pays));
        Assert.Equal(49, Assert.Single(charges));
    }

    [Fact]
    public async Task PayingBesideOldInvoices_AtAnUnreadPrice_IsNotedForTheAgentAndForKlives()
    {
        (url, text, buttons, frame, focus) = ("https://saas.example/settings/billing", "Invoice 11 Paid", new[] { "Subscribe" }, true, null);
        var (_, money) = await Send("computer_key", "{\"key\":\"Return\"}", () => text = "Payment successful");
        Assert.NotEqual("", IDIn(money));
        Assert.Single(notices);
    }

    [Theory]
    [InlineData("View invoice", true)]
    [InlineData("INV-11 $49.00", true)]
    [InlineData(null, false)]
    public async Task APaymentSeenWhereOneCouldHaveBeenMade_IsNotCharged_ButTheAgentGetsItsID(string? label, bool cardForm)
    {
        (url, text, buttons, frame, focus) = ("https://saas.example/settings/billing", "Total $49.00\nInvoice 11 Paid", new[] { "Subscribe" }, cardForm, null);
        void Opens() { url += "/11"; text = "Payment successful\nTotal $49.00"; }
        var (_, money) = await (label == null ? Send("computer_key", "{\"key\":\"Return\"}", Opens) : Press(label, Opens));
        Assert.Empty(charges);
        Assert.Empty(notices);
        Assert.True(Record(49, IDIn(money))!.Value.Ok);
        Assert.Equal(49, Assert.Single(charges));
    }

    [Theory]
    [InlineData("Subscribe", false)]
    [InlineData("Save and pay", false)]
    [InlineData("Subscribe for 12 months", false)]
    [InlineData(null, false)]
    [InlineData("", true)]
    [InlineData("View invoice", true)]
    [InlineData("3 Jan Lamp", true)]
    public void TellsAListedPaymentFromAStep(string? label, bool looks) => Assert.Equal(looks, OnlyLooks(label));

    // ── recording what is already bought ──

    private async Task<string> BuyAtAnUnreadPrice()
    {
        (url, text, buttons) = ("https://shop.example/checkout", "Review your order", new[] { "Place order" });
        var (_, money) = await Press("Place order", () => Placed());
        Assert.Empty(charges);
        Assert.NotEqual("", IDIn(money));
        return IDIn(money);
    }

    [Theory]
    [InlineData("commander")]
    [InlineData("worker-1")]
    public async Task APurchaseOfUnknownPrice_IsRecordedByWhoeverPressed_OverTheBudgetToo(string who)
    {
        agent = who; budget = 30;
        string id = await BuyAtAnUnreadPrice();
        Assert.Single(notices);
        Assert.True(Record(250, id)!.Value.Ok);
        Assert.Equal(250, spent);
        // Said twice, it counts once.
        Record(250, id);
        Assert.Equal(250, Assert.Single(charges));
    }

    [Fact]
    public async Task TheRecordIsTiedToItsPress_AndPaysForNoOther()
    {
        string id = await BuyAtAnUnreadPrice();
        Record(20, id);
        (url, text, buttons) = ("https://shop.example/checkout", "Order total $20.00", new[] { "Place order" });
        await Press("Place order", () => Placed());
        Assert.Equal(new double[] { 20, 20 }, charges);
    }

    [Fact]
    public async Task AWorkerRecordsOnlyItsOwnPurchases()
    {
        agent = "worker-1";
        string id = await BuyAtAnUnreadPrice();
        Assert.False(Record(20, id, by: "worker-2")!.Value.Ok);
        var refused = Record(20, by: "worker-2")!.Value; // never null: that would reach the approval
        Assert.False(refused.Ok);
        Assert.Contains("send_agent_message", refused.Text);
        Assert.Empty(charges);
        Assert.True(Record(20, by: "worker-1")!.Value.Ok); // its only purchase without a price, so no ID is needed
        Assert.Equal(20, Assert.Single(charges));
    }

    [Fact]
    public async Task ASpendTheCommanderOnlyAnnounces_GoesTheUsualWay()
    {
        Assert.Null(Record(500));
        string id = await BuyAtAnUnreadPrice();
        var asked = Record(500)!.Value; // could be either, so nothing is assumed and nobody waits
        Assert.False(asked.Ok);
        Assert.Contains(id, asked.Text);
        Assert.Null(Record(500, "new"));
        Assert.Empty(charges);
    }

    [Fact]
    public async Task ASmallSpendWithoutAnID_IsNotTakenForAnUnpricedPress()
    {
        string id = await BuyAtAnUnreadPrice();
        var asked = Record(5)!.Value;
        Assert.False(asked.Ok);
        Assert.Contains(id, asked.Text);
        Assert.Empty(charges);
        Announce(5, "new");
        Assert.Equal(5, spent);
        Assert.True(Record(30, id)!.Value.Ok); // still waiting for its own price
        Assert.Equal(35, spent);
    }

    [Fact]
    public async Task ASmallSpendWithoutAnID_IsNotTakenForAnOrderThatWaits()
    {
        text = "Review your order";
        var (_, money) = await Press("Place order", () => { });
        var asked = Record(5)!.Value;
        Assert.False(asked.Ok);
        Assert.Contains(IDIn(money), asked.Text);
        Assert.Empty(charges);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("new")]
    public async Task ASpendAnnouncedAfterATestOrder_PaysForThePressThatFollows(string? purchase)
    {
        var (_, money) = await Press("Place order", () => Placed());
        Assert.True(Record(0, IDIn(money))!.Value.Ok);
        Assert.Equal(0, spent);
        budget = 20;
        Announce(20, purchase);
        (url, text, buttons) = ("https://shop.example/checkout", "Order total $20.00", new[] { "Pay $20" });
        Assert.Null((await Press("Pay $20", () => Placed())).Refusal);
        Assert.Equal(20, spent);
    }

    [Theory]
    [InlineData(20, 50)]  // another amount
    [InlineData(200, 50)] // more than the order
    [InlineData(20, 20)]  // the same: he said it is another spend
    public async Task ASpendThatIsNoneOfThePresses_LeavesTheWaitingOrderAlone(double other, double order)
    {
        budget = 1000; text = "Review your order";
        string id = IDIn((await Press("Place order", () => { })).Money);
        Announce(other, "new");
        Placed($"Thank you for your order\nOrder total ${order:0.00}");
        Assert.NotNull(await LookAgain());
        Assert.Equal(new[] { other, order }, charges);
        Assert.Equal(order, ledger.Find("s1", id)!.ChargedUsd);
    }

    [Fact]
    public async Task AWaitingOrderPressedAgain_AfterAnotherSpend_IsChargedInFull_AndKeepsItsID()
    {
        budget = 1000; text = "Review your order";
        string id = IDIn((await Press("Place order", () => { })).Money);
        Announce(200, "new");
        text = "Order total $50.00";
        await Press("Place order", () => Placed());
        Assert.Equal(new double[] { 200, 50 }, charges);
        Assert.True(Record(45, id)!.Value.Ok);
        Assert.Equal(245, spent);
    }

    [Fact]
    public async Task APressThatDidNotLookPlaced_CanBeRecordedByItsID()
    {
        var (_, money) = await Press("Place order", () => { });
        Assert.Contains("nothing was charged", money);
        Assert.True(Record(21, IDIn(money))!.Value.Ok);
        Assert.Equal(21, Assert.Single(charges));
    }

    [Fact]
    public async Task AnAutomaticCharge_IsCorrectedByTheCommanderOnce_AndNeverBelowNothing()
    {
        agent = "worker-1";
        var (_, money) = await Press("Place order", () => Placed());
        string id = IDIn(money);
        Assert.Equal(20, spent);
        Assert.False(Record(0, id)!.Value.Ok);
        agent = "commander";
        Assert.True(Record(5, id)!.Value.Ok);
        Assert.Equal(15, Assert.Single(givenBack));
        Assert.False(Record(0, id)!.Value.Ok);
        Assert.Equal(5, spent);
    }

    [Fact]
    public async Task AWorkerIsNeverSentToAToolItDoesNotHave()
    {
        agent = "worker-1"; budget = 5;
        var (refusal, _) = await Press("Place order", () => Assert.Fail("The input was sent."));
        Assert.DoesNotContain("request_budget_increase", refusal);
        Assert.Contains("send_agent_message", refusal);
        Assert.False(StewardTierRouter.IsCommanderOnly("record_money_spend"));
        Assert.True(StewardTierRouter.IsCommanderOnly("request_user_approval"));
    }

    // ── purchases Klives approved ──

    [Fact]
    public async Task AnApprovedPurchase_IsNotRefusedForTheBudget_ByAnyAgent_AfterARestart_Once()
    {
        budget = 5;
        ledger.RememberApproval("s1", "Buy the lamp for $20.00", 20, false, false, DateTime.UtcNow);
        ledger = new StewardPurchaseLedger(root, _ => { });
        agent = "worker-1";
        // The page sends the order back first: the approval is not used up by that.
        var (refusal, _) = await Press("Place order", () => text = "Enter your postcode\nOrder total $20.00");
        Assert.Null(refusal);
        Assert.Null((await Press("Place order", () => Placed())).Refusal);
        Assert.Equal(20, Assert.Single(charges));

        (url, text, buttons) = ("https://shop.example/checkout", "Order total $20.00", new[] { "Place order" });
        Assert.NotNull((await Press("Place order", () => Assert.Fail("The input was sent."))).Refusal);
    }

    [Fact]
    public async Task AnApproval_CoversOnlyItsAmount()
    {
        budget = 5; text = "Order total $40.00";
        ledger.RememberApproval("s1", "Buy the lamp for $20.00", 20, false, false, DateTime.UtcNow);
        Assert.NotNull((await Press("Place order", () => Assert.Fail("The input was sent."))).Refusal);
    }

    [Theory]
    [InlineData("Buy the domain for $12.99", "", 12.99)]
    [InlineData("Approve real-money spend: $60", "hosting ($60).", 60.0)]
    [InlineData("Order the parts", "Total: $45.50, shipping included", 45.50)]
    [InlineData("Publish the post", "It mentions a $20 lamp", null)]
    [InlineData("Ask-first site: shop.example", "Buy it for $20", null)]
    [InlineData("Buy a domain", "Price not known yet", null)]
    public void ReadsWhatWasApproved(string title, string description, double? usd) =>
        Assert.Equal(usd, ApprovedPurchase(title, description)?.Usd);

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
