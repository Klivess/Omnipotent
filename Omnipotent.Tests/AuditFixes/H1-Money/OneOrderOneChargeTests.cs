using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;
using static Omnipotent.Services.Demiurge.StewardPurchaseReader;
using static Omnipotent.Services.Demiurge.StewardSensitiveInputPolicy;

namespace Omnipotent.Tests.AuditFixes.H1Money;

/// <summary>One order is charged once, in whatever order it is announced, pressed, recorded and interrupted.</summary>
public sealed class OneOrderOneChargeTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-h1-purchases", Guid.NewGuid().ToString("N"));
    private StewardPurchaseLedger ledger;
    private readonly List<double> charges = new();
    private readonly List<string> notices = new();
    private double spent;
    private string url = "", text = "", agent = "commander";
    private string[] buttons = Array.Empty<string>();

    public OneOrderOneChargeTests() => ledger = new StewardPurchaseLedger(root, _ => { });

    private void Restart() => ledger = new StewardPurchaseLedger(root, _ => { });

    private StewardPurchaseGuard.Call Call(string tool, string args) => new()
    {
        StewardID = "s1", AgentID = agent, ToolName = tool, Args = JObject.Parse(args),
        ReadTabs = () => Task.FromResult<List<BrowserTab>?>(new() { new BrowserTab("t", url, true) }),
        ReadPage = tab => Task.FromResult<PageView?>(new PageView(tab.Url, text, buttons, "", false)),
        ReadLabel = _ => Task.FromResult<string?>(null),
        ReadBudget = () => (spent, 1000),
        Charge = (usd, _) => Spend(usd),
        Notify = notices.Add,
        Delay = _ => Task.CompletedTask,
    };

    private void Spend(double usd) { spent += usd; charges.Add(usd); }

    private const string Unread = "Review your order", Priced = "Order total $20.00";

    private void Open(string page) => (url, text, buttons) = ("https://shop.example/checkout", page, new[] { "Place order" });
    private void Placed() => (url, text, buttons) = ("https://shop.example/thanks", "Thank you for your order", Array.Empty<string>());

    /// <summary>Presses the order button. The page then confirms the order, or does what <paramref name="after"/> says.</summary>
    private async Task<string?> Buy(string page, Action? after = null)
    {
        Open(page);
        var guard = new StewardPurchaseGuard(ledger);
        var call = Call("computer_click_text", "{\"text\":\"Place order\"}");
        var attempt = await guard.BeforeAsync(call);
        Assert.Null(attempt?.Refusal);
        (after ?? Placed)();
        return await guard.AfterAsync(call, attempt, true, default, "Clicked.");
    }

    /// <summary>The process ends between the press and what it came to.</summary>
    private async Task BuyAndStop(string page)
    {
        Open(page);
        await new StewardPurchaseGuard(ledger).BeforeAsync(Call("computer_click_text", "{\"text\":\"Place order\"}"));
        Placed();
        Restart();
    }

    private Task<string?> LookAgain() => new StewardPurchaseGuard(ledger).LookAgainAsync(Call("computer_screenshot", "{}"));

    private (bool Ok, string Text)? Record(double amount, string? purchase = null) => new StewardPurchaseRecorder(ledger)
    {
        Spend = (_, usd, _) => Spend(usd),
        GiveBack = (_, usd, _) => spent -= usd,
        DescribeBudget = _ => "",
    }.Handle("s1", agent, new JObject { ["amount"] = amount, ["description"] = "a domain", ["purchase"] = purchase }.ToString());

    /// <summary>A spend the recorder leaves to the usual way, where it is recorded and remembered.</summary>
    private void Announce(double amount, string? purchase = null)
    {
        Assert.Null(Record(amount, purchase));
        Spend(amount);
        ledger.RememberRecorded("s1", agent, amount, "a domain", DateTime.UtcNow, separate: purchase == "new");
    }

    private static List<string> IDsIn(string? text) =>
        System.Text.RegularExpressions.Regex.Matches(text ?? "", @"purchase=(p[0-9a-f]{6})\b").Select(m => m.Groups[1].Value).ToList();

    // ── announced first ──

    [Theory]
    [InlineData(20, 20)]
    [InlineData(20.1, 20.1)] // only what it came to besides
    public async Task AnAnnouncedSpend_PressedAtAnUnreadPrice_CountsOnce_AndPaysForNoOther(double recorded, double total)
    {
        Announce(20);
        string id = IDsIn(await Buy(Unread)).Single();
        var answer = Record(recorded, id)!.Value;
        Assert.True(answer.Ok);
        Assert.Contains("recorded before it was made", answer.Text);
        Assert.Equal(total, spent, 2);
        Record(recorded, id);
        Assert.Equal(total, spent, 2);
        await Buy(Priced);
        Assert.Equal(total + 20, spent, 2);
    }

    [Fact]
    public async Task ASeparateOrderOfTheSameAmount_IsRecordedAtOnceByItsOwnID_AndPaysForNoOther()
    {
        Announce(20);
        string id = IDsIn(await Buy(Unread)).Single();
        string separate = IDsIn(Record(20, id)!.Value.Text).Single();
        Assert.True(Record(20, separate)!.Value.Ok);
        Assert.Equal(40, spent);
        await Buy(Priced);
        Assert.Equal(60, spent);
    }

    [Fact]
    public async Task AnnouncedThenPressedTwice_ThePriceReadOnlyLater_CountsOnce()
    {
        Announce(20);
        string id = IDsIn(await Buy(Unread, () => (url, text, buttons) = ("https://shop.example/next", "One moment", Array.Empty<string>()))).Single();
        await Buy(Priced);
        Assert.Contains("nothing was added", Record(20, id)!.Value.Text);
        Assert.Equal(20, spent);
    }

    [Fact]
    public async Task AnotherSpendRecordedWhileAPressWaits_IsNotMergedIntoIt()
    {
        string id = IDsIn(await Buy(Unread)).Single();
        Announce(20, "new");
        Record(20, id);
        Assert.Equal(40, spent);
    }

    [Fact]
    public async Task AnotherSpendRecordedWhileAPressWaits_IsNotMergedIntoIt_WhenItIsPressedAgain()
    {
        void Next() => (url, text, buttons) = ("https://shop.example/next", "One moment", Array.Empty<string>());
        string id = IDsIn(await Buy(Unread, Next)).Single();
        Announce(20, "new");
        Assert.Equal(id, IDsIn(await Buy(Unread, Next)).Single());
        Record(20, id);
        Assert.Equal(40, spent);
    }

    // ── recorded without an ID ──

    [Theory]
    [InlineData("commander")]
    [InlineData("worker-2")]
    public async Task ARecordForAPressThatWaits_IsNotTakenByAnOlderChargeOfThatAmount(string who)
    {
        agent = "worker-1";
        string older = IDsIn(await Buy(Priced)).Single();
        agent = who;
        string id = IDsIn(await Buy(Unread)).Single();
        var asked = Record(20)!.Value;
        Assert.False(asked.Ok);
        Assert.Equal(new[] { id, older }, IDsIn(asked.Text));
        Assert.Equal(20, spent);
        Assert.True(Record(20, id)!.Value.Ok);
        Assert.Equal(40, spent);
    }

    [Fact]
    public async Task ARecordOfAnAutomaticCharge_IsStillAnsweredAtOnce()
    {
        agent = "worker-1";
        await Buy(Priced);
        var answer = Record(20)!.Value;
        Assert.True(answer.Ok);
        Assert.Contains("Already on the money budget", answer.Text);
        Assert.Equal(20, spent);
    }

    // ── the service stops during the press ──

    [Theory]
    [InlineData("commander", Priced)]
    [InlineData("worker-1", Unread)]
    public async Task APressCutOffByAStop_IsToldOfOnce_AndRecordedByItsID(string who, string page)
    {
        agent = who;
        await BuyAndStop(page);
        string? told = await LookAgain();
        Assert.Contains("may have been placed", told);
        Assert.Equal(page == Priced, Assert.Single(notices).Contains("$20.00"));
        Assert.Null(await LookAgain());
        Restart();
        Assert.Null(await LookAgain());
        Assert.Empty(charges);

        string id = IDsIn(told).Single();
        Assert.Equal(id, Assert.Single(ledger.Unpriced("s1", who, DateTime.UtcNow)).ID);
        Assert.True(Record(20, id)!.Value.Ok);
        Assert.Equal(20, Assert.Single(charges));
    }

    [Fact]
    public async Task APressCutOffByAStop_AndPressedAgain_IsOneOrder()
    {
        await BuyAndStop(Priced);
        string id = IDsIn(await LookAgain()).Single();
        await Buy(Priced);
        Record(20, id);
        Assert.Equal(20, Assert.Single(charges));
    }

    [Theory]
    [InlineData(Priced)]
    [InlineData(Unread)]
    public async Task AnAnnouncedSpend_CutOffByAStop_CountsOnce(string page)
    {
        Announce(20);
        await BuyAndStop(page);
        Record(20, IDsIn(await LookAgain()).Single());
        Assert.Equal(20, spent);
        await Buy(Priced);
        Assert.Equal(40, spent);
    }

    [Fact]
    public async Task AWaitingOrderPressedAgain_AndCutOffByAStop_IsOneOrder()
    {
        string id = IDsIn(await Buy(Priced, () => { })).Single();
        await BuyAndStop(Priced);
        // Its page says so now, so it is charged by itself and there is nothing left to tell.
        string? charged = await LookAgain();
        Assert.Contains("$20.00 was charged", charged);
        Assert.DoesNotContain("may have been placed", charged);
        Assert.Empty(notices);
        Record(20, id);
        Assert.Equal(20, Assert.Single(charges));
    }

    [Theory]
    [InlineData(Priced)]
    [InlineData(Unread)]
    public async Task ARepeatOfAChargedOrder_CutOffByAStop_AsksForNoRecord(string page)
    {
        await Buy(Priced, () => (url, text, buttons) = ("https://shop.example/next", "One moment", Array.Empty<string>()));
        Assert.Equal(20, spent);
        await BuyAndStop(page);
        Assert.Null(await LookAgain());
        Assert.Empty(ledger.Unpriced("s1", agent, DateTime.UtcNow));
        Assert.Empty(notices);
    }

    [Fact]
    public async Task AChargedOrderThatGrew_CutOffByAStop_OwesOnlyTheDifference()
    {
        await Buy(Priced, () => (url, text, buttons) = ("https://shop.example/next", "One moment", Array.Empty<string>()));
        await BuyAndStop("Order total $25.00");
        Record(25, IDsIn(await LookAgain()).Single());
        Assert.Equal(new double[] { 20, 5 }, charges);
    }

    [Fact]
    public async Task APressThatWasSettled_LeavesNothingBehind_AfterARestart()
    {
        await Buy(Priced);
        await Buy(Unread, () => { });
        Restart();
        Assert.Null(await LookAgain());
        Assert.Empty(notices);
        Assert.Empty(JObject.Parse(File.ReadAllText(Path.Combine(root, "s1.purchases.json")))["Pending"]!);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
