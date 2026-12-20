using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniDefence;

namespace Omnipotent.Tests.AuditFixes.P044_OmniDefence;

public sealed class OmniDefenceAuditFixTests : IDisposable
{
    private readonly string dbPath = Path.Combine(Path.GetTempPath(), "omnidefence-p044-" + Guid.NewGuid().ToString("N") + ".db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); } catch { }
        }
    }

    private async Task<OmniDefenceStore> NewStoreAsync()
    {
        var store = new OmniDefenceStore(dbPath);
        await store.InitializeAsync();
        return store;
    }

    // ---- I0946: a release by hand lasts ----

    [Fact]
    public async Task ReleasedIp_IsNotReblockedByItsNextRequest()
    {
        var store = await NewStoreAsync();
        var tracker = new IpThreatTracker(store);
        await tracker.LoadAsync();
        const string ip = "203.0.113.40";
        var rec = tracker.GetOrCreate(ip);
        lock (rec) { rec.ThreatScore = 250; rec.Status = "Blocked"; rec.LastBlockReason = "Auto: threat score reached 250"; }

        lock (rec)
        {
            rec.Status = "Normal";
            rec.LastBlockReason = null;
            OmniDefenceRoutes.SettleScoreForManualStatus(rec, IpThreatTracker.IpStatus.Normal, tracker);
        }
        var after = tracker.RecordOutcome(ip, RequestOutcome.Success);
        Assert.Equal("Normal", after.Status);
        Assert.Null(after.LastBlockReason);

        // Watch keeps the IP on watch, but no longer one request away from a block.
        lock (rec) { rec.ThreatScore = 250; rec.Status = "Watch"; OmniDefenceRoutes.SettleScoreForManualStatus(rec, IpThreatTracker.IpStatus.Watch, tracker); }
        Assert.Equal("Watch", tracker.RecordOutcome(ip, RequestOutcome.UnauthRoute).Status);
        await store.ShutdownAsync();
    }

    // ---- I0957: credentials in query strings are not stored or served ----

    [Theory]
    [InlineData("?authorization=abc123&x=1", "?authorization=[REDACTED:6]&x=1")]
    [InlineData("?token=t&password=p&page=2", "?token=[REDACTED:1]&password=[REDACTED:1]&page=2")]
    [InlineData("?Session_Token=zz", "?Session_Token=[REDACTED:2]")]
    [InlineData("?file=../../etc/passwd", "?file=../../etc/passwd")]
    [InlineData("?q=hello", "?q=hello")]
    [InlineData("", "")]
    public void RedactSensitiveQuery_BlanksCredentialValuesOnly(string query, string expected)
    {
        Assert.Equal(expected, OmniDefenceStore.RedactSensitiveQuery(query));
        Assert.Equal(expected, OmniDefenceStore.RedactSensitiveQuery(OmniDefenceStore.RedactSensitiveQuery(query)));
    }

    [Fact]
    public async Task StoredRows_KeepNoTokenAndUpkeepScrubsOlderRows()
    {
        var store = await NewStoreAsync();
        await store.InsertRequestAsync(new RequestRow { UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Ip = "203.0.113.1", Route = "/stream", Query = "?authorization=secret-token", MatchedRoute = true });
        // A row from before the redaction, written straight to the table.
        using (var cmd = store.Connection.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO requests (utc_ts, ip, route, query) VALUES ($ts, '203.0.113.2', '/old', '?authorization=old-token&a=1')";
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync();
        }
        await store.RunUpkeepAsync(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), CancellationToken.None);

        var rows = await store.QueryAsync("SELECT query FROM requests ORDER BY id", new());
        Assert.Equal(2, rows.Count);
        Assert.DoesNotContain(rows, r => ((string)r["query"]!).Contains("token", StringComparison.Ordinal) && !((string)r["query"]!).Contains("REDACTED"));
        Assert.Contains(rows, r => (string)r["query"]! == "?authorization=[REDACTED:9]&a=1");
        Assert.Contains(rows, r => (string)r["query"]! == "?authorization=[REDACTED:12]");
        await store.ShutdownAsync();
    }

    // ---- I0961: the request log has retention ----

    [Fact]
    public async Task Upkeep_DropsOldBodiesThenOldRows()
    {
        var store = await NewStoreAsync();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await store.SetSettingAsync(OmniDefenceSettings.StorageKey,
            JsonConvert.SerializeObject(new OmniDefenceSettings { RequestRetentionDays = 30, RequestBodyRetentionDays = 7 }));
        foreach (long age in new[] { 40L, 20L, 1L })
        {
            await store.InsertRequestAsync(new RequestRow
            {
                UtcTimestamp = now - age * 86_400, Ip = "203.0.113.9", Route = "/r" + age, MatchedRoute = true,
                BodyText = "body", HeadersJson = "{\"h\":\"v\"}"
            });
        }

        await store.RunUpkeepAsync(now, CancellationToken.None);

        var rows = await store.QueryAsync("SELECT route, body_text, headers_json FROM requests ORDER BY id", new());
        Assert.Equal(new[] { "/r20", "/r1" }, rows.Select(r => (string)r["route"]!).ToArray());
        Assert.Null(rows[0]["body_text"]);
        Assert.Null(rows[0]["headers_json"]);
        Assert.Equal("body", rows[1]["body_text"]);
        var index = await store.QueryAsync("SELECT name FROM sqlite_master WHERE type='index' AND name='ix_requests_profile_ts'", new());
        Assert.Single(index);
        await store.ShutdownAsync();
    }

    [Fact]
    public void AnonymousBodyToUnknownPath_IsCutToItsStart()
    {
        var row = new RequestRow { MatchedRoute = false, BodyText = new string('x', 70_000) };
        OmniDefenceStore.PrepareForStorage(row);
        Assert.Equal(OmniDefenceStore.UnmatchedBodyKeepChars, row.BodyText!.Length);
        Assert.True(row.BodyTruncated);

        var matched = new RequestRow { MatchedRoute = true, BodyText = new string('x', 70_000) };
        OmniDefenceStore.PrepareForStorage(matched);
        Assert.Equal(70_000, matched.BodyText!.Length);
    }

    // ---- I0962: a failed flush is retried once, then counted ----

    [Fact]
    public async Task FailedFlush_IsRequeuedOnceThenCountedAsDropped()
    {
        var store = await NewStoreAsync();
        await store.ShutdownAsync(); // stops the background flusher, so only these calls flush
        using (var drop = store.Connection.CreateCommand())
        {
            drop.CommandText = "ALTER TABLE requests RENAME TO requests_gone";
            await drop.ExecuteNonQueryAsync();
        }
        for (int i = 0; i < 3; i++) store.EnqueueRequest(new RequestRow { Ip = "203.0.113.3", Route = "/x" });

        await Assert.ThrowsAnyAsync<Exception>(() => store.FlushRequestsAsync());
        Assert.Equal(1, store.AuditFlushFailures);
        Assert.Equal(0, store.DroppedAuditRows);
        Assert.Equal(3, store.PendingAuditRows);
        Assert.NotNull(store.LastAuditFlushError);

        await Assert.ThrowsAnyAsync<Exception>(() => store.FlushRequestsAsync());
        Assert.Equal(3, store.DroppedAuditRows);
        Assert.Equal(0, store.PendingAuditRows);
    }

    // ---- I0974: writes during start-up wait for it ----

    [Fact]
    public async Task WriteDuringInitialize_WaitsForTheSchema()
    {
        var store = new OmniDefenceStore(dbPath);
        Task init = store.InitializeAsync();
        Task write = store.InsertAuthEventAsync(new AuthEventRow { UtcTimestamp = 1, Ip = "203.0.113.4", Type = "UnauthRoute" });
        await Task.WhenAll(init, write);
        Assert.Equal(1, await store.ScalarLongAsync("SELECT COUNT(*) FROM auth_events", new()));
        await store.ShutdownAsync();
    }

    // ---- I0958: scans only public addresses ----

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.1")]
    [InlineData("localhost")]
    [InlineData("192.168.1.10")]
    [InlineData("10.0.0.5")]
    [InlineData("172.20.1.1")]
    [InlineData("100.64.0.1")]
    [InlineData("169.254.1.1")]
    [InlineData("0.0.0.0")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    [InlineData("::ffff:192.168.1.1")]
    [InlineData("2002:c0a8:0101::1")]
    [InlineData("example.com")]
    public void ScanTarget_RefusesNonPublicTargets(string raw) =>
        Assert.False(OmniDefenceRoutes.TryParseScanTarget(raw, out _));

    [Theory]
    [InlineData("8.8.8.8", "8.8.8.8")]
    [InlineData(" 1.1.1.1 ", "1.1.1.1")]
    [InlineData("::ffff:8.8.8.8", "8.8.8.8")]
    [InlineData("2001:4860:4860:0:0:0:0:8888", "2001:4860:4860::8888")]
    public void ScanTarget_AcceptsPublicAddressesInOneForm(string raw, string expected)
    {
        Assert.True(OmniDefenceRoutes.TryParseScanTarget(raw, out string ip));
        Assert.Equal(expected, ip);
    }

    // ---- I0956: the overview permission alone does not see who uses an address ----

    [Fact]
    public void OverviewOnly_RemovesProfileNotesAndFineLocation()
    {
        var rec = new IpRecord
        {
            Ip = "203.0.113.5", AssociatedProfileId = "p1", AssociatedProfileName = "Someone", AssociatedProfileRank = 3,
            Notes = "private", LastBlockReason = "why", ReverseDns = "host.example", Latitude = 51.50735, Longitude = -0.12776, Country = "GB"
        };
        var row = JObject.FromObject(rec);
        OmniDefenceRoutes.OverviewOnly(row);
        Assert.Equal(JTokenType.Null, row[nameof(IpRecord.AssociatedProfileName)]!.Type);
        Assert.Equal(JTokenType.Null, row[nameof(IpRecord.AssociatedProfileId)]!.Type);
        Assert.Equal(JTokenType.Null, row[nameof(IpRecord.Notes)]!.Type);
        Assert.Equal(51.5, row[nameof(IpRecord.Latitude)]!.Value<double>());
        Assert.Equal("GB", row[nameof(IpRecord.Country)]!.Value<string>());

        var compact = JObject.FromObject(OmniDefenceRoutes.CompactIpMap(new[] { rec }, null, 0, whole: false));
        var fields = compact["fields"]!.Values<string>().ToList();
        var first = (JArray)compact["rows"]![0]!;
        Assert.Equal(JTokenType.Null, first[fields.IndexOf("profileName")]!.Type);
        Assert.Equal(JTokenType.Null, first[fields.IndexOf("notes")]!.Type);
        Assert.Equal(-0.1, first[fields.IndexOf("lon")]!.Value<double>());
    }

    // ---- I0973: CSV cells cannot run as formulas ----

    [Fact]
    public void CsvCells_NeutraliseFormulasButKeepNumbers()
    {
        Assert.Equal("\"'=HYPERLINK(\"\"http://x\"\")\"", OmniDefenceRoutes.EscapeCsv("=HYPERLINK(\"http://x\")"));
        Assert.Equal("'@SUM(A1)", OmniDefenceRoutes.EscapeCsv("@SUM(A1)"));
        Assert.Equal("'-cmd", OmniDefenceRoutes.EscapeCsv("-cmd"));
        Assert.Equal("-33.5", OmniDefenceRoutes.CsvCell(-33.5));
        Assert.Equal("-4", OmniDefenceRoutes.CsvCell(-4L));
        Assert.Equal("plain", OmniDefenceRoutes.CsvCell("plain"));
    }

    // ---- I0960: export streams from a reader ----

    [Fact]
    public async Task Export_StreamsCsvAndJsonWithoutBodies()
    {
        var store = await NewStoreAsync();
        await store.InsertRequestAsync(new RequestRow { UtcTimestamp = 5, Ip = "203.0.113.6", Route = "/a", UserAgent = "=evil()", Query = "?token=abc", BodyText = "big", MatchedRoute = true });

        using var csv = new MemoryStream();
        await store.StreamBoundedAsync("SELECT id, ip, route, query, user_agent FROM requests", new(),
            (reader, ct) => OmniDefenceRoutes.WriteCsvAsync(reader, new NonClosingStream(csv), ct), CancellationToken.None);
        string text = System.Text.Encoding.UTF8.GetString(csv.ToArray());
        Assert.StartsWith("id,ip,route,query,user_agent", text);
        Assert.Contains("'=evil()", text);
        Assert.Contains("?token=[REDACTED:3]", text);

        using var json = new MemoryStream();
        await store.StreamBoundedAsync("SELECT id, ip, query FROM requests", new(),
            (reader, ct) => OmniDefenceRoutes.WriteJsonAsync(reader, new NonClosingStream(json), ct), CancellationToken.None);
        var parsed = JArray.Parse(System.Text.Encoding.UTF8.GetString(json.ToArray()));
        Assert.Single(parsed);
        Assert.Equal("203.0.113.6", parsed[0]["ip"]!.Value<string>());
        await store.ShutdownAsync();
    }

    /// <summary>Keeps the MemoryStream readable after the writer disposes it (the export closes the response).</summary>
    private sealed class NonClosingStream(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}
