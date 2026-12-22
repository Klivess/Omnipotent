using System.Reflection;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveAgent.V2;
using Omnipotent.Services.OmniTrader.Api;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using TraderService = Omnipotent.Services.OmniTrader.OmniTrader;

namespace Omnipotent.Tests.KliveAgentV2;

/// <summary>
/// KliveAgent v2's parts (29 Nov 2026): results that are never cut off silently, the catalog of every route
/// with the parameters its handler reads, search that finds DSharpPlus's voice extension from "join voice
/// channel", Klives's ask-only-for-deletes-money-and-unnamed-messages policy, and the prompt and judge that
/// never tell the model to stop.
/// </summary>
public sealed class KliveAgentV2PartsTests
{
    // ── Results ──

    [Fact]
    public void ABigList_ShowsItsFirstItems_SaysHowManyThereAre_AndPages()
    {
        var store = new AgentResultStore { InlineBudgetChars = 600 };
        var items = new JArray(Enumerable.Range(1, 314).Select(i => new JObject { ["id"] = "dep" + i, ["status"] = i % 4 == 0 ? "Stopped" : "Running", ["notes"] = new string('x', 50) }));
        var stored = store.Add("call_route", true, new JObject { ["total"] = 314, ["deployments"] = items }.ToString(), 120);

        string view = store.View(stored);
        Assert.StartsWith($"[{stored.Id} | ok | 120 ms | 314 items]", view);
        Assert.Contains("\"total\":314", view);
        Assert.Contains("of 314 items", view);
        Assert.Contains($"read_result id:\"{stored.Id}\"", view);

        string page2 = store.Read(stored.Id, page: 2, pageSize: 50);
        Assert.Contains("items 51-100 of 314", page2);
        Assert.Contains("\"dep51\"", page2);

        string stopped = store.Read(stored.Id, where: "status=Stopped", select: "id");
        Assert.Contains("of 78 matching", stopped);
        Assert.Contains("\"id\": \"dep4\"", stopped.Replace("\"id\":\"", "\"id\": \""));
        Assert.DoesNotContain("notes", stopped);

        string ids = store.Read(stored.Id, select: "$.deployments[?(@.status=='Stopped')].id");
        Assert.Contains("of 78 values", ids);
    }

    [Fact]
    public void LongText_ShowsItsStart_AndHowMuchFollows()
    {
        var store = new AgentResultStore { InlineBudgetChars = 100 };
        var stored = store.Add("shell", true, string.Join("\n", Enumerable.Range(1, 500).Select(i => $"line {i} C:\\Users\\nourd\\folder{i}")));
        string view = store.View(stored);
        Assert.Contains("more chars", view);
        Assert.Contains("folder123", store.Read(stored.Id, where: "folder123$"));
        Assert.Contains("lines 1-1 of 1", store.Read(stored.Id, where: "folder123$"));
    }

    [Fact]
    public void ASmallResult_ComesWhole()
    {
        var store = new AgentResultStore();
        var stored = store.Add("find", true, "route:GET /api/omnitrader/deployments — OmniTrader › Deployments");
        Assert.EndsWith("route:GET /api/omnitrader/deployments — OmniTrader › Deployments", store.View(stored));
        Assert.Contains("No result called \"r99\"", store.Read("r99"));
    }

    // ── Routes ──

    [Theory]
    [InlineData("GET", "/api/omnitrader/deployments", "Read")]
    [InlineData("POST", "/memescraper/deleteInstagramSource", "Destructive")]
    [InlineData("GET", "/memescraper/deleteInstagramSource", "Destructive")]
    [InlineData("DELETE", "/klivecloud/item", "Destructive")]
    [InlineData("POST", "/klivechat/send", "Messaging")]
    [InlineData("POST", "/api/omnitrader/firm/orders/place", "Money")]
    [InlineData("POST", "/omniblox/games/create", "Write")]
    [InlineData("GET", "/timemanager/prefiretask", "Write")]
    public void Routes_AreClassedByWhatCallingThemDoes(string method, string path, string expected) =>
        Assert.Equal(Enum.Parse<ActionSafety>(expected), RouteCatalog.Classify(method, path, path.Contains("omnitrader") ? PermissionTier.Critical : PermissionTier.Act,
            path.Contains("omnitrader") ? "omnitrader.orders.place" : "x.y.z"));

