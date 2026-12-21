using System.Collections.Specialized;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;
using static Omnipotent.Tests.Profiles.AccessEvaluatorTests;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using KMProfile = Omnipotent.Profiles.KMProfileManager.KMProfile;

namespace Omnipotent.Tests.AuditFixes.P006_KliveAPI;

/// <summary>I0892: a socket on a Public route loses its access with the profile that opened it.</summary>
public sealed class SocketAccessTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "km-ws-" + Guid.NewGuid().ToString("N"));
    private readonly KMProfileManager manager = new();
    private readonly ApiService api = new();
    private readonly KMProfile viewer = Profile(ProfileRank.Guest, SystemPerms.HostControlView.Key);
    private static readonly Func<HttpListenerContext, WebSocket, NameValueCollection, KMProfile?, Task> UntilClosed = async (_, socket, _, _) =>
    {
        try { while (socket.State == WebSocketState.Open) await socket.ReceiveAsync(new byte[64], CancellationToken.None); } catch { }
    };

    public SocketAccessTests()
    {
        manager.InitializeForTests(new[] { viewer }, dir);
        typeof(ApiService).GetField("profileManager", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(api, manager);
    }

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch { }
    }

    [Fact]
    public async Task A_Profiles_Socket_On_A_Public_Route_Closes_When_Its_Session_Is_Revoked()
    {
        await api.CreateWebSocketRoute("/t/screen", UntilClosed, Perms.Public, SystemPerms.HostControlView);
        var (token, session) = manager.Sessions.Issue(viewer.UserID, "127.0.0.1", "test");
        using var listener = Listener(out int port);
        var (client, serve) = await ConnectAsync(listener, $"ws://127.0.0.1:{port}/t/screen?authorization=" + Uri.EscapeDataString(token));
        using (client)
        {
            await Task.Delay(300);
            Assert.False(serve.IsCompleted);
            manager.Sessions.Revoke(session.SessionId, null, "test");
            await serve.WaitAsync(TimeSpan.FromSeconds(10)); // well inside the 15 s recheck
        }
    }

    [Fact]
    public async Task A_Socket_Without_A_Profile_Is_Not_Watched()
    {
        await api.CreateWebSocketRoute("/t/screen", UntilClosed, Perms.Public, SystemPerms.HostControlView);
        using var listener = Listener(out int port);
        var (client, serve) = await ConnectAsync(listener, $"ws://127.0.0.1:{port}/t/screen?token=handoff");
        using (client)
        {
            await Task.Delay(300);
            Assert.False(serve.IsCompleted);
            Assert.Equal(WebSocketState.Open, client.State);
        }
        await serve.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void What_A_Socket_Must_Keep_Passing()
    {
        var plain = new ApiService.WebSocketRouteInfo { permission = Perms.Public };
        var screen = new ApiService.WebSocketRouteInfo { permission = Perms.Public, profilePermission = SystemPerms.HostControlView };
        var gated = new ApiService.WebSocketRouteInfo { permission = SystemPerms.StatusView };
        KMProfile other = Profile();

        Assert.Null(ApiService.WatchedSocketPermission(screen, null, "/kliveagent/screen/stream"));
        Assert.Null(ApiService.WatchedSocketPermission(plain, viewer, "/kmprofiles/sessionwatch"));
        Assert.Same(SystemPerms.HostControlView, ApiService.WatchedSocketPermission(screen, viewer, "/kliveagent/screen/stream"));
        // Let in by something else (a handoff token): only the credential is followed.
        Assert.Same(Perms.Public, ApiService.WatchedSocketPermission(screen, other, "/kliveagent/screen/stream"));
        Assert.Same(Perms.Public, ApiService.WatchedSocketPermission(plain, viewer, "/klivechat/ws"));
        Assert.Same(SystemPerms.StatusView, ApiService.WatchedSocketPermission(gated, null, "/x"));
    }

    [Fact]
    public void What_Ends_A_Sockets_Access()
    {
        KMProfile profile = Profile(ProfileRank.Guest, SystemPerms.HostControlView.Key);
        AccessDenyReason Ended(PermissionDef p) => ApiService.SocketAccessEnded(profile, p, AccessDenyReason.None);

        Assert.Equal(AccessDenyReason.None, Ended(Perms.Public));
        Assert.Equal(AccessDenyReason.None, Ended(SystemPerms.HostControlView));
        Assert.Equal(AccessDenyReason.SessionRevoked, ApiService.SocketAccessEnded(null, Perms.Public, AccessDenyReason.SessionRevoked));

        profile.SuspendedUntilUtc = DateTime.UtcNow.AddHours(1);
        Assert.Equal(AccessDenyReason.Suspended, Ended(Perms.Public));
        profile.SuspendedUntilUtc = null;

        profile.CanLogin = false;
        Assert.Equal(AccessDenyReason.ProfileDisabled, Ended(Perms.Public));
        profile.CanLogin = true;

        KMProfile stripped = Profile();
        Assert.Equal(AccessDenyReason.MissingPermission, ApiService.SocketAccessEnded(stripped, SystemPerms.HostControlView, AccessDenyReason.None));
        Assert.Equal(AccessDenyReason.None, ApiService.SocketAccessEnded(stripped, Perms.Public, AccessDenyReason.None));
    }

    [Fact]
    public void Services_That_Register_By_Name_Reach_Either_Overload()
    {
        // HostControl, KliveChat and others call it through ExecuteServiceMethod, which picks by arguments.
        MethodInfo resolve = typeof(OmniService).GetMethod("ResolveMethod", BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo? Find(params object?[] args) => (MethodInfo?)resolve.Invoke(api,
            [typeof(ApiService), "CreateWebSocketRoute", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, args]);

        Assert.Equal(3, Find("/x", UntilClosed, Perms.Public)!.GetParameters().Length);
        Assert.Equal(4, Find("/x", UntilClosed, Perms.Public, SystemPerms.HostControlUse)!.GetParameters().Length);
    }

    private static HttpListener Listener(out int port)
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        return listener;
    }

    private async Task<(ClientWebSocket Client, Task Serve)> ConnectAsync(HttpListener listener, string url)
    {
        var client = new ClientWebSocket();
        Task connect = client.ConnectAsync(new Uri(url), CancellationToken.None);
        HttpListenerContext context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var serve = (Task)typeof(ApiService).GetMethod("ProcessRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(api, [context, 0L])!;
        await connect.WaitAsync(TimeSpan.FromSeconds(10));
        return (client, serve);
    }
}
