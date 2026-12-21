using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;
using static Omnipotent.Services.Demiurge.StewardPurchaseReader;
using static Omnipotent.Services.Demiurge.StewardSensitiveInputPolicy;
using Failure = Omnipotent.Services.Demiurge.Containers.ContainerToolAdapter.ContainerToolFailureKind;

namespace Omnipotent.Tests.AuditFixes.P005_Demiurge;

public sealed class PurchaseReaderTests
{
    [Theory]
    [InlineData("Pay £12.99", 12.99, "GBP")]
    [InlineData("Total: $1,234.56", 1234.56, "USD")]
    [InlineData("Gesamt 1.234,56 €", 1234.56, "EUR")]
    [InlineData("US$5", 5, "USD")]
    [InlineData("USD 7.50", 7.50, "USD")]
    [InlineData("¥1,500", 1500, "JPY")]
    [InlineData("€1.500", 1500, "EUR")]
    [InlineData("$1,500", 1500, "USD")]
    [InlineData("$0.00", 0, "USD")]
    public void ReadsAnAmount(string text, double amount, string currency)
    {
        var money = ParseMoney(text);
        Assert.NotNull(money);
        Assert.Equal(amount, money!.Amount, 2);
        Assert.Equal(currency, money.Currency);
    }

    [Theory]
    [InlineData("Order 4821 of 2026")]
    [InlineData("100 THB")]
    [InlineData("Place order")]
    public void NoKnownCurrency_IsNoAmount(string text) => Assert.Null(ParseMoney(text));

    [Fact]
    public void Total_PrefersWhatIsDueNow_AndIgnoresSubtotalsAndSavings()
    {
        Assert.Equal(23.98, FindTotal("Subtotal\n$19.99\nShipping $3.99\nTotal savings $50.00\nOrder total\n$23.98")!.Usd);
        Assert.Equal(12, FindTotal("Total $144.00 per year\nDue today: $12.00")!.Usd);
        Assert.Equal(0, FindTotal("Due today $0.00\nTotal after trial $9.99")!.Usd);
        Assert.Null(FindTotal("Subtotal $19.99"));
        Assert.Null(FindTotal(null));
    }

    [Theory]
    [InlineData("Thank you for your order!", true, false)]
    [InlineData("Payment successful", true, false)]
    [InlineData("Your card was declined.", false, true)]
    [InlineData("We couldn't process your payment", false, true)]
    [InlineData("Review your order before it is placed", false, false)]
    public void ReadsTheOutcome(string text, bool confirmed, bool failed)
    {
        Assert.Equal(confirmed, SaysConfirmed(text));
        Assert.Equal(failed, SaysFailed(text));
    }

    [Fact]
    public void ReadsTheHelpersAnswers()
    {
        var page = ParsePage("{\"ok\":true,\"value\":{\"title\":\"Pay\",\"text\":\"Total $5.00\",\"buttons\":[\"Pay now\"],\"focus\":null,\"paymentFrame\":false}}", "https://x.example/pay");
        Assert.True(page!.OffersPurchase);
        Assert.Null(page.FocusLabel);
        Assert.Null(ParsePage("{\"ok\":false}", "https://x.example"));
    }
}

public sealed class PurchaseBudgetTests : IDisposable
{
    private const string Checkout = "https://shop.example/checkout";
    private const string Done = "https://shop.example/thanks";

    private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-p005-purchases", Guid.NewGuid().ToString("N"));
    private readonly StewardPurchaseLedger ledger;
    private readonly List<double> charges = new();
    private readonly List<string> notices = new();
    private double spent, budget = 100;
    private string url = Checkout, text = "Order total $20.00";
    private string? focus = "", located;
    private string[] buttons = { "Place order" };
    private bool pageReadable = true, approval;

    public PurchaseBudgetTests() => ledger = new StewardPurchaseLedger(root, _ => { });

