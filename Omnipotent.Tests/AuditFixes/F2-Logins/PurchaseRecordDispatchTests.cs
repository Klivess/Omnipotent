using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.Demiurge;
using DemiurgeService = Omnipotent.Services.Demiurge.Demiurge;

namespace Omnipotent.Tests.AuditFixes.F2Logins;

/// <summary>record_money_spend through the service's own dispatch, on the real budget.</summary>
[Collection("DemiurgeSerial")]
public sealed class PurchaseRecordDispatchTests : IDisposable
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private readonly string temp = Path.Combine(Path.GetTempPath(), "omnipotent-f2-dispatch", Guid.NewGuid().ToString("N"));
    private readonly DemiurgeService svc = new();
    private readonly Steward steward;
    private readonly StewardPurchaseLedger purchases;

    public PurchaseRecordDispatchTests()
    {
        void Set(string name, object value) => typeof(DemiurgeService).GetProperty(name)!.SetValue(svc, value);
        // No other service is running.
        var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
        manager.activeServices = new List<OmniService>();
        typeof(OmniService).GetField("serviceManager", Private | BindingFlags.Public)!.SetValue(svc, manager);
        Set(nameof(DemiurgeService.Store), new StewardStore(_ => { }));
        Set(nameof(DemiurgeService.EventLog), new StewardEventLogStore(_ => { }));
        Set(nameof(DemiurgeService.Settings), new StewardSettingsStore());
        Set(nameof(DemiurgeService.Gates), new StewardGateManager(svc.EventLog, _ => { }));
        Set(nameof(DemiurgeService.Directives), new StewardDirectiveStore(_ => { }, Path.Combine(temp, "directives")));
        Set(nameof(DemiurgeService.Budget), NewBudget());
        steward = svc.Store.CreateSteward("t", "goal", 100, moneyBudgetUsd: 30, moneyAutonomousThresholdUsd: 0, subAgentCap: 4);
        steward.Status = StewardStatus.Active;
        svc.Store.SaveSteward(steward);
        purchases = (StewardPurchaseLedger)typeof(DemiurgeService).GetProperty("PurchaseLedger", Private)!.GetValue(svc)!;
    }

    private StewardBudgetLedger NewBudget() => new(svc.Store, svc.EventLog,
        new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { });

    private Task<CommanderToolResult> Record(string agent, double amount, string? purchase = null) =>
        svc.CommanderToolDispatch(steward, agent, "w", "record_money_spend",
            new JObject { ["amount"] = amount, ["description"] = "a lamp", ["purchase"] = purchase }.ToString(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20)); // an approval would wait for hours

    private List<string> Events(string part) => svc.EventLog.ReadTail(steward.StewardID, 100).Select(e => e.Text ?? "").Where(t => t.Contains(part)).ToList();

    [Theory]
    [InlineData("commander")]
    [InlineData("worker-1")]
    public async Task MoneyAlreadySpent_IsRecordedWithoutAnApproval_WithOneNoticeOverTheBudget(string agent)
    {
        string id = purchases.NoteUnpriced(steward.StewardID, new(agent, "shop.example", "t"), true, "a press", DateTime.UtcNow);
        Assert.True((await Record(agent, 45, id)).Succeeded);
        Assert.Equal(45, svc.Budget.GetSpend(steward.StewardID).MoneySpendUsd);
        Assert.Single(Events("$45.00 of a $30.00 money budget"));
        Assert.Empty(svc.Gates.ListPending(steward.StewardID));
        Assert.True((await Record(agent, 45, id)).Succeeded);
        Assert.Equal(45, svc.Budget.GetSpend(steward.StewardID).MoneySpendUsd);
    }

    [Fact]
    public async Task ASpendMarkedNew_IsRecordedBesideAPressThatWaits()
    {
        (steward.MoneyBudgetUsd, steward.MoneyAutonomousThresholdUsd) = (500, 300);
        svc.Store.SaveSteward(steward);
        string id = purchases.Hold(steward.StewardID, new("commander", "shop.example", "t"), 0, false, "a press", new() { TabID = "t" }, DateTime.UtcNow);
        Assert.False((await Record("commander", 200)).Succeeded);
        Assert.Equal(0, svc.Budget.GetSpend(steward.StewardID).MoneySpendUsd);
        Assert.True((await Record("commander", 200, "new")).Succeeded);
        Assert.Equal(200, svc.Budget.GetSpend(steward.StewardID).MoneySpendUsd);
        var waiting = purchases.Find(steward.StewardID, id)!;
        Assert.Equal(0, waiting.ChargedUsd);
        Assert.NotNull(waiting.Watch);
        Assert.True((await Record("commander", 50, id)).Succeeded);
        Assert.Equal(250, svc.Budget.GetSpend(steward.StewardID).MoneySpendUsd);
    }

    [Fact]
    public async Task AWorkersOtherSpends_AreRefusedAtOnce_AndOpenNoApproval()
    {
        Assert.False((await Record("worker-1", 5)).Succeeded);
        Assert.False((await Record("worker-1", 5, "new")).Succeeded);
        Assert.Empty(svc.Gates.ListPending(steward.StewardID));
        Assert.Equal(0, svc.Budget.GetSpend(steward.StewardID).MoneySpendUsd);
    }

    [Theory]
    [InlineData(GateDecision.Deny, false, 20)]   // nothing was recorded, although another agent's charge came in meanwhile
    [InlineData(GateDecision.Approve, true, 0)] // recorded, although another charge was taken back meanwhile
    public async Task OnlyASpendThatWasBooked_PaysForThePressThatFollows(GateDecision decision, bool takenBack, double due)
    {
        steward.MoneyBudgetUsd = 500;
        svc.Store.SaveSteward(steward);
        svc.Budget.RecordMoneySpend(steward.StewardID, 25, "earlier");
        var recording = Record("commander", 20);
        while (svc.Gates.ListPending(steward.StewardID).Count == 0 && !recording.IsCompleted) await Task.WhenAny(Task.Delay(10), recording);
        Assert.False(recording.IsCompleted);
        if (takenBack) svc.Budget.TakeBackMoneySpend(steward.StewardID, 25, "taken back");
        else svc.Budget.RecordMoneySpend(steward.StewardID, 25, "bought by worker-1");
        Assert.True(svc.Gates.ResolveGate(steward.StewardID, svc.Gates.ListPending(steward.StewardID).Single().GateID, new GateResolution(decision, "", "Klives")));
        Assert.Equal(decision == GateDecision.Approve, (await recording).MoneyRecorded);
        Assert.Equal(due, purchases.Outstanding(steward.StewardID, new("worker-1", "shop.example", "t"), 20, false, DateTime.UtcNow));
    }

    [Fact]
    public async Task ATestOrder_IsTakenBack_AndStaysSoWhenTheBudgetIsAddedUpAgain()
    {
        string id = purchases.Book(steward.StewardID, new("commander", "shop.example", "t"), 20, false, true, "a test order", DateTime.UtcNow,
            usd => svc.Budget.RecordMoneySpend(steward.StewardID, usd, "a test order")).Entry.ID;
        Assert.Equal(20, svc.Budget.GetSpend(steward.StewardID).MoneySpendUsd);
        Assert.True((await Record("commander", 0, id)).Succeeded);
        Assert.Equal(0, svc.Budget.GetSpend(steward.StewardID).MoneySpendUsd);
        Assert.Single(Events("lowered the automatic charge"));

        string dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory);
        foreach (string file in Directory.GetFiles(dir, steward.StewardID + ".ledger.json*")) File.WriteAllText(file, "{broken");
        Assert.Equal(0, NewBudget().GetSpend(steward.StewardID).MoneySpendUsd);
    }

    [Theory]
    [InlineData(GateDecision.Approve, true)]
    [InlineData(GateDecision.Deny, false)]
    public void OnlyARealApproval_LetsAPurchasePast(GateDecision decision, bool passes)
    {
        typeof(DemiurgeService).GetMethod("RememberApprovedPurchase", Private)!.Invoke(svc, new object[]
        {
            new StewardGate { StewardID = steward.StewardID, Kind = "action", Title = "Buy the licence for $60", Description = "" },
            new GateResolution(decision, "", "Klives"),
        });
        Assert.Equal(passes, purchases.TakeApproval(steward.StewardID, "worker-1", 60, false, DateTime.UtcNow));
    }

    public void Dispose()
    {
        try { Directory.Delete(temp, recursive: true); } catch { }
        foreach (string file in Directory.GetFiles(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), steward.StewardID + ".*", SearchOption.AllDirectories))
            try { File.Delete(file); } catch { }
    }
}
