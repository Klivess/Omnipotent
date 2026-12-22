using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniDefence;
using DefenceService = Omnipotent.Services.OmniDefence.OmniDefence;

namespace Omnipotent.Tests.AuditFixes.R07_FrontDoor;

public sealed class OmniDefenceFrontDoorTests : IDisposable
{
    private readonly string dbPath = Path.Combine(Path.GetTempPath(), "omnidefence-r07-" + Guid.NewGuid().ToString("N") + ".db");
    private static readonly long Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(dbPath);
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(dbPath + suffix); } catch { }
        }
    }

    private async Task<OmniDefenceStore> NewStoreAsync()
    {
        var store = new OmniDefenceStore(dbPath);
        await store.InitializeAsync();
        return store;
    }

    /// <summary>A row as the server wrote it before bodies were masked on the way in.</summary>
    private static async Task OldRowAsync(OmniDefenceStore store, string route, string? body, string? hash = "h")
    {
        using var cmd = store.Connection.CreateCommand();
        cmd.CommandText = "INSERT INTO requests (utc_ts, ip, route, body_text, body_hash) VALUES ($ts, '203.0.113.2', $route, $body, $hash)";
        cmd.Parameters.AddWithValue("$ts", Now);
        cmd.Parameters.AddWithValue("$route", route);
        cmd.Parameters.AddWithValue("$body", (object?)body ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$hash", (object?)hash ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    // ---- I0890 ----

    [Fact]
    public async Task Upkeep_Scrubs_The_Secrets_Of_Old_Bodies_Once_And_Keeps_The_Rest()
    {
        var store = await NewStoreAsync();
        await OldRowAsync(store, "/KMProfiles/Login", "{\"password\":\"hunter2-login\"}");
        await OldRowAsync(store, "/KMProfiles/AttemptLogin", "\"hunter2-bare\"");
        await OldRowAsync(store, "/KMProfiles/AttemptLogin", null); // its text aged out, its hash did not
        await OldRowAsync(store, "/omnigram/app", "{\"appSecret\":\"hunter2-app\",\"appId\":\"42\"}");
        await OldRowAsync(store, "/klivechat/send", "{\"text\":\"hello\"}");
        await OldRowAsync(store, "/form", "user=a&password=[REDACTED]", hash: null); // written since, already masked
        await OldRowAsync(store, "/KMProfiles/ChangeProfilePassword", "hunter2-" + "Raw99"); // retired: the raw body was the password
        await OldRowAsync(store, "/kmprofiles/changeprofilepassword/", null);
        // The query scrub of the first round has run on this database.
        await store.SetSettingAsync(OmniDefenceStore.QueryScrubWatermarkKey, "8");

        await store.RunUpkeepAsync(Now, CancellationToken.None);

        var rows = await store.QueryAsync("SELECT body_text, body_hash FROM requests ORDER BY id", new());
        Assert.Equal(new object?[] { null, null, null, "{\"appSecret\":\"[REDACTED]\",\"appId\":\"42\"}", "{\"text\":\"hello\"}", "user=a&password=[REDACTED]", null, null },
            rows.Select(r => r["body_text"]).ToArray());
        Assert.Equal(new object?[] { null, null, null, null, "h", null, null, null }, rows.Select(r => r["body_hash"]).ToArray());

        // Done: only rows after the watermark are looked at again.
        var mark = await store.QueryAsync($"SELECT value FROM od_settings WHERE key='{OmniDefenceStore.BodyScrubWatermarkKey}'", new());
        Assert.Contains("8", Assert.Single(mark)["value"]!.ToString());
        await store.ShutdownAsync();
        TestSqlitePools.ClearUnder(dbPath);
        // Not only out of the rows: out of the files.
        foreach (string file in new[] { dbPath, dbPath + "-wal" }.Where(File.Exists))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            Assert.DoesNotContain("hunter2", System.Text.Encoding.Latin1.GetString(bytes.ToArray()));
        }
    }

    [Fact]
    public async Task Upkeep_Scrubs_Across_Batches()
    {
        var store = await NewStoreAsync();
        using (var cmd = store.Connection.CreateCommand())
        {
            cmd.CommandText = @"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < 1300)
                INSERT INTO requests (utc_ts, ip, route, body_text, body_hash) SELECT $ts, '203.0.113.2', '/KMProfiles/Login', '{""password"":""p""}', 'h' FROM n";
            cmd.Parameters.AddWithValue("$ts", Now);
            await cmd.ExecuteNonQueryAsync();
        }
        await store.RunUpkeepAsync(Now, CancellationToken.None);
        Assert.Empty(await store.QueryAsync("SELECT id FROM requests WHERE body_text IS NOT NULL OR body_hash IS NOT NULL", new()));
        await store.ShutdownAsync();
    }

    [Fact]
    public void A_Row_The_Scrub_Has_Not_Reached_Is_Redacted_On_Read()
    {
        Assert.Equal((null, true), OmniDefenceStore.RedactStoredBody("/KMProfiles/Login", "{\"password\":\"p\"}", "h"));
        Assert.Equal((null, true), OmniDefenceStore.RedactStoredBody("/KMProfiles/ChangeProfilePassword", "My" + "NewPass99", "h"));
        Assert.Equal((null, true), OmniDefenceStore.RedactStoredBody("/KMProfiles/ChangeProfilePassword", null, "h"));
        Assert.Equal(("{\"text\":\"hello\"}", false), OmniDefenceStore.RedactStoredBody("/klivechat/send", "{\"text\":\"hello\"}", "h"));
        Assert.Equal((null, false), OmniDefenceStore.RedactStoredBody("/klivechat/send", null, "h"));
        Assert.Equal((null, false), OmniDefenceStore.RedactStoredBody(null, null, null));
    }

    // ---- I0948 ----

    [Fact]
    public async Task An_IPv6_Networks_Record_Shows_The_Requests_Of_All_Its_Addresses()
    {
        var store = await NewStoreAsync();
        const string key = "2001:db8:1:2::";
        await store.UpsertIpRecordAsync(new IpRecord { Ip = key, Status = "Watch" });
        foreach (string ip in new[] { "2001:db8:1:2::5", "2001:db8:1:2:aaaa::9", "2001:db8:1:3::5", "203.0.113.7" })
        {
            await store.InsertRequestAsync(new RequestRow { UtcTimestamp = Now, Ip = ip, Method = "GET", Route = "/x" });
            await store.InsertAuthEventAsync(new AuthEventRow { UtcTimestamp = Now, Ip = ip, Type = "Login" });
            await store.InsertIpEventAsync(new IpEventRow { UtcTimestamp = Now, Ip = ip, Kind = "Block" });
        }

        foreach (string opened in new[] { key, "2001:db8:1:2::5" })
        {
            string detail = Newtonsoft.Json.JsonConvert.SerializeObject(await store.GetIpDetailBoundedAsync(opened, "SELECT ip, route FROM requests", CancellationToken.None));
            Assert.Contains("\"Watch\"", detail);
            Assert.Equal(3, Count(detail, "2001:db8:1:2::5"));
            Assert.Equal(3, Count(detail, "2001:db8:1:2:aaaa::9"));
            Assert.DoesNotContain("2001:db8:1:3::5", detail);
        }
        string v4 = Newtonsoft.Json.JsonConvert.SerializeObject(await store.GetIpDetailBoundedAsync("203.0.113.7", "SELECT ip, route FROM requests", CancellationToken.None));
        Assert.Equal(3, Count(v4, "203.0.113.7"));

        // The traffic list's IP filter, by the record's address and by one caller's.
        Assert.Equal(2, (await FilteredAsync(store, key)).Count);
        Assert.Equal("2001:db8:1:2::5", Assert.Single(await FilteredAsync(store, "2001:db8:1:2::5"))["ip"]);
        Assert.Single(await FilteredAsync(store, "203.0.113.7"));
        await store.ShutdownAsync();

        static int Count(string text, string part) => (text.Length - text.Replace(part, "").Length) / part.Length;
    }

    private static async Task<List<Dictionary<string, object?>>> FilteredAsync(OmniDefenceStore store, string ip)
    {
        var sql = new System.Text.StringBuilder("SELECT ip FROM requests WHERE 1=1");
        var p = new Dictionary<string, object?>();
        OmniDefenceRoutes.AppendIpFilter(sql, p, ip);
        return await store.QueryAsync(sql.ToString(), p);
    }

    // ---- I0966 ----

    [Fact]
    public async Task A_Blocked_Ip_Is_Refused_On_A_Trap_Route_And_Others_Are_Trapped()
    {
        var store = await NewStoreAsync();
        await store.UpsertIpRecordAsync(new IpRecord { Ip = "203.0.113.1", Status = "Blocked" });
        await store.UpsertIpRecordAsync(new IpRecord { Ip = "203.0.113.2", Status = "Tarpit" });
        var tracker = new IpThreatTracker(store);
        var defence = new DefenceService();
        defence.UseStoreForTests(store, tracker);
        await tracker.LoadAsync();
        var traps = (System.Collections.Concurrent.ConcurrentDictionary<string, string>)typeof(DefenceService)
            .GetField("honeypotRoutes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(defence)!;
        traps["/trap"] = "JunkJson";

        Assert.Equal(IpThreatTracker.GateDecision.Block, defence.EvaluateRequestGate("203.0.113.1", "/trap"));
        Assert.Equal(IpThreatTracker.GateDecision.Honeypot, defence.EvaluateRequestGate("203.0.113.2", "/trap"));
        Assert.Equal(IpThreatTracker.GateDecision.Honeypot, defence.EvaluateRequestGate("203.0.113.3", "/trap"));
        Assert.Equal(IpThreatTracker.GateDecision.Allow, defence.EvaluateRequestGate("203.0.113.3", "/other"));
        await store.ShutdownAsync();
    }
}
