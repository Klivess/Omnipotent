using System.Collections.Specialized;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Logging;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;
using Omnipotent.Services.OmniDefence;
using static Omnipotent.Tests.Profiles.AccessEvaluatorTests;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using DefenceService = Omnipotent.Services.OmniDefence.OmniDefence;
using KMProfile = Omnipotent.Profiles.KMProfileManager.KMProfile;

namespace Omnipotent.Tests.AuditFixes.R07_FrontDoor;

/// <summary>I0422: a password is refused in a socket's URL and throttled as a bearer, and every honest way in still works.</summary>
public sealed class FrontDoorRequestTests : IAsyncLifetime
{
    private const string Ip = "127.0.0.1";
    private const string OwnerPassword = "owner-password-1";

    private readonly string dir = Path.Combine(Path.GetTempPath(), "km-door-" + Guid.NewGuid().ToString("N"));
    private readonly KMProfileManager manager = new();
    private readonly KMProfile owner = Profile(ProfileRank.Klives);
    private readonly ApiService api = new();
    private readonly HttpListener listener = new();
    private int port;
    private OmniDefenceStore store = null!;
    private IpThreatTracker tracker = null!;

    public async Task InitializeAsync()
    {
        owner.IsOwner = true;
        owner.LegacyPassword = OwnerPassword;
        manager.InitializeForTests(new[] { owner }, dir);
        Set(api, typeof(ApiService), "profileManager", manager);

        store = new OmniDefenceStore(Path.Combine(dir, "omnidefence.db"));
        await store.InitializeAsync();
        await store.UpsertIpRecordAsync(new IpRecord { Ip = Ip, Status = "Normal", Country = "Private", Asn = "Local" });
        tracker = new IpThreatTracker(store);
        var defence = new DefenceService();
        defence.UseStoreForTests(store, tracker);
        await tracker.LoadAsync();
        await defence.OpenScoringAsync(tracker);
        Set(defence, typeof(OmniService), "ServiceActive", true);
        Set(api, typeof(ApiService), "_defenceCache", defence);

        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            var process = typeof(ApiService).GetMethod("ProcessRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            while (listener.IsListening)
            {
                try { var context = await listener.GetContextAsync(); _ = (Task)process.Invoke(api, [context, 0L])!; }
                catch { return; }
            }
        });
    }

    public async Task DisposeAsync()
    {
        listener.Close();
        await store.ShutdownAsync();
        SqliteConnection.ClearAllPools();
        try { File.Delete(owner.CreateProfilePath()); } catch { }
        try { Directory.Delete(dir, true); } catch { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Password_In_A_Sockets_Url_Is_Refused_Whether_Right_Or_Wrong(bool publicRoute)
    {
        int opened = 0;
        await api.CreateWebSocketRoute("/t/live", (c, s, q, u) => { opened++; return Task.CompletedTask; }, publicRoute ? Perms.Public : SystemPerms.StatusView);

        Assert.Equal(401, await RefusedAsync("/t/live?authorization=wrong-password-1"));
        Assert.Equal(401, await RefusedAsync("/t/live?authorization=" + OwnerPassword));
        Assert.Equal(0, opened);

        var requests = await RowsAsync("SELECT * FROM requests ORDER BY id", 2);
        Assert.All(requests, r => Assert.Equal("InvalidPassword", r["deny_reason"]));
        Assert.All(requests, r => Assert.Null(r["profile_id"]));
        Assert.All(requests, r => Assert.DoesNotContain("password", (string)r["query"]!));
        var events = await RowsAsync("SELECT * FROM auth_events ORDER BY id", 2);
        Assert.All(events, e => Assert.Equal("InvalidPassword", e["type"]));
        Assert.Equal(events[0]["detail"], events[1]["detail"]);
        Assert.True(tracker.Get(Ip)!.ThreatScore > 0);
    }

    [Fact]
    public async Task A_Wrong_Password_In_The_Header_Is_Refused_And_Scored_On_A_Public_Socket()
    {
        int opened = 0;
        await api.CreateWebSocketRoute("/t/open", (c, s, q, u) => { opened++; return UntilClosed(c, s, q, u); }, Perms.Public);

        Assert.Equal(401, await RefusedAsync("/t/open?token=handoff", "wrong-password-1"));
        Assert.Equal(0, opened);
        Assert.Equal("InvalidPassword", (await RowsAsync("SELECT * FROM requests", 1))[0]["deny_reason"]);
        Assert.Equal("InvalidPassword", (await RowsAsync("SELECT * FROM auth_events", 1))[0]["type"]);
        Assert.Equal(10, tracker.Get(Ip)!.ThreatScore);

        using (var right = await OpenAsync("/t/open", OwnerPassword)) Assert.Equal(WebSocketState.Open, right.State);
        // An ended session is not a guess: the handler sees a caller without a profile, as before.
        using (var ended = await OpenAsync("/t/open", "Bearer kms_" + new string('a', 43))) Assert.Equal(WebSocketState.Open, ended.State);
        Assert.Equal(10, tracker.Get(Ip)!.ThreatScore);
    }

    [Fact]
    public async Task A_Wrong_Password_In_The_Header_Is_Scored_On_SessionWatch_Which_Still_Answers()
    {
        await api.CreateWebSocketRoute("/KMProfiles/SessionWatch", (_, _, _, _) => Task.CompletedTask, Perms.Public);
        using (var watch = await OpenAsync("/KMProfiles/SessionWatch", "wrong-password-1")) { }
        Assert.Equal("InvalidPassword", (await RowsAsync("SELECT * FROM requests", 1))[0]["deny_reason"]);
        Assert.Equal("InvalidPassword", (await RowsAsync("SELECT * FROM auth_events", 1))[0]["type"]);
        Assert.Equal(10, tracker.Get(Ip)!.ThreatScore);
    }

    [Fact]
    public async Task A_Right_Password_Refused_By_The_Throttle_Is_Not_Scored_And_Works_After_The_Wait()
    {
        await api.CreateRoute("/t/private", async req => await req.ReturnResponse("served"), HttpMethod.Get, SystemPerms.StatusView);
        await api.CreateWebSocketRoute("/t/live", UntilClosed, SystemPerms.StatusView);
        const int looked = KMProfileManager.LoginThrottle.FreeFailures + 1;
        for (int i = 0; i < looked; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await GetAsync("guess-number-" + i)).StatusCode);
        await RowsAsync("SELECT * FROM requests", looked);
        Assert.Equal(10 * looked, tracker.Get(Ip)!.ThreatScore);

        // Stretches the wait, 2 s by now, so that it outlasts the requests below on a slow machine.
        var throttle = (KMProfileManager.LoginThrottle)typeof(KMProfileManager).GetField("bearerThrottle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        DateTime at = DateTime.UtcNow;
        for (int i = 0; i < 2; i++)
        {
            if (!throttle.TryBegin(Ip, null, at, out var wait)) Assert.True(throttle.TryBegin(Ip, null, at += wait, out _));
        }
        Assert.False(throttle.TryBegin(Ip, null, at, out var left));
        DateTime over = at + left;

        for (int i = 0; i < 30; i++) Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(OwnerPassword)).StatusCode);
        Assert.Equal(429, await RefusedAsync("/t/live", OwnerPassword));
        Assert.True(DateTime.UtcNow < over);

        var refused = (await RowsAsync("SELECT * FROM requests ORDER BY id", looked + 31)).Skip(looked).ToList();
        Assert.All(refused, r => Assert.Equal("TooManyAttempts", r["deny_reason"]));
        var events = await RowsAsync("SELECT * FROM auth_events ORDER BY id", looked + 1); // one a minute
        Assert.Equal("TooManyAttempts", events[^1]["type"]);
        Assert.Equal(10 * looked, tracker.Get(Ip)!.ThreatScore);
        Assert.NotEqual("Blocked", tracker.Get(Ip)!.Status);

        await Task.Delay(over - DateTime.UtcNow + TimeSpan.FromMilliseconds(200));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(OwnerPassword)).StatusCode);
        using var socket = await OpenAsync("/t/live", OwnerPassword);
        Assert.Equal(WebSocketState.Open, socket.State);
    }

    [Fact]
    public async Task Repeated_Guesses_Over_Sockets_Are_Slowed_Down()
    {
        await api.CreateWebSocketRoute("/t/live", UntilClosed, SystemPerms.StatusView);
        for (int i = 0; i < 3; i++) Assert.Equal(401, await RefusedAsync("/t/live?authorization=guess-number-" + i));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(401, await RefusedAsync("/t/live?authorization=guess-number-4"));
        Assert.True(clock.Elapsed > TimeSpan.FromSeconds(5), clock.Elapsed.ToString());
    }

    [Fact]
    public async Task A_Valid_Session_Socket_Opens_From_The_Url_And_From_The_Header()
    {
        await api.CreateWebSocketRoute("/t/live", UntilClosed, SystemPerms.StatusView);
        var (token, _) = manager.Sessions.Issue(owner.UserID, Ip, "test");

        using (var byUrl = await OpenAsync("/t/live?authorization=" + Uri.EscapeDataString(token))) Assert.Equal(WebSocketState.Open, byUrl.State);
        using (var byHeader = await OpenAsync("/t/live", "Bearer " + token)) Assert.Equal(WebSocketState.Open, byHeader.State);
        // A script that sets the header may still use its password there.
        using (var byPassword = await OpenAsync("/t/live", OwnerPassword)) Assert.Equal(WebSocketState.Open, byPassword.State);
        Assert.Equal(0, tracker.Get(Ip)!.ThreatScore);
    }

    [Fact]
    public async Task Sockets_Without_A_Password_Behave_As_Before()
    {
        await api.CreateWebSocketRoute("/t/live", UntilClosed, SystemPerms.StatusView);
        await api.CreateWebSocketRoute("/t/open", UntilClosed, Perms.Public);
        await api.CreateWebSocketRoute("/KMProfiles/SessionWatch", UntilClosed, Perms.Public);

        Assert.Equal(401, await RefusedAsync("/t/live"));
        using (var anonymous = await OpenAsync("/t/open?token=handoff")) Assert.Equal(WebSocketState.Open, anonymous.State);
        // It answers a password itself, with the close code that tells the tab to come back.
        using (var watch = await OpenAsync("/KMProfiles/SessionWatch?authorization=" + OwnerPassword)) Assert.Equal(WebSocketState.Open, watch.State);
        Assert.Equal(0, tracker.Get(Ip)!.ThreatScore); // logged-out tabs keep reconnecting: not a guess
    }

    [Fact]
    public async Task Bearer_Guesses_Meet_The_Throttle_And_Sessions_And_Sign_In_Do_Not()
    {
        await api.CreateRoute("/t/private", async req => await req.ReturnResponse("served"), HttpMethod.Get, SystemPerms.StatusView);
        await RegisterLoginAsync();

        HttpResponseMessage last = null!;
        for (int i = 0; i < 12 && last?.StatusCode != HttpStatusCode.TooManyRequests; i++) last = await GetAsync("guess-number-" + i);
        Assert.Equal(HttpStatusCode.TooManyRequests, last.StatusCode);
        Assert.NotNull(last.Headers.RetryAfter);
        // The right one is not told apart from a wrong one now.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await GetAsync(OwnerPassword)).StatusCode);

        // The way in stays open from the same address: the sign-in page, and the session it gives.
        using var client = new HttpClient();
        using var login = await client.PostAsync($"http://127.0.0.1:{port}/KMProfiles/Login", new StringContent("{\"password\":\"" + OwnerPassword + "\"}"));
        string body = await login.Content.ReadAsStringAsync();
        Assert.True(login.StatusCode == HttpStatusCode.OK, body);
        string token = (string)JObject.Parse(body)["token"]!;
        Assert.Equal(HttpStatusCode.OK, (await GetAsync("Bearer " + token)).StatusCode);
    }

    [Fact]
    public async Task A_Right_Password_As_The_Bearer_Works_On_Many_Requests_At_Once()
    {
        await api.CreateRoute("/t/private", async req => await req.ReturnResponse("served"), HttpMethod.Get, SystemPerms.StatusView);
        var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => GetAsync(OwnerPassword)));
        Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
    }

    private async Task RegisterLoginAsync()
    {
        // Signing in saves the profile: a real file handler, and a logger that only queues.
        var services = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
        var logger = new OmniLogging();
        var files = new DataUtil();
        Set(logger, typeof(OmniService), "ServiceActive", true);
        Set(files, typeof(OmniService), "ServiceActive", true);
        Set(services, typeof(OmniServiceManager), "logger", logger);
        services.activeServices = new List<OmniService>();
        services.fileHandlerService = files;
        files.ReplaceDataManager(services);
        manager.ReplaceDataManager(services);
        typeof(DataUtil).GetMethod("ServiceMain", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(files, null);
        Directory.CreateDirectory(Path.GetDirectoryName(owner.CreateProfilePath())!);

        Set(manager, typeof(KMProfileManager), "routeApi", api);
        await (Task)typeof(KMProfileManager).GetMethod("CreateAuthRoutes", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(manager, null)!;
    }

    private static readonly Func<HttpListenerContext, WebSocket, NameValueCollection, KMProfile?, Task> UntilClosed = async (_, socket, _, _) =>
    {
        try { while (socket.State == WebSocketState.Open) await socket.ReceiveAsync(new byte[64], CancellationToken.None); } catch { }
    };

    private async Task<HttpResponseMessage> GetAsync(string bearer)
    {
        using var client = new HttpClient();
        var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/t/private");
        request.Headers.TryAddWithoutValidation("Authorization", bearer);
        return await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
    }

    private async Task<ClientWebSocket> OpenAsync(string path, string? header = null)
    {
        var client = new ClientWebSocket();
        if (header != null) client.Options.SetRequestHeader("Authorization", header);
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}{path}"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        return client;
    }

    private async Task<int> RefusedAsync(string path, string? header = null)
    {
        using var client = new ClientWebSocket();
        if (header != null) client.Options.SetRequestHeader("Authorization", header);
        client.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => client.ConnectAsync(new Uri($"ws://127.0.0.1:{port}{path}"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
        return (int)client.HttpStatusCode;
    }

    private async Task<List<Dictionary<string, object?>>> RowsAsync(string sql, int count)
    {
        var rows = await store.QueryAsync(sql, new());
        for (int i = 0; i < 200 && rows.Count < count; i++)
        {
            await Task.Delay(50);
            rows = await store.QueryAsync(sql, new());
        }
        Assert.Equal(count, rows.Count);
        return rows;
    }

    private static void Set(object target, Type declaring, string field, object value) =>
        declaring.GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(target, value);
}
