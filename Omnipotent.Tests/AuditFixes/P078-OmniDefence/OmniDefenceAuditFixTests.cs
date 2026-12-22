using System.Net;
using System.Net.Sockets;
using DSharpPlus.Entities;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniDefence;
using DefenceService = Omnipotent.Services.OmniDefence.OmniDefence;
using GateFile = Omnipotent.Services.OmniDefence.OmniDefenceGateSnapshot;
using Kind = Omnipotent.Services.OmniDefence.OmniDefenceAlertBudget.Kind;

namespace Omnipotent.Tests.AuditFixes.P078OmniDefence;

public sealed class OmniDefenceAuditFixTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "omnidefence-p078-" + Guid.NewGuid().ToString("N"));
    private string GatePath => Path.Combine(dir, GateFile.FileName);

    public OmniDefenceAuditFixTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private async Task<(OmniDefenceStore Store, IpThreatTracker Tracker, DefenceService Defence)> NewAsync()
    {
        var store = new OmniDefenceStore(Path.Combine(dir, "omnidefence.db"));
        await store.InitializeAsync();
        var defence = new DefenceService { gateSnapshotPathForTests = GatePath };
        var tracker = new IpThreatTracker(store) { AutoEscalated = defence.OnAutoEscalated };
        await tracker.LoadAsync();
        defence.UseStoreForTests(store, tracker);
        // The read cache only exists in a started service; region changes invalidate it.
        typeof(DefenceService).GetField("readSnapshots", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(defence, new OmniDefenceReadSnapshotCache(Path.Combine(dir, "reads"), _ => { }));
        return (store, tracker, defence);
    }

    private static async Task Until(Func<Task<bool>> condition, string what)
    {
        for (int i = 0; i < 200; i++)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("Never happened: " + what);
    }

    private static async Task<IpRecord?> Stored(OmniDefenceStore store, string ip) =>
        (await store.LoadAllIpRecordsMeasuredAsync()).Item1.FirstOrDefault(r => r.Ip == ip);

    // ── I0949 ──

    private static IpRecord Located(IpThreatTracker tracker, string ip, double lat, double lon, string? blockedBecause = null)
    {
        var rec = tracker.GetOrCreate(ip);
        rec.Latitude = lat;
        rec.Longitude = lon;
        if (blockedBecause != null) tracker.SetStatus(ip, IpThreatTracker.IpStatus.Blocked, blockedBecause);
        return rec;
    }

    private static BlockedRegionRow Region(long id, double min, double max) =>
        new() { Id = id, LatMin = min, LatMax = max, LonMin = min, LonMax = max, Reason = "scans" };

    [Fact]
    public async Task RemovingARegion_ReleasesOnlyTheIpsThatRegionBlocked()
    {
        var (store, tracker, defence) = await NewAsync();
        var region = Region(1, 0, 10);
        var manual = Located(tracker, "198.51.100.1", 5, 5, "Manual block");
        var scored = Located(tracker, "198.51.100.2", 5, 5, "Auto: threat score reached 240");
        var elsewhere = Located(tracker, "198.51.100.3", 5, 5, "Region block #12: another rule");
        var regional = Located(tracker, "198.51.100.4", 5, 5);
        defence.RegisterBlockedRegion(region);
        Assert.Equal(1, defence.ApplyBlockedRegionToKnownIps(region, null, null));
        Assert.Equal("Blocked", regional.Status);

        defence.UnregisterBlockedRegion(1);
        Assert.Equal(1, defence.UnblockIpsInRegion(region, null, null));

        Assert.Equal(("Normal", null), (regional.Status, regional.LastBlockReason));
        Assert.Equal(("Blocked", "Manual block"), (manual.Status, manual.LastBlockReason));
        Assert.Equal(("Blocked", "Auto: threat score reached 240"), (scored.Status, scored.LastBlockReason));
        Assert.Equal(("Blocked", "Region block #12: another rule"), (elsewhere.Status, elsewhere.LastBlockReason));
        await Until(async () => (await Stored(store, regional.Ip))?.Status == "Normal", "the release was stored");
    }

    [Fact]
    public async Task AnIpTwoRegionsCover_PassesToTheOther_AndIsReleasedWithIt()
    {
        var (_, tracker, defence) = await NewAsync();
        Region(1, 0, 10);
        var first = Region(1, 0, 10);
        var second = Region(2, 0, 20);
        var rec = Located(tracker, "198.51.100.5", 5, 5);
        defence.RegisterBlockedRegion(first);
        defence.ApplyBlockedRegionToKnownIps(first, null, null);
        defence.RegisterBlockedRegion(second);

        defence.UnregisterBlockedRegion(1);
        Assert.Equal(0, defence.UnblockIpsInRegion(first, null, null));
        Assert.Equal(("Blocked", "Region block #2: scans"), (rec.Status, rec.LastBlockReason));

        defence.UnregisterBlockedRegion(2);
        Assert.Equal(1, defence.UnblockIpsInRegion(second, null, null));
        Assert.Equal("Normal", rec.Status);
    }

    // ── I0955 ──

    [Fact]
    public async Task AForwardedForHeader_FromThisMachine_DoesNotChangeTheCallersAddress()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var client = new HttpClient();
        var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/.env");
        request.Headers.Add("X-Forwarded-For", "203.0.113.9, 10.0.0.1");
        var response = client.SendAsync(request);
        var context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("127.0.0.1", DefenceService.ExtractClientIp(context.Request));

        context.Response.Close();
        (await response).Dispose();
    }

    // ── I0969 ──

    [Fact]
    public async Task AnAutomaticBlock_IsStoredAndInTheGateFile_WithoutWaitingForTheFlush()
    {
        var (store, tracker, _) = await NewAsync();
        const string ip = "198.51.100.30";
        for (int i = 0; i < 20; i++) tracker.RecordOutcome(ip, RequestOutcome.InvalidPassword);
        Assert.Equal("Blocked", tracker.Get(ip)!.Status);

        await Until(async () => (await Stored(store, ip))?.Status == "Blocked", "the block was stored");
        // The next start judges by this file until its records load.
        await Until(() => Task.FromResult(GateFile.TryRead(GatePath, out _, out _)?.Ips.Any(e => e.Ip == ip && e.Status == "Blocked") == true),
            "the block reached the gate file");
    }

    // ── I0970 ──

    [Fact]
    public void GeoLookups_GoOverHttps_AndKeepTheStoredShape()
    {
        Assert.StartsWith("https://", DefenceService.GeoIpUrl("185.220.101.1"));

        var tor = DefenceService.ParseGeoIp("""
            {"ip":"185.220.101.1","isp":{"asn":"AS60729","org":"Stiftung Erneuerbare Freiheit","isp":"Stiftung EF"},
             "location":{"country":"Germany","country_code":"DE","city":"Hamburg","state":"Hamburg","zipcode":"","latitude":53.58,"longitude":10,"timezone":"Europe/Berlin","localtime":"2026-12-22T12:49:55"},
             "risk":{"is_mobile":false,"is_vpn":false,"is_tor":true,"is_proxy":false,"is_datacenter":true,"risk_score":100}}
            """)!;
        Assert.Equal(("DE", "Hamburg", "Hamburg", "AS60729 Stiftung Erneuerbare Freiheit", "Stiftung EF"), (tor.CountryCode, tor.RegionName, tor.City, tor.Asn, tor.Isp));
        Assert.Equal((53.58, 10d), (tor.Latitude, tor.Longitude));
        Assert.Equal((true, true, false), (tor.Hosting, tor.Proxy, tor.Mobile));
        Assert.Null(tor.Zip);

        // No verdict is not a verdict of "residential".
        var bare = DefenceService.ParseGeoIp("""{"location":{"country_code":"GB"}}""")!;
        Assert.Null(bare.Hosting);
        Assert.Null(bare.Proxy);
        Assert.Null(bare.Asn);
    }

    [Fact]
    public void AnIpTheGeoServiceCannotPlace_IsNotLocatedAtZeroZero()
    {
        Assert.Null(DefenceService.ParseGeoIp("""
            {"ip":"10.0.0.1","isp":{"asn":"AS0","org":"","isp":""},"location":{"country":"","country_code":"","latitude":0.014,"longitude":-0.008},"risk":{"is_datacenter":false}}
            """));
    }

    // ── I0971 ──

    [Fact]
    public async Task AScanFromManyAddresses_SendsAFewAlerts_ThenOneDigest()
    {
        var (_, tracker, defence) = await NewAsync();
        var sent = new List<string>();
        defence.sendDiscordForTests = b => { lock (sent) sent.Add(b.Embeds[0].Title + "\n" + b.Embeds[0].Description); return Task.CompletedTask; };
        await defence.OpenScoringAsync(tracker);

        for (int i = 0; i < 200; i++)
        {
            string ip = "10.9.0." + i; // private: scoring never reaches out to the geo service
            await defence.RecordRequestAsync(new RequestRow { Ip = ip, Method = "GET", Route = "/klivemail/stats", StatusCode = 401, MatchedRoute = true, DenyReason = "NoProfile" }, RequestOutcome.UnauthRoute);
        }

        Assert.Equal(OmniDefenceAlertBudget.PerKind, sent.Count);
        await defence.SendAlertDigestIfDueAsync(DateTime.UtcNow);
        Assert.Equal(OmniDefenceAlertBudget.PerKind, sent.Count); // the hour is not over

        await defence.SendAlertDigestIfDueAsync(DateTime.UtcNow + OmniDefenceAlertBudget.Window);
        await defence.SendAlertDigestIfDueAsync(DateTime.UtcNow + OmniDefenceAlertBudget.Window);
        string digest = Assert.Single(sent.Skip(OmniDefenceAlertBudget.PerKind));
        Assert.Contains("190 more alerts", digest);
        Assert.Contains("**190** new attackers", digest);
        Assert.Contains("`10.9.0.10`", digest);
    }

    [Fact]
    public void AFloodOfNewAddresses_LeavesRoomForEscalations_AndTheNextHourStartsFresh()
    {
        var budget = new OmniDefenceAlertBudget();
        var now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 100; i++) budget.TryTake(Kind.NewAttacker, "ip" + i, now);
        Assert.False(budget.TryTake(Kind.NewAttacker, "x", now));
        Assert.True(budget.TryTake(Kind.Escalation, "x", now));

        // The new hour's alerts go out even if the last one's digest has not been collected yet.
        var next = now + OmniDefenceAlertBudget.Window;
        Assert.True(budget.TryTake(Kind.NewAttacker, "y", next));
        Assert.Contains("91 more alerts", budget.TakeDigest(next)!.Value.Title);
        Assert.Null(budget.TakeDigest(next + OmniDefenceAlertBudget.Window));
    }
}
