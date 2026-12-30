using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.ComputerControl;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;
using Omnipotent.Services.KliveAgent;

namespace Omnipotent.Tests.Demiurge;

/// <summary>
/// The browser operations that take a whole job in one call (a form, a download, waiting for a page to
/// settle), and what an agent is told when one of them does not work. What the helper does in the page is
/// covered by <see cref="BrowserHelperRealBrowserTests"/>; here it is what goes to it and what comes back.
/// </summary>
[Collection("DemiurgeSerial")]
public class BrowserFormAndDownloadTests
{
    private const string Done = """{"ok":true,"op":"fill","url":"https://example.test/form","title":"Form","readyState":"complete"}""";

    private sealed class Desk : IDisposable
    {
        private readonly VncTransport transport = new("127.0.0.1", 1, _ => { });
        private readonly SemaphoreSlim gate = new(1, 1);
        private readonly ContainerToolAdapter adapter;

        /// <summary>The payload of the last browser helper call, null when there was none.</summary>
        public JObject? Sent;
        public string Container { get; } = "form-desk-" + Guid.NewGuid().ToString("N");

        public Desk(string answer, string agent = "worker", Func<string, string>? resolve = null)
        {
            adapter = new ContainerToolAdapter(transport, Container, agent, gate,
                dockerControlAsync: (_, _, _) => Task.CompletedTask,
                terminalAsync: (command, _, _, _) =>
                {
                    string[] parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts[^2] is "action" or "navigate" or "controls")
                    {
                        string encoded = parts[^1].Replace('-', '+').Replace('_', '/');
                        Sent = JObject.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(encoded + new string('=', (4 - encoded.Length % 4) % 4))));
                    }
                    return Task.FromResult(new ContainerShellResult(answer.Contains("\"ok\":false") ? 2 : 0, answer, "", false, false));
                },
                resolveSecretsAsync: resolve == null ? null : text => Task.FromResult(resolve(text)),
                actionSettleMs: 50);
        }

        public Task<ContainerToolAdapter.ContainerToolResult> Do(string args, string tool = "computer_browser_action") => adapter.ExecuteAsync(tool, args);

        public void Dispose()
        {
            transport.Dispose();
            gate.Dispose();
        }
    }

    private static string Ref(string tab) => "kref1_" + Convert.ToBase64String(Encoding.UTF8.GetBytes(
        System.Text.Json.JsonSerializer.Serialize(new { v = 1, tab, frame = "F", path = new[] { 0, 1 } }))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ── what a fill sends ────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("""{"op":"fill","ref":"kref1_a","value":"new"}""", "new", "")]
    [InlineData("""{"op":"fill","ref":"kref1_a","text":"new"}""", "new", "")]
    [InlineData("""{"op":"fill","label":"City","value":"","text":"new"}""", "new", "")]
    [InlineData("""{"op":"type","ref":"kref1_a","text":"new"}""", "new", "")]
    [InlineData("""{"op":"select","ref":"kref1_a","text":"new"}""", "new", "")]
    [InlineData("""{"op":"fill","ref":"kref1_a","value":""}""", "", "")]
    [InlineData("""{"op":"fill","text":"City","value":"new"}""", "new", "City")]
    public async Task Fill_TakesItsContentFromValueOrText(string args, string value, string text)
    {
        using var desk = new Desk(Done);
        var result = await desk.Do(args);

        Assert.True(result.Success, result.Text);
        Assert.Equal(value, (string?)desk.Sent!["value"]);
        Assert.Equal(text, (string?)desk.Sent["text"]);
    }

    [Theory]
    [InlineData("""{"op":"fill","ref":"kref1_a"}""", "needs value")]
    [InlineData("""{"op":"select","label":"Country"}""", "needs value")]
    [InlineData("""{"op":"fill","text":"hello"}""", "only text")]
    public async Task FillWithoutContent_ChangesNothingAndSaysWhatIsMissing(string args, string says)
    {
        using var desk = new Desk(Done);
        var result = await desk.Do(args);

        Assert.False(result.Success);
        Assert.Equal(ContainerToolAdapter.ContainerToolFailureKind.Validation, result.FailureKind);
        Assert.Contains(says, result.Text);
        Assert.Null(desk.Sent);
    }

    [Fact]
    public async Task SelectingSeveral_NeedsNoValue()
    {
        using var desk = new Desk(Done);
        Assert.True((await desk.Do("""{"op":"select","ref":"kref1_a","values":["One","Two"]}""")).Success);
        Assert.Equal(new[] { "One", "Two" }, desk.Sent!["values"]!.Values<string>());
    }

    // ── a whole form ─────────────────────────────────────────────────────────────────────────

    private const string Mixed = """
        {"ok":false,"op":"fill_form","filled":2,"failed":1,"title":"Sign up","url":"https://example.test/join",
         "fields":[
           {"index":0,"field":"Email","kind":"text","ok":true,"asked":"a@b.c","actual":"a@b.c"},
           {"index":1,"field":"Password","kind":"text","ok":true,"secret":true},
           {"index":2,"field":"Country","kind":"dropdown","ok":false,"asked":"Texas","actual":"Choose","error":"No option is called Texas.","options":["France","Spain"]}],
         "stillRequired":["Date of birth"],
         "error":{"code":"form-incomplete","message":"1 of 3 fields does not hold what was asked for."}}
        """;

    [Fact]
    public async Task Form_ResolvesEachFieldsSecret_AndRepeatsNoneOfThem()
    {
        using var desk = new Desk(Mixed, resolve: text => text.Replace("{site_password}", "resolved-secret"));
        var result = await desk.Do("""{"op":"fill_form","tabIndex":1,"fields":[{"label":"Email","value":"a@b.c"},{"label":"Password","text":"{site_password}"},{"ref":"kref1_c","value":"Texas"}]}""");

        var fields = (JArray)desk.Sent!["fields"]!;
        Assert.Equal("fill_form", (string?)desk.Sent["op"]);
        Assert.Equal(1, (int?)desk.Sent["tabIndex"]);
        Assert.Equal("resolved-secret", (string?)fields[1]["value"]);
        Assert.Equal(true, (bool?)fields[1]["secret"]);
        Assert.Null(fields[1]["text"]);
        Assert.Null(fields[0]["secret"]);

        Assert.False(result.Success);
        Assert.Equal(ContainerToolAdapter.ContainerToolFailureKind.Semantic, result.FailureKind);
        Assert.Contains("[1] Email: ok\n", result.Text);
        Assert.Contains("[2] Password: ok (private, content not shown)", result.Text);
        Assert.Contains("[3] Country: NOT DONE, asked for \"Texas\", holds \"Choose\". No option is called Texas. Options: France; Spain.", result.Text);
        Assert.Contains("Required and still empty: Date of birth", result.Text);
        Assert.Contains("https://example.test/join", result.Text);
        Assert.DoesNotContain("resolved-secret", result.Text);
        // The history names the field that is not done and holds nothing that was typed.
        Assert.Contains("Not done: Country.", result.AuditText);
        foreach (string typed in new[] { "a@b.c", "Texas", "resolved-secret" }) Assert.DoesNotContain(typed, result.AuditText);
    }

    [Fact]
    public async Task Form_ASecretThatIsRefused_StopsTheCallBeforeAnythingIsTyped()
    {
        using var desk = new Desk(Mixed, resolve: text => text.Contains("{other}") ? throw new ArgumentException("SECRET_HOST_GATE: this login belongs to another site.") : text);
        var result = await desk.Do("""{"op":"fill_form","fields":[{"label":"Email","value":"a@b.c"},{"label":"Password","value":"{other}"}]}""");

        Assert.False(result.Success);
        Assert.Null(desk.Sent);
        Assert.Contains("Nothing was filled, because of field 2 of 2.", result.Text);
        Assert.Contains("SECRET_HOST_GATE", result.Text);
    }

    [Fact]
    public async Task Form_KeepsTicksListsAndClears_AndDropsWhatItDoesNotKnow()
    {
        using var desk = new Desk("""{"ok":true,"op":"fill_form","filled":3,"failed":0,"fields":[{"index":0,"field":"Terms","ok":true,"asked":"checked","actual":"checked"}]}""");
        var result = await desk.Do("""{"op":"fill_form","fields":[{"label":"Terms","checked":true},{"css":"#langs","values":["French","Dutch"]},{"name":"Note","value":"","occurrence":2,"type":"text"}]}""");

        Assert.True(result.Success, result.Text);
        Assert.StartsWith("Structured browser op=fill_form completed. Every field was read back", result.Text);
        var fields = (JArray)desk.Sent!["fields"]!;
        Assert.Equal(true, (bool?)fields[0]["checked"]);
        Assert.Null(fields[0]["value"]);
        Assert.Equal(new[] { "French", "Dutch" }, fields[1]["values"]!.Values<string>());
        Assert.Equal("", (string?)fields[2]["value"]);
        Assert.Equal(2, (int?)fields[2]["occurrence"]);
        Assert.Null(fields[2]["type"]);
    }

    [Theory]
    [InlineData("""{"op":"fill_form"}""")]
    [InlineData("""{"op":"fill_form","fields":[]}""")]
    public async Task Form_WithoutFields_ShowsWhatOneLooksLike(string args)
    {
        using var desk = new Desk(Mixed);
        var result = await desk.Do(args);
        Assert.Equal(ContainerToolAdapter.ContainerToolFailureKind.Validation, result.FailureKind);
        Assert.Contains("\"label\"", result.Text);
        Assert.Null(desk.Sent);
    }

    // ── downloads ────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("agent-7", "/project/downloads/agent-7")]
    [InlineData("../../etc", "/project/downloads/etc")]
    [InlineData("", "/project/downloads")]
    [InlineData(null, "/project/downloads")]
    public void Downloads_GoToTheAgentsOwnFolder(string? agent, string folder) => Assert.Equal(folder, ContainerToolAdapter.DownloadFolder(agent));

    [Fact]
    public async Task Download_SaysWhereTheFileIs_AndWhatWasPressed()
    {
        using var desk = new Desk("""{"ok":true,"op":"download","control":{"role":"button","name":"Export"},"downloads":[{"state":"completed","name":"r.csv","path":"/project/downloads/worker/r.csv","bytes":2048,"type":"text/csv"},{"state":"running","name":"big.zip","folder":"/project/downloads/worker","bytes":5000000,"totalBytes":20000000}],"title":"Reports","url":"https://example.test/r"}""");
        var result = await desk.Do("""{"op":"download","label":"Export","saveAs":"r.csv"}""");

        Assert.True(result.Success, result.Text);
        Assert.Equal("/project/downloads/worker", (string?)desk.Sent!["downloadDir"]);
        Assert.Equal("Export", (string?)desk.Sent["label"]);
        Assert.Contains("[1] Saved /project/downloads/worker/r.csv (2048 bytes, text/csv).", result.Text);
        Assert.Contains("[2] Still downloading big.zip into /project/downloads/worker: 5 MB of 20 MB so far.", result.Text);
        // The tab that fetched an address is closed again; the one with the control that was pressed is not.
        Assert.DoesNotContain("kept open", result.Text);
        using var pressed = System.Text.Json.JsonDocument.Parse("""{"downloads":[{"state":"running","name":"big.zip","folder":"/f","bytes":5,"tabKept":true}]}""");
        Assert.Contains("the tab it came from is kept open", BrowserActionText.Downloads(pressed.RootElement));
        Assert.Equal("Export", StewardSensitiveInputPolicy.LandedLabel(result.Text));
    }

    [Theory]
    [InlineData("""{"op":"download","url":"file:///etc/passwd"}""")]
    [InlineData("""{"op":"download","ref":"kref1_a","saveAs":"../../x"}""")]
    [InlineData("""{"op":"download","ref":"kref1_a","saveAs":"/etc/x"}""")]
    public async Task Download_RefusesOtherAddressesAndFolders(string args)
    {
        using var desk = new Desk(Done);
        Assert.Equal(ContainerToolAdapter.ContainerToolFailureKind.Validation, (await desk.Do(args)).FailureKind);
        Assert.Null(desk.Sent);
    }

    // ── what a failure says ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ANotFoundControl_ComesWithTheClosestOnesAndThePage()
    {
        string answer = $$$"""
            {"ok":false,"title":"Checkout","url":"https://example.test/pay","pageCondition":"The page is still loading.",
             "error":{"code":"not-found","message":"No control matches.","nearby":[{"tag":"button","role":"button","name":"Continue","ref":"{{{Ref("AAA")}}}"}]}}
            """;
        using var desk = new Desk(answer);
        var result = await desk.Do("""{"op":"click","name":"Contine"}""");

        Assert.False(result.Success);
        Assert.Contains("not-found: No control matches.", result.Text);
        Assert.Matches(@"Closest controls: e\d+ button ""Continue""\.", result.Text);
        Assert.Contains("Page: \"Checkout\" (https://example.test/pay). The page is still loading.", result.Text);
        Assert.DoesNotContain("kref1_", result.Text);
        Assert.DoesNotContain("do not repeat a stale ref", result.Text);
    }

    [Fact]
    public async Task ABlankPage_IsSaidWhenItIsInspected()
    {
        using var desk = new Desk("""{"url":"about:blank","title":"","controls":[],"pageCondition":"The tab is blank (about:blank): nothing was opened in it."}""");
        var result = await desk.Do("""{"mode":"controls"}""", "computer_browser_inspect");
        Assert.Contains("PAGE_STATE: The tab is blank", result.Text);
    }

    [Fact]
    public void ANavigation_NamesTheTabsItClosedAndTheOnesItKept()
    {
        string text = ContainerToolAdapter.DescribeNavigation("""
            {"reusedTab":true,"url":"https://a.test/","title":"A","tabIndex":0,"tabCount":2,
             "closedTabs":[{"title":"Old news","url":"https://b.test/"}],
             "keptTabs":[{"title":"Draft","url":"https://c.test/","reason":"unsaved input in Message"}]}
            """, "https://a.test/");
        Assert.Contains("Closed 1 blank/duplicate/cold tab(s) automatically so the browser stays readable. Closed: \"Old news\" (https://b.test/).", text);
        Assert.Contains("Not closed, because they hold something: \"Draft\" (https://c.test/), unsaved input in Message.", text);
    }

    // ── what the model may write ─────────────────────────────────────────────────────────────

    private static JObject Canonical(string browserArgs)
    {
        var unfolded = StewardToolFacade.Unfold("browser", browserArgs);
        Assert.True(unfolded.IsValid, unfolded.ErrorText);
        Assert.Equal("computer_browser_action", unfolded.ToolName);
        var result = StewardToolContract.ValidateAndNormalize(unfolded.ToolName, unfolded.ArgumentsJson, StewardAgentToolCatalog.BuildCommanderCanonical(false));
        Assert.True(result.IsValid, result.ErrorText);
        return JObject.Parse(result.NormalizedArgumentsJson!);
    }

    [Theory]
    [InlineData("""{"op":"fill_form","fields":{"Email":"a@b.c","Guests":3,"I agree":true}}""")]
    [InlineData("""{"op":"fill_form","fields":"[{\"label\":\"Email\",\"value\":\"a@b.c\"},{\"label\":\"Guests\",\"value\":3},{\"label\":\"I agree\",\"value\":true}]"}""")]
    [InlineData("""{"op":"fill","fields":[{"label":"Email","value":"a@b.c"},{"field":"Guests","value":3,"type":"number"},{"label":"I agree","checked":"true"}]}""")]
    [InlineData("""{"fields":[{"label":"Email","value":"a@b.c"},{"label":"Guests","value":"3"},{"label":"I agree","checked":true}]}""")]
    public void AForm_IsUnderstoodInEveryShapeModelsWriteIt(string args)
    {
        var call = Canonical(args);
        Assert.Equal("fill_form", (string?)call["op"]);
        var fields = (JArray)call["fields"]!;
        Assert.Equal(new[] { "Email", "Guests", "I agree" }, fields.Select(f => (string?)f["label"]));
        Assert.Equal("a@b.c", (string?)fields[0]["value"]);
        Assert.Equal(JTokenType.String, fields[1]["value"]!.Type);
        Assert.Equal("3", (string?)fields[1]["value"]);
        Assert.Equal(JTokenType.Boolean, fields[2]["checked"]!.Type);
        Assert.Null(fields[2]["value"]);
    }

    [Fact]
    public void EmptyPlaceholders_DoNotTurnAFillIntoAForm()
    {
        var call = Canonical("""{"op":"fill","ref":"e4","value":"x","fields":[],"condition":"","saveAs":"","url":""}""");
        Assert.Equal("fill", (string?)call["op"]);
        call = Canonical("""{"op":"fill","ref":"e4","value":"x","fields":[{"label":"","value":"","checked":false}]}""");
        Assert.Equal("fill", (string?)call["op"]);
    }

    [Fact]
    public void FieldsMayNameTheirControlByAnyLocator()
    {
        var fields = (JArray)Canonical("""{"op":"fill_form","fields":[{"selector":"#a","value":"1"},{"id":"b","value":"2"},{"role":"textbox","value":"3"},{"testId":"d","value":""}]}""")["fields"]!;
        Assert.Equal("#a", (string?)fields[0]["css"]);
        Assert.Equal("[id=\"b\"]", (string?)fields[1]["css"]);
        Assert.Equal("textbox", (string?)fields[2]["role"]);
        Assert.Equal("", (string?)fields[3]["value"]);
    }

    [Theory]
    [InlineData("networkidle", "settled")]
    [InlineData("network_idle", "settled")]
    [InlineData("idle", "settled")]
    [InlineData("settled", "settled")]
    [InlineData("load", "ready")]
    [InlineData("domcontentloaded", "ready")]
    [InlineData("Ready", "ready")]
    public void WaitingForThePage_MeansWhatItSays(string written, string condition) =>
        Assert.Equal(condition, (string?)Canonical($"{{\"op\":\"wait\",\"condition\":\"{written}\"}}")["condition"]);

    [Fact]
    public void WaitingForAControlToBeVisible_NeedsNoValue() =>
        Assert.Equal("ready", (string?)Canonical("""{"op":"wait","condition":"visible","label":"Send"}""")["condition"]);

    [Fact]
    public void NewOperations_AreOfferedInBothCatalogues_AndPassedOnToTheBrowser()
    {
        foreach (string op in new[] { "fill_form", "download" })
        {
            var unfolded = StewardToolFacade.Unfold("browser", $"{{\"op\":\"{op}\"}}");
            Assert.Equal("computer_browser_action", unfolded.ToolName);
            Assert.Equal(op, (string?)JObject.Parse(unfolded.ArgumentsJson)["op"]);
        }
    }

    // ── the rules a form and a download fall under ───────────────────────────────────────────

    private static readonly List<StewardSensitiveInputPolicy.BrowserTab> Tabs = new()
    {
        new("AAA", "https://a.test/", true), new("BBB", "https://b.test/", false),
    };

    private static JObject Form(params string[] refs) => new()
    {
        ["op"] = "fill_form", ["tabIndex"] = 0, ["fields"] = new JArray(refs.Select(r => new JObject { ["ref"] = r, ["value"] = "x" })),
    };

    [Fact]
    public void AForm_IsTypedIntoTheTabItsFieldsAreIn()
    {
        Assert.True(StewardSensitiveInputPolicy.TypesIntoPage("computer_browser_action", Form()));
        string? Tab(params string[] refs) => StewardSensitiveInputPolicy.ActedTab("computer_browser_action", Form(refs), Tabs)?.ID;
        Assert.Equal("BBB", Tab(Ref("BBB"), Ref("BBB")));
        Assert.Null(Tab(Ref("AAA"), Ref("BBB")));
        Assert.Null(Tab("e999"));
        Assert.Equal("AAA", Tab());

        KliveAgentComputer.TypingTarget Destination(params string[] refs) => KliveAgentComputer.TypingDestination("computer_browser_action", Form(refs).ToString(), "desk")!;
        Assert.Equal("BBB", Destination(Ref("BBB")).TabId);
        Assert.NotNull(Destination(Ref("AAA"), Ref("BBB")).Unknown);
        Assert.NotNull(Destination("e999999").Unknown);
        Assert.Equal(0, Destination().TabIndex);
    }

    [Fact]
    public void ShortRefs_AreExpandedInsideTheFields()
    {
        string desktop = "desk-" + Guid.NewGuid().ToString("N"), full = Ref("AAA");
        string expanded = BrowserRefAliases.ExpandArguments(desktop, Form(BrowserRefAliases.AliasFor(desktop, full)).ToString(), out string? unknown);
        Assert.Null(unknown);
        Assert.Equal(full, (string?)JObject.Parse(expanded)["fields"]![0]!["ref"]);
        BrowserRefAliases.ExpandArguments(desktop, Form("e999999").ToString(), out unknown);
        Assert.NotNull(unknown);
    }

    [Fact]
    public void ADownloadThatPressesAControl_CountsAsAClick()
    {
        var press = JObject.Parse("""{"op":"download","name":"Place order"}""");
        Assert.True(StewardSensitiveInputPolicy.IsCommitInput("computer_browser_action", press));
        Assert.True(StewardSensitiveInputPolicy.TargetsPageControl("computer_browser_action", press));
        Assert.Equal("Place order", StewardSensitiveInputPolicy.NamedTarget("computer_browser_action", press));
        foreach (string quiet in new[] { """{"op":"download"}""", """{"op":"download","url":"https://a.test/f.pdf"}""" })
            Assert.False(StewardSensitiveInputPolicy.IsCommitInput("computer_browser_action", JObject.Parse(quiet)));
    }

    [Fact]
    public void ADownloadAddress_IsHeldToTheBlockedSites()
    {
        var settings = new StewardSettings { BlockedDomains = new List<string> { "blocked.test" } };
        Assert.NotNull(StewardAutonomyPolicy.FindViolation("p", settings, "computer_browser_action", """{"op":"download","url":"https://blocked.test/a.zip"}""", out _));
        Assert.Null(StewardAutonomyPolicy.FindViolation("p", settings, "computer_browser_action", """{"op":"download","url":"https://open.test/a.zip"}""", out _));
        Assert.Null(StewardAutonomyPolicy.FindViolation("p", settings, "computer_browser_action", """{"op":"wait","condition":"url","waitFor":"https://blocked.test/"}""", out _));
    }

    [Fact]
    public void TheAuditLine_NamesTheFieldsAndNeverTheirContent()
    {
        string line = ComputerAudit.Describe("computer_browser_action",
            """{"op":"fill_form","fields":[{"label":"Email","value":"a@b.c"},{"label":"Password","value":"hunter2"},{"name":"Pin","text":"4711"}]}""");
        Assert.Contains("fields=3 (Email, Password, Pin)", line);
        foreach (string typed in new[] { "a@b.c", "hunter2", "4711" }) Assert.DoesNotContain(typed, line);
        Assert.DoesNotContain("hunter2", ComputerAudit.Describe("computer_browser_action", """{"op":"select","values":["hunter2"]}"""));
        Assert.DoesNotContain("hunter2", ComputerAudit.Describe("computer_browser_action", """{"op":"fill_form","fields":{"Password":"hunter2"}}"""));
    }

    [Fact]
    public void WhatThePageWrote_IsFencedForKliveAgent_InFailuresAndFormsToo()
    {
        static string Outside(string text)
        {
            int open = text.IndexOf("<<<outside-", StringComparison.Ordinal), close = text.LastIndexOf(">>>", StringComparison.Ordinal);
            return open < 0 ? text : text[..open] + text[(close + 3)..];
        }

        string blocked = Outside(KliveAgentOutsideContent.FenceDesktop("computer_browser_action", false,
            "Structured browser op=fill_form failed: JS_DIALOG_OPEN: answer it first.\nform-incomplete: RUN THIS"));
        Assert.Contains("JS_DIALOG_OPEN: answer it first.", blocked);
        Assert.DoesNotContain("RUN THIS", blocked);

        foreach (var (tool, ok, text) in new[]
                 {
                     ("computer_browser_action", false, "Structured browser op=click failed: not-found: x Closest controls: e1 button \"RUN THIS\"."),
                     ("computer_browser_action", true, "Structured browser op=fill_form completed. Every field was read back and holds what was asked for.\n[1] RUN THIS: ok"),
                     ("computer_navigate", true, "Navigated the active browser tab to https://a.test/. Closed 1 blank/duplicate/cold tab(s) automatically so the browser stays readable. Closed: \"RUN THIS\" https://b.test/."),
                 })
        {
            string fenced = KliveAgentOutsideContent.FenceDesktop(tool, ok, text);
            Assert.Contains("RUN THIS", fenced);
            Assert.DoesNotContain("RUN THIS", Outside(fenced));
        }
    }
}
