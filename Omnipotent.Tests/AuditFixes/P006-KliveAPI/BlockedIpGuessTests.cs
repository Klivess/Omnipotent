using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Data.Sqlite;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;
using Omnipotent.Services.OmniDefence;
using static Omnipotent.Tests.Profiles.AccessEvaluatorTests;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using DefenceService = Omnipotent.Services.OmniDefence.OmniDefence;
using KMProfile = Omnipotent.Profiles.KMProfileManager.KMProfile;

namespace Omnipotent.Tests.AuditFixes.P006_KliveAPI;

/// <summary>I0895: from an IP the gate stops, the owner's password as the bearer looks exactly like a wrong guess.</summary>
public sealed class BlockedIpGuessTests : IAsyncLifetime
{
    private const string Ip = "127.0.0.1";
    private const string OwnerPassword = "owner-password-1";
    private const string WrongPassword = "wrong-password-1";

    private readonly string dir = Path.Combine(Path.GetTempPath(), "km-guess-" + Guid.NewGuid().ToString("N"));
    private readonly KMProfileManager manager = new();
    private readonly KMProfile owner = Profile(ProfileRank.Klives);
    private readonly ApiService api = new();
    private OmniDefenceStore? store;

    public BlockedIpGuessTests()
    {
        owner.IsOwner = true;
        owner.LegacyPassword = OwnerPassword;
        manager.InitializeForTests(new[] { owner }, dir);
        Set(api, typeof(ApiService), "profileManager", manager);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (store != null) await store.ShutdownAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch { }
    }

    [Theory]
    [InlineData("Blocked", HttpStatusCode.Forbidden)]
    [InlineData("Tarpit", HttpStatusCode.ServiceUnavailable)]
    [InlineData("Honeypot", HttpStatusCode.OK)]
    public async Task The_Owner_Password_Is_Answered_And_Recorded_Like_A_Wrong_One(string status, HttpStatusCode expected)
    {
        var (audit, tracker, defence) = await DefenceAsync(status);
        if (status == "Tarpit") CancelTarpitDelay();
        int served = 0;
        await api.CreateRoute("/t/probe", async req => { served++; await req.ReturnResponse("served"); }, HttpMethod.Get, Perms.Public);
        Assert.Equal(owner.UserID, manager.Authenticate(OwnerPassword).Profile?.UserID);

        Assert.Equal(expected, await GetAsync(WrongPassword));
        Assert.Equal(expected, await GetAsync(OwnerPassword));
        // The right guess must not have lifted the block, for any credential or none.
        Assert.False(defence.IsLinkedToKlives(Ip));
        Assert.Null(tracker.Get(Ip)!.AssociatedProfileId);
        Assert.Equal(expected, await GetAsync(null));
        Assert.Equal(expected, await GetAsync(OwnerPassword));
        Assert.Equal(0, served);

        // The store's own flusher writes the rows; it may still be at it.
        var rows = await audit.QueryAsync("SELECT * FROM requests ORDER BY id", new());
        for (int i = 0; i < 200 && rows.Count < 4; i++)
        {
            await Task.Delay(50);
            rows = await audit.QueryAsync("SELECT * FROM requests ORDER BY id", new());
        }
        Assert.Equal(4, rows.Count);
        Assert.All(rows, row => Assert.Null(row["profile_id"]));
        // Nothing but the time and the port tells the two guesses apart.
        string[] differs = { "id", "utc_ts", "duration_ms", "headers_json" };
        Assert.Equal(Compared(rows[0]), Compared(rows[1]));

        string Compared(Dictionary<string, object?> row) =>
            string.Join("\n", row.Where(c => !differs.Contains(c.Key)).Select(c => $"{c.Key}={c.Value}"));
    }

    [Fact]
    public async Task An_Owner_Session_Still_Passes_A_Blocked_Ip()
    {
        await DefenceAsync("Blocked");
        await api.CreateRoute("/t/probe", async req => await req.ReturnResponse("served"), HttpMethod.Get, Perms.Public);
        var (token, _) = manager.Sessions.Issue(owner.UserID, Ip, "test");

        Assert.Equal(HttpStatusCode.OK, await GetAsync(token));
    }

    private async Task<(OmniDefenceStore Store, IpThreatTracker Tracker, DefenceService Defence)> DefenceAsync(string status)
    {
        store = new OmniDefenceStore(Path.Combine(dir, "omnidefence.db"));
        await store.InitializeAsync();
        // Geolocated already, so scoring never reaches out to the geo service.
        await store.UpsertIpRecordAsync(new IpRecord { Ip = Ip, Status = status, Country = "Private", Asn = "Local" });
        var tracker = new IpThreatTracker(store);
        var defence = new DefenceService();
        defence.UseStoreForTests(store, tracker);
        await tracker.LoadAsync();
        await defence.OpenScoringAsync(tracker);
        Set(defence, typeof(OmniService), "ServiceActive", true);
        Set(api, typeof(ApiService), "_defenceCache", defence);
        return (store, tracker, defence);
    }

    private void CancelTarpitDelay()
    {
        var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Set(api, typeof(OmniService), "cancellationToken", stopped);
    }

    private static void Set(object target, Type declaring, string field, object value) =>
        declaring.GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(target, value);

    private async Task<HttpStatusCode> GetAsync(string? bearer)
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var client = new HttpClient();
        var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/t/probe");
        if (bearer != null) request.Headers.TryAddWithoutValidation("Authorization", bearer);
        Task<HttpResponseMessage> response = client.SendAsync(request);
        HttpListenerContext context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var process = (Task)typeof(ApiService).GetMethod("ProcessRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(api, [context, 0L])!;
        await process.WaitAsync(TimeSpan.FromSeconds(10));
        return (await response.WaitAsync(TimeSpan.FromSeconds(10))).StatusCode;
    }
}
