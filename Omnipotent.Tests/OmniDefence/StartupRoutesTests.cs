using System.Net;
using System.Reflection;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;
using Omnipotent.Services.OmniDefence;
using Omnipotent.Tests.KliveAPI;
using static Omnipotent.Tests.Profiles.AccessEvaluatorTests;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using DefenceService = Omnipotent.Services.OmniDefence.OmniDefence;
using GateFile = Omnipotent.Services.OmniDefence.OmniDefenceGateSnapshot;
using KMProfile = Omnipotent.Profiles.KMProfileManager.KMProfile;

namespace Omnipotent.Tests.OmniDefence;

/// <summary>
/// The /omnidefence routes used to register once the database had opened and every record was in, so
/// until then the page got "Route not found" (124 s of one start on 11 Nov 2026). They now exist from the
/// start and say that the service is loading, behind the same gate and permission checks as ever.
/// Requests run through KliveAPI's own pipeline.
/// </summary>
public sealed class StartupRoutesTests : IAsyncLifetime
{
    private const string Ip = "127.0.0.1";

    private readonly string dir = Path.Combine(Path.GetTempPath(), "omnidefence-routes-" + Guid.NewGuid().ToString("N"));
    private readonly KMProfileManager manager = new();
    private readonly KMProfile owner = Profile(ProfileRank.Klives);
    private readonly KMProfile viewer = Profile(ProfileRank.Guest, OmniDefencePerms.OverviewView.Key);
    private readonly ApiService api = new();
    private readonly DefenceService defence = new();
    private OmniDefenceStore store = null!;
    private IpThreatTracker tracker = null!;

