using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;
using static Omnipotent.Services.Demiurge.StewardPurchaseReader;
using static Omnipotent.Services.Demiurge.StewardSensitiveInputPolicy;
using Failure = Omnipotent.Services.Demiurge.Containers.ContainerToolAdapter.ContainerToolFailureKind;

namespace Omnipotent.Tests.AuditFixes.P005_Demiurge;

/// <summary>An order that is placed on the shop's page and paid on another host, and the ways an agent
/// leaves a page whose press placed no order.</summary>
public sealed class HostedPaymentTests : IDisposable
{
    private sealed class Tab
    {
        public required string Url;
        public string Text = "";
        public string[] Buttons = Array.Empty<string>();
    }

    private const string Shop = "https://shop.example/checkout", Thanks = "https://shop.example/thanks";
    private const string PlaceOrder = "{\"text\":\"Place order\"}", Pay = "{\"text\":\"Pay\"}", Complete = "{\"text\":\"Complete Purchase\"}";

    private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-p005-hosted", Guid.NewGuid().ToString("N"));
    private readonly StewardPurchaseLedger ledger;
    private readonly List<double> charges = new();
    private readonly List<string> notices = new();
    private readonly SortedDictionary<string, Tab> tabs = new(StringComparer.Ordinal);
    private string front = "t1";
    private double budget = 1000;

    public HostedPaymentTests()
    {
        ledger = new StewardPurchaseLedger(root, _ => { });
        AtTheShop();
    }

    private void AtTheShop(string total = "$50.00") => Show("t1", Shop, "Order total " + total, "Place order");
    private void Show(string id, string url, string text = "", params string[] buttons) =>
        tabs[id] = new Tab { Url = url, Text = text, Buttons = buttons };
    private void Confirmed(string id = "t1") => Show(id, Thanks, "Thank you for your order\nOrder total $50.00");

    private StewardPurchaseGuard.Call Call(string tool, string args) => new()
    {
        StewardID = "s1", AgentID = "commander", ToolName = tool, Args = JObject.Parse(args),
        ReadTabs = () => Task.FromResult<List<BrowserTab>?>(tabs.Select(t => new BrowserTab(t.Key, t.Value.Url, t.Key == front)).ToList()),
        ReadPage = tab => Task.FromResult<PageView?>(new PageView(tab.Url, tabs[tab.ID].Text, tabs[tab.ID].Buttons, "", false)),
        ReadLabel = _ => Task.FromResult<string?>(null),
        ReadBudget = () => (charges.Sum(), budget),
        Charge = (usd, _) => charges.Add(usd),
        Notify = notices.Add,
        Delay = _ => Task.CompletedTask,
    };

    /// <summary>One desktop call the way the service makes it: a look at earlier presses, then the call.</summary>
    private async Task<string?> Do(string tool, string args, Action? page = null)
    {
        var guard = new StewardPurchaseGuard(ledger);
        await guard.LookAgainAsync(Call(tool, args));
        var attempt = await guard.BeforeAsync(Call(tool, args));
        if (attempt?.Refusal != null) return attempt.Refusal;
        page?.Invoke();
        await guard.AfterAsync(Call(tool, args), attempt, true, Failure.None, "Clicked.");
        return null;
    }

    private Task<string?> Press(string args, Action page) => Do("computer_click_text", args, page);
    private Task<string?> LookAgain() => new StewardPurchaseGuard(ledger).LookAgainAsync(Call("computer_screenshot", "{}"));

    [Theory]
    [InlineData("Total due $50.00")]
    [InlineData("Total due $54.00")] // the payment page added something
    [InlineData("Shop Example Ltd")] // it does not say what the order comes to
    public async Task AnOrderPaidOnAHostedPage_IsOneCharge(string hosted)
    {
        await Press(PlaceOrder, () => Show("t1", "https://checkout.stripe.com/c/1", hosted, "Pay"));
        Assert.Empty(charges);
        await Press(Pay, () => Confirmed());
        Assert.Null(await LookAgain());
        Assert.Equal(hosted.Contains("54") ? 54 : 50, Assert.Single(charges));
        Assert.Empty(notices);
        // The next order at that shop is another one.
        AtTheShop();
        await Press(PlaceOrder, () => Confirmed());
        Assert.Equal(2, charges.Count);
    }

    [Fact]
    public async Task AnOrderPaidOnAHostedPage_IsOneCharge_WithNoLookInBetween()
    {
        var guard = new StewardPurchaseGuard(ledger);
        foreach (var (args, page) in new (string, Action)[]
                 { (PlaceOrder, () => Show("t1", "https://checkout.stripe.com/c/1", "Total due $50.00", "Pay")), (Pay, () => Confirmed()) })
        {
            var attempt = await guard.BeforeAsync(Call("computer_click_text", args));
            page();
            await guard.AfterAsync(Call("computer_click_text", args), attempt, true, Failure.None, "Clicked.");
        }
        Assert.Null(await LookAgain());
        Assert.Equal(50, Assert.Single(charges));
    }

