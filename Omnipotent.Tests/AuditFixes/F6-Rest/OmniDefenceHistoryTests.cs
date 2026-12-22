using Newtonsoft.Json.Linq;
using Omnipotent.Logging;
using Omnipotent.Service_Manager;
using Omnipotent.Services.OmniDefence;
using System.Reflection;
using System.Runtime.CompilerServices;
using DefenceService = Omnipotent.Services.OmniDefence.OmniDefence;

namespace Omnipotent.Tests.AuditFixes.F6Rest;

/// <summary>History recorded before retention existed stays until Klives sets one, and lifting a region block really lets its visitors back in.</summary>
public sealed class OmniDefenceHistoryTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "f6-defence-" + Guid.NewGuid().ToString("N"));
    private static readonly long Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public OmniDefenceHistoryTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(dir);
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private async Task<OmniDefenceStore> OpenAsync()
    {
        var store = new OmniDefenceStore(Path.Combine(dir, "omnidefence.db"));
        await store.InitializeAsync();
        return store;
    }

    private static async Task<OmniDefenceSettings> SettingsAsync(OmniDefenceStore store) =>
        OmniDefenceSettings.Parse(await store.GetSettingAsync(OmniDefenceSettings.StorageKey));

    private static async Task ExecAsync(OmniDefenceStore store, string sql)
    {
        using var cmd = store.Connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>A database as the build before retention left it: requests, and settings without the retention fields (or none, or unreadable).</summary>
    private async Task<OmniDefenceStore> OldDatabaseAsync(string? settingsJson)
    {
        var store = await OpenAsync();
        await ExecAsync(store, "DELETE FROM od_settings");
        await ExecAsync(store, $@"INSERT INTO requests (utc_ts, ip, route, query, body_text, headers_json) VALUES
            ({Now - 400 * 86_400L}, '203.0.113.2', '/ancient', '?authorization=old-token', 'payload', '{{""h"":""v""}}'),
            ({Now - 90 * 86_400L}, '203.0.113.2', '/older', '', 'payload', '{{""h"":""v""}}')");
        if (settingsJson != null) await store.SetSettingAsync(OmniDefenceSettings.StorageKey, settingsJson);
        await store.ShutdownAsync();
        TestSqlitePools.ClearUnder(dir);
        return await OpenAsync();
    }

    [Theory]
    [InlineData("{\"AutoWatchScore\":70}")]
    [InlineData(null)]
    [InlineData("{not json")]
    public async Task ADatabaseWithRequests_KeepsEverything_AndStillMasksCredentials(string? settingsJson)
    {
        var store = await OldDatabaseAsync(settingsJson);
        await store.RunUpkeepAsync(Now, CancellationToken.None);

        var rows = await store.QueryAsync("SELECT route, query, body_text, headers_json FROM requests ORDER BY id", new());
        Assert.Equal(new[] { "/ancient", "/older" }, rows.Select(r => (string)r["route"]!));
        Assert.All(rows, r => Assert.Equal(("payload", "{\"h\":\"v\"}"), ((string)r["body_text"]!, (string)r["headers_json"]!)));
        Assert.DoesNotContain("old-token", (string)rows[0]["query"]!);
        var settings = await SettingsAsync(store);
        Assert.Equal((0, 0, 0), (settings.RequestRetentionDays, settings.RequestBodyRetentionDays, settings.IdleIpRecordDays));
        await store.ShutdownAsync();
    }

    [Fact]
    public async Task ARetentionKlivesSets_Applies()
    {
        var store = await OldDatabaseAsync("{\"RequestRetentionDays\":365,\"RequestBodyRetentionDays\":30}");
        await store.RunUpkeepAsync(Now, CancellationToken.None);
        var row = Assert.Single(await store.QueryAsync("SELECT route, body_text FROM requests", new()));
        Assert.Equal("/older", row["route"]);
        Assert.Null(row["body_text"]);
        await store.ShutdownAsync();
    }

    [Fact]
    public async Task ANewDatabase_StartsWithTheStandardRetention_AndAChoiceOfKeepingStays()
    {
        var store = await OpenAsync();
        var settings = await SettingsAsync(store);
        Assert.Equal((365, 30, 90), (settings.RequestRetentionDays, settings.RequestBodyRetentionDays, settings.IdleIpRecordDays));

        // Set to 0 by hand while still empty: a later start leaves it.
        var saved = JObject.FromObject(settings);
        saved["RequestRetentionDays"] = 0;
        await store.SetSettingAsync(OmniDefenceSettings.StorageKey, saved.ToString());
        await store.ShutdownAsync();
        TestSqlitePools.ClearUnder(dir);
        store = await OpenAsync();
        Assert.Equal(0, (await SettingsAsync(store)).RequestRetentionDays);
        await store.ShutdownAsync();
    }

    private static (IpThreatTracker, DefenceService) Service(OmniDefenceStore store, string dir)
    {
        var defence = new DefenceService { gateSnapshotPathForTests = Path.Combine(dir, OmniDefenceGateSnapshot.FileName) };
        var tracker = new IpThreatTracker(store) { AutoEscalated = defence.OnAutoEscalated };
        defence.UseStoreForTests(store, tracker);
        typeof(DefenceService).GetField("readSnapshots", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(defence, new OmniDefenceReadSnapshotCache(Path.Combine(dir, "reads"), _ => { }));
        return (tracker, defence);
    }

    [Fact(Timeout = 60_000)]
    public async Task KeepingEverything_IsToldOnce_AndNotAtAllOnceARetentionIsSet()
    {
        var store = await OldDatabaseAsync(null);
        var (_, defence) = Service(store, dir);
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
        var logger = new OmniLogging();
        typeof(OmniService).GetField("ServiceActive", any)!.SetValue(logger, true); // log calls wait for it
        typeof(OmniServiceManager).GetField("logger", any)!.SetValue(manager, logger);
        typeof(OmniService).GetField("serviceManager", any)!.SetValue(defence, manager);
        int sent = 0;
        defence.sendDiscordForTests = _ => { sent++; return Task.CompletedTask; };

        await defence.TellRequestLogIsKeptAsync();
        await defence.TellRequestLogIsKeptAsync();
        Assert.Equal(1, sent);

        await ExecAsync(store, "DELETE FROM od_settings WHERE key = 'retention.notice.v1'");
        typeof(DefenceService).GetField("settings", any)!.SetValue(defence, new OmniDefenceSettings { RequestRetentionDays = 365 });
        await defence.TellRequestLogIsKeptAsync();
        Assert.Equal(1, sent);
        await store.ShutdownAsync();
    }

    [Fact]
    public async Task ReleasingARegion_StartsTheScoreAgain_SoTheNextRequestDoesNotBlock()
    {
        var store = await OpenAsync();
        var (tracker, defence) = Service(store, dir);
        await tracker.LoadAsync();
        var region = new BlockedRegionRow { Id = 1, LatMin = 0, LatMax = 10, LonMin = 0, LonMax = 10, Reason = "scans" };
        var visitor = tracker.GetOrCreate("198.51.100.4");
        visitor.Latitude = 5;
        visitor.Longitude = 5;
        var attacker = tracker.GetOrCreate("198.51.100.5");
        attacker.Latitude = 5;
        attacker.Longitude = 5;
        attacker.ThreatScore = 240;
        tracker.SetStatus(attacker.Ip, IpThreatTracker.IpStatus.Blocked, "Auto: threat score reached 240");

        defence.RegisterBlockedRegion(region);
        defence.ApplyBlockedRegionToKnownIps(region, null, null);
        for (int i = 0; i < 250; i++) tracker.RecordOutcome(visitor.Ip, RequestOutcome.PreBlocked);
        Assert.True(visitor.ThreatScore >= tracker.AutoBlockScore);

        defence.UnregisterBlockedRegion(1);
        Assert.Equal(1, defence.UnblockIpsInRegion(region, null, null));
        tracker.RecordOutcome(visitor.Ip, RequestOutcome.Success);
        Assert.Equal("Normal", visitor.Status);
        // Blocked for what it did, not for where it is: that stands.
        Assert.Equal(("Blocked", 240d), (attacker.Status, attacker.ThreatScore));
        await store.ShutdownAsync();
    }
}