    /// <summary>Where ServiceMain stands once the routes are registered: the gate read, the database not open.</summary>
    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(dir);
        owner.IsOwner = true;
        manager.InitializeForTests(new[] { owner, viewer }, Path.Combine(dir, "profiles"));
        Set(api, typeof(ApiService), "profileManager", manager);
        Set(api, typeof(ApiService), "_defenceCache", defence);
        Set(defence, typeof(OmniService), "ServiceActive", true);
        store = new OmniDefenceStore(Path.Combine(dir, "omnidefence.db"));
        tracker = new IpThreatTracker(store);
        defence.UseStoreForTests(store, tracker);
        defence.routeApi = api;
        defence.startup.Begin();
        await OmniDefenceRoutes.RegisterAsync(defence);
    }

    public async Task DisposeAsync()
    {
        await store.ShutdownAsync();
        TestSqlitePools.ClearUnder(dir);
        try { Directory.Delete(dir, true); } catch { }
    }

    private async Task FinishStartAsync()
    {
        await store.InitializeAsync(defence.startup.Step);
        await tracker.LoadAsync();
        await defence.OpenScoringAsync(tracker);
        defence.startup.Ready();
        defence.OpenRoutes(tracker);
    }

    [Fact]
    public async Task WhileLoading_EveryRouteExists_AndSaysSo()
    {
        Assert.True(api.ControllerLookup.Count > 30, $"{api.ControllerLookup.Count} routes");
        foreach (var (path, route) in api.ControllerLookup.ToArray())
        {
            if (path == "/omnidefence/overview/status") continue;
            var (status, body, headers) = await CallAsync(path, owner, route.method);
            Assert.True(status == HttpStatusCode.ServiceUnavailable, $"{path} answered {(int)status}");
            Assert.False(body!.Value<bool>("ready"));
            if (route.permission?.Kind == PermissionKind.Public) Assert.Equal("{\"ready\":false}", body.ToString(Newtonsoft.Json.Formatting.None));
            else Assert.False(string.IsNullOrEmpty(body.Value<string>("stage")));
            // The page takes either of these to mean that the start has failed.
            Assert.Null(body["error"]);
            Assert.Null(body["failed"]);
            Assert.True(headers.Contains("Retry-After"), path);
        }
    }

    [Fact]
    public async Task WhileLoading_TheStatusRouteNamesTheStep()
    {
        var opening = new TaskCompletionSource();
        Task step = defence.startup.Step("opening the database", () => opening.Task);

        var (status, body, _) = await CallAsync("/omnidefence/overview/status", viewer);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(body!["startup"]!.Value<bool>("ready"));
        Assert.Equal("opening the database", body["startup"]!.Value<string>("step"));
        Assert.Equal("opening the database", (await CallAsync("/omnidefence/overview", viewer)).Body!.Value<string>("stage"));
        // A route anyone may call does not say what the server is doing.
        Assert.Equal("{\"ready\":false}", (await CallAsync("/omnidefence/fp/nonce", null)).Body!.ToString(Newtonsoft.Json.Formatting.None));

        opening.SetResult();
        await step;
    }

    [Fact]
    public async Task OnceTheStartIsOver_TheRoutesAnswerFromTheStore()
    {
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await CallAsync("/omnidefence/events", owner)).Status);

        await FinishStartAsync();

        var (status, body, _) = await CallAsync("/omnidefence/events", owner);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.NotNull(body!["events"]);
        Assert.Equal(HttpStatusCode.OK, (await CallAsync("/omnidefence/ip-map/compact", viewer)).Status);
        Assert.Equal(HttpStatusCode.OK, (await CallAsync("/robots.txt", null)).Status);
        Assert.True((await CallAsync("/omnidefence/overview/status", viewer)).Body!["startup"]!.Value<bool>("ready"));
    }

    [Fact]
    public async Task ARestart_ClosesTheRoutes_AndAnEarlierStartCannotOpenThem()
    {
        await FinishStartAsync();
        Assert.True(defence.RoutesOpen);

        // The new start puts its own empty records in place; the earlier one finishes only now.
        defence.UseStoreForTests(store, new IpThreatTracker(store));
        defence.OpenRoutes(tracker);

        Assert.False(defence.RoutesOpen);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await CallAsync("/omnidefence/events", owner)).Status);
    }

    [Fact]
    public async Task AnEarlierStartEndingLast_DoesNotCloseTheRoutesAgain()
    {
        await FinishStartAsync();
        var overtaken = new IpThreatTracker(store);

        defence.OpenRoutes(overtaken);

        Assert.True(defence.RoutesOpen);
        Assert.Equal(HttpStatusCode.OK, (await CallAsync("/omnidefence/events", owner)).Status);
    }

    [Fact]
    public async Task ADatabaseThatDoesNotOpen_IsAFailedStart_NotALoadingOne()
    {
        // A folder where the file should be.
        var broken = new OmniDefenceStore(dir);
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => broken.InitializeAsync(defence.startup.Step));
        defence.startup.Failed(failure);

        var (status, body, headers) = await CallAsync("/omnidefence/overview", viewer);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.False(body!.Value<bool>("ready"));
        Assert.True(body.Value<bool>("failed"));
        Assert.Equal("opening the database", body.Value<string>("stage"));
        Assert.Equal(DefenceService.FailedForMost, body.Value<string>("error"));
        Assert.Equal(failure.Message, (await CallAsync("/omnidefence/overview", owner)).Body!.Value<string>("error"));
        Assert.False(headers.Contains("Retry-After"));

        var startup = (await CallAsync("/omnidefence/overview/status", viewer)).Body!["startup"]!;
        Assert.False(startup.Value<bool>("ready"));
        Assert.Equal(DefenceService.FailedForMost, startup.Value<string>("error"));
        Assert.Equal(failure.Message, (await CallAsync("/omnidefence/overview/status", owner)).Body!["startup"]!.Value<string>("error"));

        // Anyone may call this one: it does not say that the defence is down.
        Assert.Equal("{\"ready\":false}", (await CallAsync("/omnidefence/fp/nonce", null)).Body!.ToString(Newtonsoft.Json.Formatting.None));
    }

    [Fact]
    public async Task WhileLoading_PermissionIsCheckedFirst()
    {
        // Signed in without traffic.read, and not signed in at all: refused, never told "loading".
        var (forbidden, body, _) = await CallAsync("/omnidefence/requests", viewer);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden);
        Assert.Equal("MissingPermission", body!.Value<string>("reason"));
        Assert.Null(body["ready"]);

        var (unauthorized, anonymous, _) = await CallAsync("/omnidefence/overview", null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized);
        Assert.Null(anonymous?["ready"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync("/omnidefence/overview/status", null)).Status);
    }

    [Fact]
    public async Task WhileLoading_ABlockedAddressIsStillRefused_OnEveryKindOfRoute()
    {
        defence.ApplyGateSnapshot(tracker, new GateFile.Contents { Ips = { new GateFile.Entry { Ip = Ip, Status = "Blocked" } } });

        foreach (var (path, caller) in new (string, KMProfile?)[] { ("/omnidefence/fp/nonce", null), ("/robots.txt", null), ("/omnidefence/overview", viewer), ("/omnidefence/overview/status", viewer) })
        {
            var (status, body, _) = await CallAsync(path, caller);
            Assert.Equal(HttpStatusCode.Forbidden, status);
            Assert.Null(body); // the gate's bare 403
        }
        Assert.Null(tracker.Get(Ip)); // and scoring is still held
    }

    private static void Set(object target, Type declaring, string field, object value) =>
        declaring.GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(target, value);

    private async Task<(HttpStatusCode Status, JObject? Body, System.Net.Http.Headers.HttpResponseHeaders Headers)> CallAsync(
        string path, KMProfile? caller, HttpMethod? method = null)
    {
        using var listener = LoopbackHttpListener.Start(out int port);
        using var client = new HttpClient();
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, $"http://127.0.0.1:{port}{path}");
        if (caller != null) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + manager.Sessions.Issue(caller.UserID, Ip, "test").Token);
        if (method == HttpMethod.Post) request.Content = new StringContent("{}");
        Task<HttpResponseMessage> sending = client.SendAsync(request);
        HttpListenerContext context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var process = (Task)typeof(ApiService).GetMethod("ProcessRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(api, [context, 0L])!;
        await process.WaitAsync(TimeSpan.FromSeconds(10));
        using var response = await sending.WaitAsync(TimeSpan.FromSeconds(10));
        string text = await response.Content.ReadAsStringAsync();
        JObject? body = null;
        try { body = JObject.Parse(text); } catch { }
        return (response.StatusCode, body, response.Headers);
    }
}