    [Fact]
    public async Task AHostedLoginBeforeThePayment_NeedsTheBudgetOnlyOnce()
    {
        budget = 50;
        await Press(PlaceOrder, () => Show("t1", "https://www.paypal.com/signin", "Log in to PayPal", "Log in"));
        await Do("computer_browser_action", "{\"op\":\"click\",\"name\":\"Log in\"}",
            () => Show("t1", "https://www.paypal.com/webapps/review", "Total $50.00", "Complete Purchase"));
        Assert.Null(await Press(Complete, () => Confirmed()));
        Assert.Null(await LookAgain());
        Assert.Equal(50, Assert.Single(charges));
    }

    [Fact]
    public async Task ReloadingOrLookingUpACodeElsewhere_KeepsThePaymentPartOfItsOrder()
    {
        budget = 50;
        void Login() => Show("t1", "https://www.paypal.com/signin", "Log in to PayPal", "Log in");
        await Press(PlaceOrder, Login);
        await Do("computer_key", "{\"key\":\"F5\"}");
        await Do("computer_navigate", "{\"url\":\"https://mail.example/\",\"newTab\":true}", () => { Show("t2", "https://mail.example/", "Your code"); front = "t2"; });
        front = "t1";
        await Do("computer_navigate", "{\"url\":\"https://mail.example/\"}", () => Show("t1", "https://mail.example/", "Your code"));
        await Do("computer_navigate", "{\"url\":\"https://www.paypal.com/webapps/review\"}",
            () => Show("t1", "https://www.paypal.com/webapps/review", "Total $50.00", "Complete Purchase"));
        Assert.Null(await Press(Complete, () => Confirmed()));
        Assert.Equal(50, Assert.Single(charges));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APaymentWindow_BelongsToTheOrderThatOpenedIt(bool opensAtOnce)
    {
        void Open() { Show("t2", "https://www.paypal.com/checkoutnow", "Total $50.00", "Complete Purchase"); front = "t2"; }
        await Press(PlaceOrder, () => { if (opensAtOnce) Open(); });
        if (!opensAtOnce) { Open(); await Do("computer_screenshot", "{}"); }
        Assert.Empty(charges);
        // The window closes itself; the shop's tab still offers the order, and confirms it a moment later.
        await Press(Complete, () => { tabs.Remove("t2"); front = "t1"; });
        Confirmed();
        await LookAgain();
        Assert.Null(await LookAgain());
        Assert.Equal(50, Assert.Single(charges));
    }

    [Fact]
    public async Task APressHeldInAPaymentWindow_IsChargedOnceTheShopConfirms()
    {
        await Press(PlaceOrder, () => { Show("t2", "https://www.paypal.com/checkoutnow", "Total $50.00", "Complete Purchase"); front = "t2"; });
        await Press(Complete, () => { });
        Assert.Empty(charges);
        tabs.Remove("t2"); front = "t1";
        Assert.Null(await LookAgain());
        Confirmed();
        Assert.NotNull(await LookAgain());
        Assert.Equal(50, Assert.Single(charges));
    }

    [Fact]
    public async Task OrdersOnUnrelatedSites_StaySeparate()
    {
        // Charged without a confirmation; then the agent goes to another shop in the same tab.
        await Press(PlaceOrder, () => Show("t1", "https://shop.example/next", "Working on it"));
        Assert.Single(charges);
        await Do("computer_navigate", "{\"url\":\"https://other.example/checkout\"}", () => Show("t1", "https://other.example/checkout", "Order total $50.00", "Place order"));
        await Press(PlaceOrder, () => Show("t1", "https://other.example/thanks", "Thank you for your order"));
        Assert.Equal(2, charges.Count);
        // And in a tab of its own.
        Show("t2", "https://third.example/checkout", "Order total $50.00", "Place order"); front = "t2";
        await Press(PlaceOrder, () => Show("t2", "https://third.example/thanks", "Thank you for your order"));
        Assert.Equal(3, charges.Count);
    }

    [Fact]
    public async Task TwoShopsPaidThroughTheSameProvider_AreTwoCharges()
    {
        await Press(PlaceOrder, () => Show("t1", "https://checkout.stripe.com/c/1", "Total due $50.00", "Pay"));
        await Press(Pay, () => { });
        await Do("computer_navigate", "{\"url\":\"https://other.example/checkout\",\"newTab\":true}",
            () => { Show("t2", "https://other.example/checkout", "Order total $30.00", "Place order"); front = "t2"; });
        await Press(PlaceOrder, () => Show("t2", "https://checkout.stripe.com/c/2", "Total due $30.00", "Pay"));
        await Press(Pay, () => Show("t2", "https://other.example/thanks", "Thank you for your order"));
        Confirmed();
        await LookAgain();
        Assert.Null(await LookAgain());
        Assert.Equal(new[] { 30.0, 50.0 }, charges.Order());
    }

    [Fact]
    public async Task AnOrderThatIsFreeOnThePaymentPage_CostsNothing()
    {
        await Press(PlaceOrder, () => Show("t1", "https://checkout.stripe.com/c/1", "Due today $0.00", "Pay"));
        await Press(Pay, () => Confirmed());
        Assert.Null(await LookAgain());
        Assert.Empty(charges);
    }

    [Theory]
    [InlineData("computer_key", "{\"key\":\"alt+Left\"}")]
    [InlineData("computer_key", "{\"keys\":[\"Alt\",\"Left\"]}")]
    [InlineData("computer_key", "{\"key\":\"F5\"}")]
    [InlineData("computer_key_down", "{\"key\":\"f5\"}")]
    [InlineData("computer_key_down", "{\"key\":\"alt\"}")]
    [InlineData("computer_cdp", "{\"action\":\"key\",\"key\":\"alt+ArrowLeft\"}")]
    [InlineData("computer_open_browser", "{\"url\":\"https://shop.example/basket\"}")]
    [InlineData("computer_cdp", "{\"action\":\"evaluate\",\"expression\":\"history.back()\"}")]
    [InlineData("computer_browser_action", "{\"op\":\"script\",\"script\":\"location.href = '/cart'\"}")]
    public async Task LeavingAPressThatPlacedNoOrder_ChargesNothing(string tool, string args)
    {
        await Press(PlaceOrder, () => Show("t1", Shop, "Enter your postcode\nOrder total $50.00", "Place order"));
        await Do(tool, args, () => Show("t1", "https://shop.example/basket", "Order total $50.00", "Remove"));
        Assert.Null(await LookAgain());
        Assert.Empty(charges);
        Assert.Empty(notices);
    }

    [Theory]
    [InlineData("computer_key", "{\"key\":\"ctrl + shift + R\"}", true)]
    [InlineData("computer_key", "{\"key\":\"Control+w\"}", true)]
    [InlineData("computer_key", "{\"key\":\"alt+right\"}", true)]
    [InlineData("computer_key", "{\"key\":\"left\"}", false)]
    [InlineData("computer_key", "{\"key\":\"ctrl+left\"}", false)]
    [InlineData("computer_key", "{\"key\":\"r\",\"keys\":[\"ctrl\",\"r\"]}", false)] // the adapter reads 'key' first
    [InlineData("computer_type", "{\"text\":\"alt+left\"}", false)]
    [InlineData("computer_open_browser", "{}", false)]
    [InlineData("computer_launch_app", "{\"shellName\":\"browser\",\"args\":\"https://a.example\"}", true)]
    [InlineData("computer_browser_action", "{\"op\":\"press\",\"key\":\"alt+ArrowLeft\",\"css\":\"body\"}", true)]
    [InlineData("computer_cdp", "{\"action\":\"evaluate\",\"expression\":\"window.location = 'https://a.example'\"}", true)]
    [InlineData("computer_cdp", "{\"action\":\"evaluate\",\"expression\":\"window.location.assign('/a')\"}", true)]
    [InlineData("computer_cdp", "{\"action\":\"evaluate\",\"expression\":\"document.location['href']='/a'\"}", true)]
    [InlineData("computer_cdp", "{\"action\":\"evaluate\",\"expression\":\"location.reload()\"}", true)]
    [InlineData("computer_cdp", "{\"action\":\"evaluate\",\"expression\":\"history.go(-1)\"}", true)]
    [InlineData("computer_cdp", "{\"action\":\"send\",\"method\":\"Runtime.evaluate\",\"params\":{\"expression\":\"location[\\\"href\\\"] = '/a'\"}}", true)]
    [InlineData("computer_cdp", "{\"action\":\"evaluate\",\"expression\":\"location.href === 'x' ? location.pathname : history.length\"}", false)]
    [InlineData("computer_cdp", "{\"action\":\"evaluate\",\"expression\":\"const location = document.title; location.href.replace('a', 'b')\"}", false)]
    public void ReadsWhatLeavesThePage(string tool, string args, bool leaves) =>
        Assert.Equal(leaves, LeavesPage(tool, JObject.Parse(args)));

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