    [Theory]
    // A word about money needs a permission that is about money too: a page order is not a purchase.
    [InlineData("/omniblox/orders/sort", PermissionTier.Act, "omniblox.games.edit", "Write")]
    [InlineData("/klivecloud/transfer", PermissionTier.Manage, "klivecloud.files.write", "Write")]
    // Either half of the rule is enough by itself: the critical tier, or a trading service's permission.
    [InlineData("/somewhere/orders/place", PermissionTier.Critical, "somewhere.orders.place", "Money")]
    [InlineData("/api/omnitrader/firm/order/propose", PermissionTier.Act, "omnitrader.signals.submit", "Money")]
    [InlineData("/cs2/listing/relist", PermissionTier.Manage, "cs2.positions.manage", "Money")]
    public void AMoneyWord_CountsWithACriticalOrTradingPermission(string path, PermissionTier tier, string key, string expected) =>
        Assert.Equal(Enum.Parse<ActionSafety>(expected), RouteCatalog.Classify("POST", path, tier, key));

    [Fact]
    public async Task OmniTradersRealOrderRoutes_AreClassedAsMoney()
    {
        // The table OmniTrader really registers, so a route or permission renamed there is caught here.
        var api = new ApiService();
        var trader = new TraderService();
        typeof(TraderService).GetField("routeApi", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(trader, api);
        await new FirmRoutes(trader).RegisterAsync();
        var catalog = RouteCatalog.Build(api.DescribeRoutes(), source: null);

        var orders = catalog.Where(r => r.Method != "GET" && r.PermissionKey == OmniTraderPerms.OrdersPlace.Key).ToList();
        foreach (string id in new[] { "POST /api/omnitrader/firm/order/propose", "POST /api/omnitrader/firm/order/approve", "POST /api/omnitrader/firm/order/cancel" })
            Assert.Contains(orders, r => r.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        Assert.All(orders, r => Assert.True(r.Safety == ActionSafety.Money, $"{r.Id} is classed {r.Safety}"));

        // Looking at orders is not spending.
        var reading = catalog.Where(r => r.Method == "GET" && r.PermissionKey == OmniTraderPerms.OrdersRead.Key).ToList();
        Assert.NotEmpty(reading);
        Assert.All(reading, r => Assert.Equal(ActionSafety.Read, r.Safety));
    }

    [Fact]
    public void AHandlersParameters_AreReadFromItsSource()
    {
        const string source = """
            await CreateRoute("/kliveagent/chat/pending", async (req) =>
            {
                string requestId = req.userParameters["requestId"];
                string conversationId = req.userParameters.Get("conversationId");
                int waitMs = ParseInt(req, "waitMs", 0, 0, 20000);
                var body = JsonConvert.DeserializeObject<AgentChatRequest>(req.userMessageContent);
                string extra = body2["note"].ToString();
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);
            """;
        var index = new RouteSourceIndex();
        index.AddFile("Services/KliveAgent/KliveAgentRoutes.cs", source);
        var handler = index.FindHandler("/kliveagent/chat/pending", "GET");
        Assert.NotNull(handler);
        var (parameters, bodyType) = RouteCatalog.ReadParameters(handler!.Source);
        Assert.Contains(parameters, p => p.Name == "requestId" && p.Where == "query");
        Assert.Contains(parameters, p => p.Name == "conversationId" && p.Where == "query");
        Assert.Contains(parameters, p => p.Name == "waitMs" && p.Where == "query");
        Assert.Equal("AgentChatRequest", bodyType);
        Assert.Contains(parameters, p => p.Where == "body" && p.Name.Equals("message", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ARouteBuiltFromAPrefix_IsFoundByItsLiteralEnding()
    {
        var index = new RouteSourceIndex();
        index.AddFile("Services/OmniscienceV3/Api/PeopleRoutes.cs", """
            Get("/people/get", Perms.PeopleView, async (req, ct) => { var id = req.userParameters.Get("id"); }, ct);
            """);
        var handler = index.FindHandler("/omniscience/v3/people/get", "GET");
        Assert.NotNull(handler);
        Assert.Contains(RouteCatalog.ReadParameters(handler!.Source).Parameters, p => p.Name == "id");
    }

    [Fact]
    public void RoutesThatStartAKliveAgentRun_AreNotCallable()
    {
        Assert.NotNull(RouteCatalog.ExclusionFor("POST", "/kliveagent/chat"));
        Assert.Null(RouteCatalog.ExclusionFor("GET", "/kliveagent/conversations"));
    }

    // ── Catalog ──

    private static RouteEntry Route(string method, string path, string service, string title, ActionSafety safety = ActionSafety.Read, params string[] parameters) =>
        new(path, method, "route", service.ToLowerInvariant() + ".x", service, "Area", title, "", PermissionTier.Read, false, safety,
            parameters.Select(p => new RouteParameter(p, "query", null)).ToList(), true, null, null, null, null, null);

    private static OmniCatalog Catalog() => new(
        new[]
        {
            Route("GET", "/api/omnitrader/deployments", "OmniTrader", "View deployments"),
            Route("GET", "/omniscience/v3/messages/get", "Omniscience", "Read a message", parameters: "id"),
            Route("POST", "/klivecloud/item/delete", "KliveCloud", "Delete items", ActionSafety.Destructive, "id"),
        },
        Array.Empty<ServiceEntry>(),
        new[] { typeof(DSharpPlus.VoiceNext.VoiceNextExtension).Assembly, typeof(DSharpPlus.DiscordClient).Assembly });

    [Fact]
    public void JoinVoiceChannel_FindsTheVoiceNextExtension()
    {
        var hits = Catalog().Find("join discord voice channel", max: 15);
        Assert.Contains(hits, h => h.Kind == "extension" && h.Title.Contains("ConnectAsync"));
    }

    [Fact]
    public void Routes_AreFoundByWhatTheyDo_AndAWrongGuessGetsTheNearestRealOnes()
    {
        var catalog = Catalog();
        Assert.Equal("route:GET /api/omnitrader/deployments", catalog.Find("how many strategies are deployed on omnitrader", kinds: "route")[0].Id);
        Assert.Contains("GET /api/omnitrader/deployments", catalog.NearRoutes("/omnitrader/deployments"));
        Assert.NotNull(catalog.Route("get", "/api/omnitrader/deployments/"));
        string described = catalog.Describe("route:GET /omniscience/v3/messages/get");
        Assert.Contains("Query: id", described);
        Assert.Contains("call_route method:\"GET\"", described);
    }

    [Fact]
    public void AType_ListsItsExtensionMethods()
    {
        string described = Catalog().Describe("type:DSharpPlus.Entities.DiscordChannel");
        Assert.Contains("ConnectAsync", described);
        Assert.Contains("DSharpPlus.VoiceNext", described);
    }

    // ── Policy ──

    [Fact]
    public void TheRequestIsTheApproval_ExceptForDeletesMoneyAndUnnamedMessages()
    {
        var delete = Route("POST", "/klivecloud/item/delete", "KliveCloud", "Delete", ActionSafety.Destructive);
        Assert.Equal(PolicyVerdict.Hold, ActionPolicy.ForRoute(delete, ActionWords.Typed("how full is my cloud?")).Verdict);
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForRoute(delete, ActionWords.Typed("delete the old backups")).Verdict);

        var send = Route("POST", "/klivechat/send", "KliveChat", "Send", ActionSafety.Messaging);
        Assert.Equal(PolicyVerdict.Hold, ActionPolicy.ForRoute(send, ActionWords.Typed("how is omnitrader doing")).Verdict);
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForRoute(send, ActionWords.Typed("reply to that message with Me.")).Verdict);

        var read = Route("GET", "/api/omnitrader/deployments", "OmniTrader", "View");
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForRoute(read, ActionWords.Typed("anything")).Verdict);
    }

    [Fact]
    public void Scripts_AreHeldOnlyForWhatTheRequestDidntAskFor_AndNeverEditSource()
    {
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForScript("var c = Service<KliveBotDiscord>().Client; await ch.ConnectAsync();", ActionWords.Typed("join the voice channel")).Verdict);
        Assert.Equal(PolicyVerdict.Hold, ActionPolicy.ForScript("File.Delete(path);", ActionWords.Typed("why is the C drive full?")).Verdict);
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForScript("File.Delete(path);", ActionWords.Typed("clear the temp files")).Verdict);
        Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForScript(@"File.WriteAllText(@""C:\Projects\Software\Omnipotent\Omnipotent\Services\KliveBot\Bot.cs"", code);", ActionWords.Typed("add voice to the bot")).Verdict);
        Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForScript("var l = new HttpListener(); l.Prefixes.Add(\"http://+:18443/\");", ActionWords.Typed("share the file")).Verdict);
        Assert.Equal(PolicyVerdict.Hold, ActionPolicy.ForShell("Remove-Item C:\\Windows\\Temp\\* -Recurse", ActionWords.Typed("what's using the disk")).Verdict);
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForShell("Get-ChildItem C:\\ -Force", ActionWords.Typed("what's using the disk")).Verdict);
    }

    [Fact]
    public void AskKlives_IsOnlyForTheReasonsHeGave()
    {
        Assert.True(ActionPolicy.MayAsk("delete"));
        Assert.True(ActionPolicy.MayAsk("human_check"));
        Assert.False(ActionPolicy.MayAsk("ambiguous"));
        Assert.False(ActionPolicy.MayAsk(""));
    }

    // ── Prompt and judge ──

    [Fact]
    public void ThePrompt_NeverSaysStop_AndKeepsTheDateAfterTheCacheBreakpoint()
    {
        Assert.DoesNotContain("answer NOW", V2Prompt.Stable);
        Assert.DoesNotContain("STOP", V2Prompt.Stable);
        Assert.Contains("request is your approval", V2Prompt.Stable);
        Assert.Contains("never edit Omnipotent's source", V2Prompt.Stable);
        string built = V2Prompt.Build("KliveBotDiscord: VoiceNext ships", new DateTime(2026, 11, 29, 15, 15, 0, DateTimeKind.Utc));
        int marker = built.IndexOf(Omnipotent.Services.KliveLLM.KliveLLM.CacheBreakpointMarker, StringComparison.Ordinal);
        Assert.True(marker > 0);
        Assert.True(built.IndexOf("2026-11-29", StringComparison.Ordinal) > marker);
        Assert.True(built.IndexOf("VoiceNext ships", StringComparison.Ordinal) > marker);
        Assert.DoesNotContain("STOP", KliveAgentV2Engine.TextIsNotAnEnd);
        Assert.Contains("ends only when you call finish", KliveAgentV2Engine.TextIsNotAnEnd);
    }

    [Fact]
    public void TheFirstTurn_CarriesRecentHistory_WithoutRepeatingTheRequest()
    {
        var conversation = new AgentConversation
        {
            ConversationId = "c",
            Messages = new List<AgentMessage>
            {
                new() { Role = AgentMessageRole.User, Content = "Join voice channel 1463678795113300000", SenderName = "Klives" },
                new() { Role = AgentMessageRole.Agent, Content = "Should I join with the browser account?" },
                new() { Role = AgentMessageRole.User, Content = "Dude you have access to a discord bot.", SenderName = "Klives" },
            },
        };
        string turn = V2Prompt.FirstTurn(conversation, "Dude you have access to a discord bot.", "Klives");
        Assert.Contains("Join voice channel 1463678795113300000", turn);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(turn, "Dude you have access"));
        Assert.EndsWith("Dude you have access to a discord bot.", turn);
    }

    [Theory]
    [InlineData("hello", false)]
    [InlineData("thanks!", false)]
    [InlineData("Join voice channel 1463678795113300000 in the hypixel discord server", true)]
    [InlineData("why is the C drive nearly full?", true)]
    public void WithoutTheModel_OnlyGreetingsAreChat(string message, bool goal) =>
        Assert.Equal(goal, V2Judge.Heuristic(message).IsGoal);

    [Fact]
    public void TheJudgesJson_IsReadFromAnswersWithProseAround()
    {
        Assert.Equal("goal", (string?)V2Judge.ParseJson("Sure: {\"kind\":\"goal\",\"doneWhen\":\"the bot is in the channel\"} done")!["kind"]);
        Assert.Null(V2Judge.ParseJson("no json here"));
    }

    // ── Typed script helpers ──

    [Fact]
    public void Private_ReadsNonPublicMembers_UpTheHierarchy()
    {
        var globals = new ScriptGlobals(null!);
        var target = new Derived();
        Assert.Equal(42, globals.Private(target, "secret"));
        Assert.Throws<MissingMemberException>(() => globals.Private(target, "nothing"));
    }

    private class Base { private int secret = 42; public int Touch() => secret; }
    private sealed class Derived : Base { }
}