    private StewardPurchaseGuard.Call Call(string tool, string args, string? approved = null) => new()
    {
        StewardID = "s1", AgentID = "commander", ToolName = tool, Args = JObject.Parse(args), ApprovedSummary = approved,
        TakeApproval = () => { bool had = approval; approval = false; return had; },
        ReadTabs = () => Task.FromResult<List<BrowserTab>?>(new() { new BrowserTab("t", url, true) }),
        ReadPage = tab => Task.FromResult(pageReadable ? new PageView(tab.Url, text, buttons, focus, false) : null),
        ReadLabel = _ => Task.FromResult(located),
        ReadBudget = () => (spent, budget),
        Charge = (usd, _) => { spent += usd; charges.Add(usd); },
        Notify = notices.Add,
        Delay = _ => Task.CompletedTask,
    };

    /// <summary>Runs one call; <paramref name="press"/> is what the page does when the input arrives.</summary>
    private async Task<(string? Refusal, string? Money)> Run(string tool, string args, Action press,
        string result = "Clicked.", string? approved = null, bool ok = true, Failure failure = Failure.None)
    {
        var guard = new StewardPurchaseGuard(ledger);
        var call = Call(tool, args, approved);
        var attempt = await guard.BeforeAsync(call);
        if (attempt?.Refusal != null) return (attempt.Refusal, null);
        press();
        return (null, await guard.AfterAsync(call, attempt, ok, failure, result));
    }

    private void Buy() { url = Done; text = "Thank you for your order\nOrder total $20.00"; }

    /// <summary>The look that comes before every desktop call of the agent.</summary>
    private Task<string?> LookAgain(string tool = "computer_screenshot", string args = "{}") =>
        new StewardPurchaseGuard(ledger).LookAgainAsync(Call(tool, args));

    private const string ByRef = "{\"op\":\"click\",\"ref\":\"kref1_eyJ0YWIiOiJ0In0\"}";

    [Theory]
    [InlineData("computer_browser_action", ByRef)]
    [InlineData("computer_browser_action", "{\"op\":\"click\",\"role\":\"button\",\"occurrence\":2}")]
    [InlineData("computer_click_browser_control", "{\"css\":\"#go\"}")]
    [InlineData("computer_cdp", "{\"action\":\"click\",\"selector\":\"#go\"}")]
    public async Task AButtonPickedWithoutItsName_IsHeldToTheBudget_OnAnyAddress(string tool, string args)
    {
        url = "https://shop.example/cart"; text = "Order total $500.00"; located = "Place order"; budget = 20;
        var (refusal, _) = await Run(tool, args, () => Assert.Fail("The input was sent."));
        Assert.Contains("'Place order' on shop.example would spend $500.00", refusal);
        Assert.Contains("$20.00", refusal);
        budget = 500;
        Assert.Null((await Run(tool, args, () => { url = Done; text = "Thank you for your order"; })).Refusal);
        Assert.Equal(500, Assert.Single(charges));
    }

    [Fact]
    public async Task APricedBuyNowByRef_IsHeldToTheBudget()
    {
        url = "https://shop.example/item"; text = "A lamp"; located = "Buy now for $500.00"; budget = 20;
        Assert.NotNull((await Run("computer_browser_action", ByRef, () => Assert.Fail("The input was sent."))).Refusal);
        located = "Read more";
        Assert.Equal((null, null), await Run("computer_browser_action", ByRef, () => { }));
    }

    [Fact]
    public async Task APointOnAPageThatTakesTheOrder_IsNotGuessedAt_WhenTheBudgetCannotCoverIt()
    {
        url = "https://shop.example/cart"; text = "Order total $500.00"; budget = 20;
        Assert.Contains("by name or ref", (await Run("computer_click", "{\"x\":1,\"y\":1}", () => Assert.Fail("The input was sent."))).Refusal);
        focus = "Place order";
        Assert.NotNull((await Run("computer_key", "{\"key\":\"Return\"}", () => Assert.Fail("The input was sent."))).Refusal);
        buttons = new[] { "Add to basket" }; focus = "";
        Assert.Null((await Run("computer_click", "{\"x\":1,\"y\":1}", () => { })).Refusal);
    }

