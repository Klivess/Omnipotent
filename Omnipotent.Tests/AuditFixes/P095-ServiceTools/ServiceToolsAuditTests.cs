using System.Globalization;
using System.Reflection;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAgent.V2;
using Omnipotent.Services.ServiceTools;
using RouteDescriptor = Omnipotent.Services.KliveAPI.KliveAPI.RouteDescriptor;

namespace Omnipotent.Tests.AuditFixes.ServiceTools;

[OmniServiceTools("auditfake", "Takes the argument shapes the audit found mangled.")]
public sealed class AuditFakeService : OmniService
{
    public DateTime When { get; private set; }
    public string? Label { get; private set; }
    public List<string>? Ids { get; private set; }
    public List<int>? Numbers { get; private set; }

    [OmniTool("at", "Records a moment and a text.", Mutating = true)]
    public string At(DateTime when, string label = "")
    {
        When = when;
        Label = label;
        return "ok";
    }

    [OmniTool("ids", "Records two lists.", Mutating = true)]
    public string SetIds(List<string>? ids = null, List<int>? numbers = null)
    {
        Ids = ids;
        Numbers = numbers;
        return "ok";
    }
}

public class ServiceToolsAuditTests
{
    private static readonly OmniToolRegistry Registry = OmniToolRegistry.Build(typeof(AuditFakeService).Assembly);

    private static async Task<(OmniToolInvocation Result, AuditFakeService Service)> Call(string json, bool universal = false)
    {
        var service = new AuditFakeService();
        typeof(OmniService).GetField("ServiceActive", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(service, true);
        var invoker = new OmniToolInvoker(Registry, () => new List<OmniService> { service });
        if (!universal) return (await invoker.ExecuteToolAsync("auditfake", json, CancellationToken.None), service);
        // The way omniservice reaches it: arguments already parsed by the bridge.
        var args = JObject.Parse(json);
        var op = (string)args["op"]!;
        args.Remove("op");
        return (await invoker.ExecuteServiceCallAsync("auditfake", op, args, CancellationToken.None), service);
    }

    [Theory]
    [InlineData("en-GB", "2026-08-28T14:00:00Z", false)]
    [InlineData("en-GB", "2026-08-03T14:00:00Z", false)]
    [InlineData("en-GB", "2026-08-03T14:00:00Z", true)]
    [InlineData("en-US", "2026-08-28T14:00:00Z", false)]
    public async Task AnIsoDateArgumentKeepsItsMomentInAnyCulture(string culture, string iso, bool universal)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            var (result, service) = await Call($$"""{"op":"at","when":"{{iso}}","label":"{{iso}}"}""", universal);

            Assert.True(result.Success, result.Text);
            Assert.Equal(DateTimeKind.Utc, service.When.Kind);
            Assert.Equal(DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture).UtcDateTime, service.When);
            Assert.Equal(iso, service.Label);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public async Task ADateShapedTextArgumentIsNotRewritten()
    {
        var (result, service) = await Call("""{"op":"at","when":"2026-08-28","label":"2026-08-28T14:00:00+05:00"}""");

        Assert.True(result.Success, result.Text);
        Assert.Equal(new DateTime(2026, 8, 28), service.When);
        Assert.Equal("2026-08-28T14:00:00+05:00", service.Label);
    }

    [Fact]
    public async Task AListSentAsAJsonStringIsDecoded()
    {
        var (result, service) = await Call("""{"op":"ids","ids":"[\"p1\",\"p2\"]","numbers":" [1, 2]"}""");

        Assert.True(result.Success, result.Text);
        Assert.Equal(new[] { "p1", "p2" }, service.Ids);
        Assert.Equal(new[] { 1, 2 }, service.Numbers);
        Assert.Contains("decoded from a JSON string", result.Text);
    }

    [Theory]
    [InlineData("p1")]
    [InlineData("[draft] title")]
    public async Task ASingleTextIsStillWrappedIntoAList(string text)
    {
        var (result, service) = await Call(new JObject { ["op"] = "ids", ["ids"] = text }.ToString());

        Assert.True(result.Success, result.Text);
        Assert.Equal(new[] { text }, service.Ids);
    }

    [Fact]
    public void ADateInAQueryReachesTheRouteWithoutQuotes()
    {
        var args = (JObject)ToolArgumentContract.ParseJson("""{"query":{"from":"2026-12-01T00:00:00Z","limit":5,"all":true}}""");
        var url = OmniApiClient.BuildUrl("/x", (JObject)args["query"]!);

        Assert.EndsWith("/x?from=2026-12-01T00%3A00%3A00Z&limit=5&all=true", url);
    }

    [Fact]
    public void NoReflectiveOperationReadsASettingInPlaintext()
    {
        var settings = OmniToolRegistry.Build().Services.Single(s => s.ServiceType == typeof(OmniGlobalSettingsManager));

        Assert.DoesNotContain(settings.Operations, o => o.Op.EndsWith("_omni_setting"));
        // The masked, read-only lookup stays.
        Assert.Contains(settings.Operations, o => o.Op == "find_existing_setting");
    }

