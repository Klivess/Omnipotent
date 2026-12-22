using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniDefence;
using System.Net;
using System.Net.Sockets;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;

namespace Omnipotent.Tests.AuditFixes.P044_OmniDefence;

public sealed class OmniDefenceAuditFixTests : IDisposable
{
    private readonly string dbPath = Path.Combine(Path.GetTempPath(), "omnidefence-p044-" + Guid.NewGuid().ToString("N") + ".db");

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(dbPath);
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

    // ---- I0958: scans only public addresses, and not the server's own network ----

    private static readonly (IPAddress, int)[] HomeNetwork =
    {
        (IPAddress.Loopback, 8), (IPAddress.IPv6Loopback, 128), (IPAddress.Parse("192.168.1.10"), 24),
        (IPAddress.Parse("81.2.69.142"), 24), (IPAddress.Parse("fe80::5%4"), 64),
        (IPAddress.Parse("2a00:1450:1:2::10"), 64), (IPAddress.Parse("2a00:1450:9:9::20"), 128),
        (IPAddress.Parse("2a01:4f8:0:1230::1"), 60),
    };

    [Theory]
    [InlineData("81.2.69.142", false)]            // the machine's own public IPv4
    [InlineData("::ffff:81.2.69.142", false)]
    [InlineData("81.2.69.143", true)]             // a stranger at the same provider
    [InlineData("2a00:1450:1:2::10", false)]      // its own IPv6
    [InlineData("2a00:1450:1:2:abcd::1", false)]  // a device on the same /64
    [InlineData("2a00:1450:1:3::1", true)]
    [InlineData("2a00:1450:9:9:1::1", false)]     // reported as /128, on the same /64 all the same
    [InlineData("2a01:4f8:0:123f::1", false)]     // inside the /60
    [InlineData("2a01:4f8:0:1240::1", true)]
    public void ScanTarget_RefusesTheServersOwnNetwork(string raw, bool allowed) =>
        Assert.Equal(allowed, OmniDefenceRoutes.TryParseScanTarget(raw, HomeNetwork, out _));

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
        Assert.False(OmniDefenceRoutes.TryParseScanTarget(raw, HomeNetwork, out _));