    [Fact]
    public async Task AFormThatSendsTheOrderBack_IsNotCharged()
    {
        var (_, money) = await Run("computer_click_text", "{\"text\":\"Place order\"}", () => text = "Enter your postcode\nOrder total $20.00");
        Assert.Contains("does not look placed", money);
        // The agent gives up and goes elsewhere: an unrelated confirmation there is not this order's.
        Assert.Null(await LookAgain());
        Assert.Null(await LookAgain("computer_navigate", "{\"url\":\"https://shop.example/orders\"}"));
        url = "https://shop.example/orders"; text = "Order completed on 3 May";
        Assert.Null(await LookAgain());
        Assert.Empty(charges);
        Assert.Empty(notices);
    }

    [Fact]
    public async Task ARetryAtAHigherTotal_IsOneOrderAtThatTotal()
    {
        await Run("computer_click_text", "{\"text\":\"Place order\"}", () => text = "Enter your postcode\nOrder total $24.00");
        await Run("computer_click_text", "{\"text\":\"Place order\"}", Buy);
        Assert.Equal(24, spent, 2);
        Assert.Equal(24, Assert.Single(charges));
    }

    [Fact]
    public async Task ARetryOfAChargedOrderThatGrew_AddsAndNeedsOnlyTheDifference()
    {
        budget = 25;
        // Moved on without a word about the order: charged, and not known to be confirmed.
        await Run("computer_click_text", "{\"text\":\"Place order\"}", () => { url = "https://shop.example/next"; buttons = Array.Empty<string>(); });
        Assert.Equal(20, spent, 2);
        url = Checkout; text = "Order total $24.00"; buttons = new[] { "Place order" };
        var (refusal, money) = await Run("computer_click_text", "{\"text\":\"Place order\"}", Buy);
        Assert.Null(refusal);
        Assert.Contains("$4.00 more", money);
        Assert.Equal(24, spent, 2);
    }

    [Fact]
    public async Task ASlowOrder_IsChargedAtTheNextLook_OnceOnly()
    {
        await Run("computer_click_text", "{\"text\":\"Place order\"}", () => { });
        Assert.Empty(charges);
        Buy();
        Assert.Contains("$20.00 was charged", await LookAgain());
        Assert.Null(await LookAgain());
        Assert.Equal(20, Assert.Single(charges));
    }

    [Fact]
    public async Task AfterAnotherPress_OnlyAConfirmationOnTheShopsSite_Charges()
    {
        await Run("computer_click_text", "{\"text\":\"Place order\"}", () => { });
        await LookAgain("computer_click", "{\"x\":1,\"y\":1}");
        url = "https://shop.example/account"; text = "Your account"; buttons = Array.Empty<string>();
        Assert.Null(await LookAgain());
        url = "https://other.example/done"; text = "Thank you for your order";
        Assert.Null(await LookAgain());
        url = Done;
        Assert.NotNull(await LookAgain());
        Assert.Single(charges);
    }

    [Fact]
    public async Task AnUnchargedPressTheAgentRecords_IsNotChargedAgainWhenItConfirms()
    {
        await Run("computer_click_text", "{\"text\":\"Place order\"}", () => { });
        Assert.Null(ledger.ClaimRecorded("s1", 20, DateTime.UtcNow));
        ledger.RememberRecorded("s1", "commander", 20, "desk lamp", DateTime.UtcNow);
        Buy();
        Assert.Null(await LookAgain());
        Assert.Empty(charges);
    }

    [Theory]
    [InlineData("computer_browser_action", "{\"op\":\"click\",\"name\":\"Place order\"}")]
    [InlineData("computer_click_browser_control", "{\"name\":\"Place order\"}")]
    [InlineData("computer_click_text", "{\"text\":\"Place order\"}")]
    [InlineData("computer_click", "{\"x\":5,\"y\":5}")]
    public async Task APurchase_IsCharged_WithoutAskingAnyone(string tool, string args)
    {
        var (refusal, money) = await Run(tool, args, Buy, "Clicked (5,5). It landed on button 'Place order'.");
        Assert.Null(refusal);
        Assert.Equal(20, Assert.Single(charges));
        Assert.Contains("$20.00", money);
        Assert.Empty(notices);
    }

