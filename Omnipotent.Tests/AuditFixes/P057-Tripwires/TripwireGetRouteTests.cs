using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Omnipotent.Logging;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;
using Omnipotent.Services.Tripwires;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;

namespace Omnipotent.Tests.AuditFixes.P057_Tripwires;

/// <summary>
/// /tripwires/get with a missing or malformed id answered 500: the route was the one GET handler whose
/// only catch was the generic Exception arm, so RequireId's ArgumentException (a client mistake) fell
/// through to Error() and came back as an InternalServerError. Every sibling route already maps
/// ArgumentException to 400; this one was missed. The harness wires the service and the API onto one
/// registry-only manager exactly as the real manager does, so RegisterRoutes runs through its real
/// CreateAPIRoute path, and calls the registered handler with a captured response the way the
/// batch sub-request path calls it.
/// </summary>
public sealed class TripwireGetRouteTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "omnipotent-tripwire-get-tests", Guid.NewGuid().ToString("N"));

    private static void MarkActive(OmniService service) =>
        typeof(OmniService)
            .GetField("ServiceActive", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(service, true);

    /// <summary>A manager with only a registry and a queue-only logger: the real constructor starts the
    /// logger thread, file handler and monitor. Same pattern as P058 ServiceRegistryTests.</summary>
    private static OmniServiceManager RegistryOnly(params OmniService[] services)
    {
        var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
        manager.activeServices = new List<OmniService>(services);
        var logger = new OmniLogging();
        MarkActive(logger);
        typeof(OmniServiceManager)
            .GetField("logger", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(manager, logger);
        typeof(OmniServiceManager)
            .GetField("registryLock", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(manager, new object());
        return manager;
    }

    private static void Set(object target, string property, object value) =>
        target.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!
            .SetValue(target, value);

    /// <summary>The production wiring, minus the threads: real store on a temp database, real routes
    /// registered through the manager onto a real KliveAPI.</summary>
    private async Task<(ApiService api, TripwireService service)> HarnessAsync()
    {
        Directory.CreateDirectory(directory);
        var service = new TripwireService();
        var store = new TripwireStore(Path.Combine(directory, "tripwires.db"));
        Set(service, nameof(TripwireService.Store), store);
        await store.InitialiseAsync();

        var api = new ApiService();
        var manager = RegistryOnly(service, api);
        service.ReplaceDataManager(manager);
        api.ReplaceDataManager(manager);
        MarkActive(service);
        MarkActive(api);

        await new TripwireRoutes(service).RegisterRoutes();
        return (api, service);
    }

    private static async Task<(int Status, string Body)> CallAsync(ApiService api, string path, string? id)
    {
        var capture = new ApiService.CapturedResponse();
        var parameters = new NameValueCollection();
        if (id != null) parameters["id"] = id;
        await api.ControllerLookup[path].action(new ApiService.UserRequest
        {
            route = path,
            user = new KMProfileManager.KMProfile { UserID = "route-test", Name = "Route test", Rank = ProfileRank.Klives, IsOwner = true, CanLogin = true },
            capture = capture,
            userParameters = parameters,
            userMessageContent = "",
        });
        return (capture.StatusCode, Encoding.UTF8.GetString(capture.Body));
    }

    [Fact]
    public async Task MissingId_OnGet_IsABadRequest_NotAServerError()
    {
        var (api, _) = await HarnessAsync();
        var (status, body) = await CallAsync(api, "/tripwires/get", null);
        Assert.Equal(400, status);
        Assert.Contains("tripwire id", body);
    }

    [Fact]
    public async Task MalformedId_OnGet_IsABadRequest_NotAServerError()
    {
        var (api, _) = await HarnessAsync();
        var (status, _) = await CallAsync(api, "/tripwires/get", "../../etc/passwd");
        Assert.Equal(400, status);
    }

    [Fact]
    public async Task UnknownId_OnGet_IsStillANotFound()
    {
        var (api, _) = await HarnessAsync();
        var (status, body) = await CallAsync(api, "/tripwires/get", "doesnotexist");
        Assert.Equal(404, status);
        Assert.Contains("not found", body);
    }

    [Fact]
    public async Task ExistingId_OnGet_IsAnswered()
    {
        var (api, service) = await HarnessAsync();
        var created = await service.Store.CreateAsync("Route test", "Klives", new TripwireSettings(), new[]
        {
            new TripwireTarget { Id = "t1", TripwireId = "", Token = "tok", Label = "Main", DestinationUrl = "https://example.com" },
        });

        var (status, body) = await CallAsync(api, "/tripwires/get", created.Id);
        Assert.Equal(200, status);
        Assert.Contains(created.Id, body);
    }

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(directory);
        try { Directory.Delete(directory, true); } catch { }
    }
}