    [Theory]
    [InlineData("8.8.8.8", "8.8.8.8")]
    [InlineData(" 1.1.1.1 ", "1.1.1.1")]
    [InlineData("::ffff:8.8.8.8", "8.8.8.8")]
    [InlineData("2001:4860:4860:0:0:0:0:8888", "2001:4860:4860::8888")]
    public void ScanTarget_AcceptsPublicAddressesInOneForm(string raw, string expected)
    {
        Assert.True(OmniDefenceRoutes.TryParseScanTarget(raw, HomeNetwork, out string ip));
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

    [Theory]
    [InlineData("Residential,Authenticated,RealInput", "Human", "Residential,RealInput")]
    [InlineData("Authenticated,Website", "LikelyHuman", "Website")]
    public void OverviewOnly_DoesNotSayWhichAddressIsTheOwners(string tags, string expectedClass, string expectedTags)
    {
        var owner = new IpRecord { Ip = "203.0.113.7", Classification = "Owner", ClassConfidence = 1.0, ClassTags = tags };
        var visitor = new IpRecord { Ip = "203.0.113.8", Classification = "VulnScanner", ClassConfidence = 0.99, ClassTags = "Tor" };

        var row = JObject.FromObject(owner);
        OmniDefenceRoutes.OverviewOnly(row);
        Assert.Equal(expectedClass, row[nameof(IpRecord.Classification)]!.Value<string>());
        Assert.Equal(expectedTags, row[nameof(IpRecord.ClassTags)]!.Value<string>());
        var other = JObject.FromObject(visitor);
        OmniDefenceRoutes.OverviewOnly(other);
        Assert.Equal("VulnScanner", other[nameof(IpRecord.Classification)]!.Value<string>());
        Assert.Equal(other[nameof(IpRecord.ClassConfidence)]!.Value<double>(), row[nameof(IpRecord.ClassConfidence)]!.Value<double>());

        string limited = JsonConvert.SerializeObject(OmniDefenceRoutes.CompactIpMap(new[] { owner }, null, 0, whole: false));
        Assert.Contains($"\"{expectedClass}\",0.9,\"{expectedTags}\"", limited);
        Assert.DoesNotContain("Owner", limited);
        Assert.DoesNotContain("Authenticated", limited);
        Assert.Contains("\"Owner\",1.0", JsonConvert.SerializeObject(OmniDefenceRoutes.CompactIpMap(new[] { owner }, null, 0)));

        string overview = "{\"asOfUtc\":\"2026-12-01T10:00:00.1234567+00:00\",\"review\":{\"hostileAnswered\":[],\"benignPenalised\":["
            + "{\"ip\":\"203.0.113.7\",\"classification\":\"Owner\",\"confidence\":1.0,\"reason\":\"private\",\"tags\":\"" + tags + "\"}]}}";
        string shown = OmniDefenceRoutes.OverviewWithoutOwners(overview);
        Assert.Contains("\"asOfUtc\":\"2026-12-01T10:00:00.1234567+00:00\"", shown);
        Assert.Contains("203.0.113.7", shown);
        Assert.DoesNotContain("Owner", shown);
        Assert.DoesNotContain("private", shown);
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

    // Yields 5,000 rows, then counts for hours: past the deadline with part of the body sent.
    private const string StallsAfterSomeRows =
        "SELECT 'a long enough cell to fill the write buffer' AS cell FROM (WITH RECURSIVE a(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM a WHERE x < 5000) SELECT x FROM a) "
        + "UNION ALL SELECT CAST(COUNT(*) AS TEXT) FROM (WITH RECURSIVE b(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM b) SELECT x FROM b)";

    [Theory]
    [InlineData("csv")]
    [InlineData("json")]
    public async Task Export_CutShort_IsAFailedDownloadAndLogged(string format)
    {
        var store = await NewStoreAsync();
        var logged = new List<Exception>();
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => ServeAsync(req => OmniDefenceRoutes.SendExportAsync(
            store, req, StallsAfterSomeRows, format, TimeSpan.FromSeconds(1),
            (ex, _) => { logged.Add(ex); return Task.CompletedTask; })));
        Assert.IsAssignableFrom<OperationCanceledException>(Assert.Single(logged));
        await store.ShutdownAsync();
    }

    [Theory]
    [InlineData("csv")]
    [InlineData("json")]
    public async Task Export_Whole_CompletesTheDownload(string format)
    {
        var store = await NewStoreAsync();
        var (status, body) = await ServeAsync(req => OmniDefenceRoutes.SendExportAsync(
            store, req, "SELECT 1 AS n UNION ALL SELECT 2", format, TimeSpan.FromSeconds(10), (ex, _) => throw ex));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(format == "csv" ? "n\n1\n2\n" : "[{\"n\":1},{\"n\":2}]", body.Replace("\r\n", "\n"));
        await store.ShutdownAsync();
    }

    private static async Task<(HttpStatusCode, string)> ServeAsync(Func<ApiService.UserRequest, Task> handler)
    {
        var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        int port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        using var client = new HttpClient();
        async Task<(HttpStatusCode, string)> Fetch()
        {
            using var response = await client.GetAsync($"http://127.0.0.1:{port}/omnidefence/export");
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }
        Task<(HttpStatusCode, string)> fetch = Fetch();
        HttpListenerContext context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await handler(new ApiService.UserRequest { route = "/omnidefence/export", req = context.Request, context = context })
            .WaitAsync(TimeSpan.FromSeconds(20));
        return await fetch.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // ---- I0963: the read deadline stops a statement that has not returned a row yet ----

    [Fact]
    public async Task BoundedRead_InterruptsAStatementBeforeItsFirstRow()
    {
        var store = await NewStoreAsync();
        const string endless = "WITH RECURSIVE a(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM a) SELECT COUNT(*) AS n FROM a";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
        {
            Task read = Task.Run(() => store.QueryBoundedAsync(endless, new(), deadline.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(20)));
        }
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");

        // The slot and the pooled connection are both good for the next read.
        var rows = await store.QueryBoundedAsync("SELECT 7 AS n", new(), CancellationToken.None);
        Assert.Equal(7L, rows.Single()["n"]);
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