    [Theory]
    [InlineData("computer_key")]
    [InlineData("computer_key_down")]
    public async Task EnterOnTheOrderButton_IsAPurchase(string tool)
    {
        focus = "Place order";
        await Run(tool, "{\"key\":\"Return\"}", Buy);
        Assert.Equal(20, Assert.Single(charges));
    }

    [Fact]
    public async Task APurchaseTheBudgetCannotCover_IsRefusedBeforeTheInput()
    {
        budget = 15;
        var (refusal, _) = await Run("computer_browser_action", "{\"op\":\"click\",\"name\":\"Place order\"}", () => Assert.Fail("The input was sent."));
        Assert.Contains("$20.00", refusal);
        Assert.Contains("$15.00", refusal);
        Assert.Empty(charges);
        // Not a dead end: the same purchase goes through once there is room.
        budget = 100;
        Assert.Null((await Run("computer_browser_action", "{\"op\":\"click\",\"name\":\"Place order\"}", Buy)).Refusal);
        Assert.Single(charges);
    }

    [Fact]
    public async Task ExactlyTheRemainingBudget_IsSpendable()
    {
        budget = 20;
        Assert.Null((await Run("computer_click_text", "{\"text\":\"Place order\"}", Buy)).Refusal);
        Assert.Equal(20, spent);
    }

    [Fact]
    public async Task ACoordinateClickOnAnOverBudgetCheckout_SaysHowToGoOn()
    {
        budget = 0;
        var (refusal, _) = await Run("computer_click", "{\"x\":1,\"y\":1}", () => Assert.Fail("The input was sent."));
        Assert.Contains("by name or ref", refusal);
        located = "Remove item";
        Assert.Null((await Run("computer_browser_action", "{\"op\":\"click\",\"ref\":\"kref1_eyJ0YWIiOiJ0In0\"}", () => { })).Refusal);
        Assert.Null((await Run("computer_browser_action", "{\"op\":\"click\",\"name\":\"Remove item\"}", () => { })).Refusal);
    }

    [Fact]
    public async Task AnUnreadableAmount_GoesThrough_AndIsReportedOncePerPage()
    {
        budget = 0;
        text = "Review your basket";
        var press = "{\"op\":\"click\",\"name\":\"Place order\"}";
        var (refusal, money) = await Run("computer_browser_action", press, () => { url = Done; text = "Thank you for your order"; });
        Assert.Null(refusal);
        Assert.Contains("record_money_spend", money);
        Assert.Contains("unknown amount", Assert.Single(notices));
        Assert.Empty(charges);
        url = Checkout; text = "Review your basket";
        await Run("computer_browser_action", press, () => { url = Done; text = "Thank you for your order"; });
        Assert.Single(notices);
    }

    [Fact]
    public async Task ADeclinedPayment_AndAFreeOrder_CostNothing()
    {
        await Run("computer_click_text", "{\"text\":\"Pay now\"}", () => text = "Your card was declined.\nOrder total $20.00");
        text = "Due today $0.00";
        await Run("computer_click_text", "{\"text\":\"Place order\"}", Buy);
        Assert.Empty(charges);
        Assert.Empty(notices);
    }

    [Fact]
    public async Task BuyNowThatOnlyOpensTheCheckout_IsNotCharged()
    {
        url = "https://shop.example/item"; text = "Total $20.00";
        await Run("computer_click_text", "{\"text\":\"Buy now\"}", () => url = Checkout);
        Assert.Empty(charges);
        Assert.Empty(notices);
    }

    [Fact]
    public async Task ARepeatedPress_IsOneCharge_AndANewOrderAfterAConfirmationIsAnother()
    {
        const string press = "{\"text\":\"Place order\"}";
        await Run("computer_click_text", press, () => { });
        await Run("computer_click_text", press, Buy);
        Assert.Single(charges);
        url = "https://other.example/checkout"; text = "Order total $20.00";
        await Run("computer_click_text", press, Buy);
        Assert.Equal(2, charges.Count);
        url = Checkout; text = "Order total $20.00";
        await Run("computer_click_text", press, Buy);
        Assert.Equal(3, charges.Count);
    }