    [Fact]
    public void ReflectiveReadsNeitherActNorHandOutFilesAndCredentials()
    {
        var names = OmniToolRegistry.Build().Operations.Where(o => !o.Verified).Select(o => o.Method.Name).ToHashSet();

        // "Find…" that buys a CS2 listing.
        Assert.DoesNotContain("FindAndPurchaseParticularListing", names);
        Assert.DoesNotContain("ReadDataFromFile", names);
        Assert.DoesNotContain("ReadBytesFromFile", names);
        Assert.DoesNotContain("GetServerCertificate", names);
        Assert.DoesNotContain("GetProfileByPassword", names);
        Assert.Contains("GetActiveMappings", names);
    }

    // -- omni_api --

    private static readonly IReadOnlyList<RouteDescriptor> Routes = new[]
    {
        Route("GET", "/accounts/list", AccountsPerms.RegistryRead),
        Route("GET", "/accounts/secret", AccountsPerms.SecretsReveal),
        Route("POST", "/accounts/delete", AccountsPerms.RegistryManage),
        Route("POST", "/batch", Perms.SignedIn),
        Route("POST", "/kliveagent/chat", Perms.SignedIn),
        Route("POST", "/kliveagent/chat/approve", Perms.SignedIn),
        Route("POST", "/kliveagent/chat/handoff/resolve", Perms.SignedIn),
        Route("GET", "/demiurge/gates", Perms.SignedIn),
        Route("POST", "/demiurge/gates/resolve", Perms.SignedIn),
        Route("POST", "/api/omnitrader/firm/order/approve", Perms.SignedIn),
        Route("POST", "/omniscience/review/resolve", Perms.SignedIn),
        Route("GET", "/KMProfiles/permissions/x", Perms.SignedIn),
    };

    private static RouteDescriptor Route(string method, string path, PermissionDef permission) => new(path, method, "route", permission);

    [Theory]
    [InlineData("GET", "/accounts/secret?accountID=a&key=password")]
    [InlineData("GET", "/Accounts/Secret/")]
    [InlineData("PUT", "/accounts/secret")]
    [InlineData("POST", "/batch")]
    [InlineData("POST", "/kliveagent/chat")]
    [InlineData("POST", "/kliveagent/chat/approve")]
    [InlineData("POST", "/kliveagent/chat/handoff/resolve")]
    [InlineData("POST", "/api/omnitrader/firm/order/approve?id=1")]
    [InlineData("GET", "/kmprofiles/permissions/x")]
    public void RoutesTheAgentMustNotReachAreRefusedWhateverTheGoal(string method, string path)
    {
        Assert.Contains("was not called", OmniApiClient.RouteRefusal(Routes, method, path));
        Assert.Contains("was not called", OmniApiClient.RouteRefusal(Routes, method, path, ActionKinds.All));
    }

    [Fact]
    public void AnotherServicesApprovalIsAnsweredOnlyByARunThatMay()
    {
        Assert.Null(OmniApiClient.RouteRefusal(Routes, "POST", "/demiurge/gates/resolve"));   // a run Klives started
        Assert.Null(OmniApiClient.RouteRefusal(Routes, "POST", "/demiurge/gates/resolve", ActionKinds.Approve));
        Assert.Contains("ask for it in chat", OmniApiClient.RouteRefusal(Routes, "POST", "/demiurge/gates/resolve", ActionKinds.All & ~ActionKinds.Approve));
    }

    [Theory]
    [InlineData("/accounts/%73ecret")]
    [InlineData("/x/../accounts/secret")]
    [InlineData("/accounts//secret")]
    [InlineData("/accounts/secret#x")]
    [InlineData("/accounts\\secret")]
    public void AnotherSpellingOfARouteIsNotCalled(string path)
        => Assert.Contains("No route is registered", OmniApiClient.RouteRefusal(Routes, "GET", path));

    [Fact]
    public void AGuessedPathIsAnsweredWithTheRealOnes()
        => Assert.Contains("GET /accounts/list", OmniApiClient.RouteRefusal(Routes, "GET", "/api/accounts/list"));

    [Fact]
    public void OrdinaryRoutesAreCalledAndTheGoalDecidesOnesThatDelete()
    {
        Assert.Null(OmniApiClient.RouteRefusal(Routes, "GET", "/accounts/list"));
        Assert.Null(OmniApiClient.RouteRefusal(Routes, "GET", "/demiurge/gates"));
        Assert.Null(OmniApiClient.RouteRefusal(Routes, "POST", "/omniscience/review/resolve", ActionKinds.None));
        Assert.Null(OmniApiClient.RouteRefusal(Routes, "POST", "/accounts/delete"));
        Assert.Null(OmniApiClient.RouteRefusal(Routes, "POST", "/accounts/delete", ActionKinds.Delete));
        Assert.NotNull(OmniApiClient.RouteRefusal(Routes, "POST", "/accounts/delete", ActionKinds.None));
    }
}
