using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;
using static Omnipotent.Services.Demiurge.StewardSensitiveInputPolicy;

namespace Omnipotent.Tests.AuditFixes.P005_Demiurge;

public sealed class ControlReaderTests : IDisposable
{
    /// <summary>The browser helper as far as the reader can see it: like Chromium it lists the tab
    /// last brought to the front first, and everything but evaluate and a frame-tree read brings one there.</summary>
    private sealed class FakeBrowser
    {
        public List<BrowserTab> Tabs = new() { new("news", "https://news.example/", true), new("shop", "https://shop.example/cart", false) };
        public readonly Dictionary<string, string> LabelsByTarget = new();
        public readonly List<JObject> Requests = new();
        public string Page = "Order total $500.00";
        public string? FrameTree;

        public Task<string?> Cdp(object request)
        {
            var asked = JObject.FromObject(request);
            Requests.Add(asked);
            string action = (string)asked["action"]!, target = (string)asked["target"]!, frame = (string?)asked["frameId"] ?? "";
            if (action == "send" && (string?)asked["method"] == "Page.getFrameTree") return Task.FromResult(FrameTree);
            if (action != "evaluate") { Front(target); return Task.FromResult<string?>("{\"ok\":true}"); }
            if ((string)asked["expression"]! == StewardPurchaseReader.PageScript)
                return Task.FromResult<string?>(new JObject
                {
                    ["ok"] = true,
                    ["value"] = new JObject { ["title"] = "", ["text"] = Page, ["buttons"] = new JArray("Place order"), ["focus"] = "", ["paymentFrame"] = false },
                }.ToString());
            string key = frame.Length > 0 ? target + "/" + frame : target;
            return Task.FromResult<string?>(LabelsByTarget.TryGetValue(key, out var label)
                ? new JObject { ["ok"] = true, ["value"] = new JObject { ["total"] = 1, ["frames"] = false, ["labels"] = new JArray(label) } }.ToString()
                : "{\"ok\":true,\"value\":{\"total\":0,\"frames\":true}}");
        }

        public void Front(string id) =>
            Tabs = Tabs.OrderByDescending(t => t.ID == id).Select(t => t with { Active = t.ID == id }).ToList();
    }

    private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-p005-controls", Guid.NewGuid().ToString("N"));
    private readonly FakeBrowser browser = new();

    private static string Ref(string tab, string frame, string endpoint) => "kref1_" + Convert.ToBase64String(Encoding.UTF8.GetBytes(
        $"{{\"v\":1,\"tab\":\"{tab}\",\"frame\":\"{frame}\",\"endpoint\":\"{endpoint}\",\"path\":[0,1,-1,2],\"sig\":\"x\"}}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private StewardPurchaseGuard.Call Call(string tool, JObject args, double budget)
    {
        var reader = new StewardControlReader(browser.Cdp);
        return new()
        {
            StewardID = "s1", AgentID = "commander", ToolName = tool, Args = args,
            ReadTabs = () => Task.FromResult<List<BrowserTab>?>(browser.Tabs),
            ReadPage = reader.ReadPageAsync,
            ReadLabel = tab => reader.ReadLabelAsync(tab, tool, args),
            ReadBudget = () => (0, budget), Charge = (_, _) => { }, Notify = _ => { }, Delay = _ => Task.CompletedTask,
        };
    }

    [Theory]
    [InlineData("computer_browser_action", "{\"op\":\"click\",\"name\":\"Continue\",\"tabIndex\":1}")]
    [InlineData("computer_click_browser_control", "{\"css\":\"#go\",\"tabIndex\":1}")]
    [InlineData("computer_cdp", "{\"action\":\"click\",\"selector\":\"#go\",\"tabIndex\":1}")]
    public async Task ReadingTheLabel_LeavesTheTabsInOrder_SoTheClickLandsOnTheTabItWasAimedAt(string tool, string json)
    {
        var args = JObject.Parse(json);
        foreach (string label in new[] { "Continue", "Place order" })
        {
            browser.LabelsByTarget["shop"] = label;
            Assert.Null((await new StewardPurchaseGuard(new StewardPurchaseLedger(root, _ => { })).BeforeAsync(Call(tool, args, 1000)))!.Refusal);
            // What the adapter does next: resolve the same arguments against the tabs as they are now.
            Assert.Equal("shop", ActedTab(tool, args, browser.Tabs)!.ID);
        }
        Assert.NotEmpty(browser.Requests);
        Assert.All(browser.Requests, r => Assert.Equal("shop", (string?)r["target"]));
        // The fake does re-order when a tab is brought to the front, as op=locate does.
        browser.Front("shop");
        Assert.Equal("news", ActedTab(tool, args, browser.Tabs)!.ID);
    }

    [Fact]
    public async Task ARefOnAnOrdinaryAddress_IsRefusedOverBudget_AndPassesWithinIt()
    {
        var args = new JObject { ["op"] = "click", ["ref"] = Ref("shop", "main", "shop") };
        browser.LabelsByTarget["shop/main"] = "Place order";
        var guard = new StewardPurchaseGuard(new StewardPurchaseLedger(root, _ => { }));
        Assert.Contains("$500.00", (await guard.BeforeAsync(Call("computer_browser_action", args, 20)))!.Refusal);
        Assert.Null((await guard.BeforeAsync(Call("computer_browser_action", args, 500)))!.Refusal);
    }

    [Fact]
    public async Task ARefInAnotherSitesFrame_IsReadInThatFramesOwnTarget()
    {
        browser.LabelsByTarget["pay-frame"] = "Pay $500.00";
        var reader = new StewardControlReader(browser.Cdp);
        Assert.Equal("Pay $500.00", await reader.ReadLabelAsync(browser.Tabs[1], "computer_browser_action",
            new JObject { ["op"] = "click", ["ref"] = Ref("shop", "pay-frame", "pay-frame") }));
        Assert.Null(await reader.ReadLabelAsync(browser.Tabs[1], "computer_browser_action", new JObject { ["op"] = "click", ["ref"] = "kref1_broken" }));
        Assert.Null(await reader.ReadLabelAsync(browser.Tabs[1], "computer_browser_action",
            new JObject { ["op"] = "click", ["ref"] = Ref("news", "main", "news") }));
    }

    [Fact]
    public async Task ALocator_IsLookedForInTheFramesToo()
    {
        browser.FrameTree = "{\"ok\":true,\"result\":{\"frameTree\":{\"frame\":{\"id\":\"main\"},\"childFrames\":[{\"frame\":{\"id\":\"a\"},\"childFrames\":[{\"frame\":{\"id\":\"b\"}}]}]}}}";
        browser.LabelsByTarget["shop/b"] = "Pay now";
        Assert.Equal("Pay now", await new StewardControlReader(browser.Cdp).ReadLabelAsync(browser.Tabs[1], "computer_browser_action",
            new JObject { ["op"] = "click", ["role"] = "button" }));
    }

    [Fact]
    public void AClickGivenAPoint_IsNotTakenForTheControlItNames()
    {
        Assert.False(TargetsPageControl("computer_cdp", JObject.Parse("{\"action\":\"click\",\"name\":\"Cancel\",\"x\":5,\"y\":6}")));
        Assert.True(TargetsPageControl("computer_cdp", JObject.Parse("{\"action\":\"click\",\"name\":\"Cancel\"}")));
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