    [Fact]
    public async Task ADesktopThatDiesDuringThePress_LeavesAnUnknownOutcome_NotACharge()
    {
        var (_, money) = await Run("computer_click_text", "{\"text\":\"Place order\"}", () => { }, ok: false, failure: Failure.Infrastructure);
        Assert.Contains("may have been placed", money);
        Assert.Single(notices);
        Assert.Empty(charges);
        Assert.Null((await Run("computer_click_text", "{\"text\":\"Place order\"}", () => { }, ok: false, failure: Failure.Semantic)).Money);
    }

    [Fact]
    public async Task AnApprovedConfirmAndClick_IsChargedToo_AndNeverRefusedForBudget()
    {
        budget = 5;
        text = "Review";
        var (refusal, _) = await Run("computer_click", "{\"x\":1,\"y\":1}", () => { url = Done; text = "Thank you for your order"; },
            "Clicked (1,1).", approved: "Place order for the desk lamp, $20.00");
        Assert.Null(refusal);
        Assert.Equal(20, Assert.Single(charges));
    }

    [Fact]
    public async Task AnApprovedNextAction_WaivesOneBudgetRefusal()
    {
        budget = 5; approval = true;
        Assert.Null((await Run("computer_click_text", "{\"text\":\"Place order\"}", () => text = "Your card was declined.")).Refusal);
        text = "Order total $20.00";
        Assert.NotNull((await Run("computer_click_text", "{\"text\":\"Place order\"}", () => { })).Refusal);
    }

    [Fact]
    public async Task OrdinaryClicks_AreLeftAlone()
    {
        url = "https://news.example/"; budget = 0; buttons = new[] { "Read more" };
        Assert.Equal((null, null), await Run("computer_click", "{\"x\":1,\"y\":1}", () => { }, "Clicked (1,1). It landed on link 'Read more'."));
        Assert.Equal((null, null), await Run("computer_type", "{\"text\":\"hello\"}", () => { }));
        Assert.Empty(notices);
    }

    [Fact]
    public async Task ContinueOnACheckout_CountsOnlyWhenThePageConfirmsAnOrder()
    {
        await Run("computer_click_text", "{\"text\":\"Continue\"}", () => { });
        Assert.Empty(charges);
        await Run("computer_click_text", "{\"text\":\"Continue\"}", Buy);
        Assert.Single(charges);
    }

    [Fact]
    public async Task RecordingTheSamePurchaseLater_IsNotASecondCharge()
    {
        await Run("computer_click_text", "{\"text\":\"Place order\"}", Buy);
        // A restart in between must not forget it.
        var reloaded = new StewardPurchaseLedger(root, _ => { });
        Assert.Equal(20, reloaded.ClaimRecorded("s1", 20, DateTime.UtcNow)!.Value.ChargedUsd);
        Assert.Null(reloaded.ClaimRecorded("s1", 20, DateTime.UtcNow));
        Assert.Null(reloaded.ClaimRecorded("s1", 35, DateTime.UtcNow));
    }

    [Fact]
    public async Task APurchaseRecordedJustBeforeItIsPlaced_IsNotChargedAgain()
    {
        ledger.RememberRecorded("s1", "commander", 20, "desk lamp", DateTime.UtcNow);
        var (_, money) = await Run("computer_click_text", "{\"text\":\"Place order\"}", Buy);
        Assert.Empty(charges);
        Assert.Contains("not charged again", money);
    }

    [Fact]
    public void TwoAgents_CannotBothSpendTheLastOfTheBudget()
    {
        Assert.True(ledger.TryReserve("s1", 60, () => 100, out _));
        Assert.False(ledger.TryReserve("s1", 60, () => 100, out double left));
        Assert.Equal(40, left);
        ledger.Release("s1", 60);
        Assert.True(ledger.TryReserve("s1", 60, () => 100, out _));
    }

    [Fact]
    public void ACorruptLedgerFile_IsKeptAside()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "s9.purchases.json"), "{ not json");
        Assert.Null(ledger.ClaimRecorded("s9", 5, DateTime.UtcNow));
        Assert.Single(Directory.GetFiles(root, "s9.purchases.json.*.corrupt"));
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
