using System.Collections.Specialized;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Omnipotent.Services.KliveAPI;
using Omnipotent.Services.KliveAPI.Telemetry;
using Omnipotent.Tests.KliveAPI.Telemetry;

namespace Omnipotent.Tests.AuditFixes.P064KliveAPI;

public sealed class KliveApiTelemetryAuditTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"telemetry-audit-{Guid.NewGuid():N}.db");
    private readonly string _statsDir = Path.Combine(Path.GetTempPath(), "omni-apistats-audit-" + Guid.NewGuid().ToString("N"));
    private long _now = 1_760_000_400_000 - (1_760_000_400_000 % 3_600_000) + 30_000;

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(_dbPath);
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); } catch { }
        }
        try { Directory.Delete(_statsDir, recursive: true); } catch { }
    }

    private ApiTelemetry NewEngine(TelemetryDb? db = null)
    {
        var tel = new ApiTelemetry(new TelemetryOptions(), db) { NowMs = () => _now };
        tel.AdvanceClock(_now);
        return tel;
    }

    // ── I0903: statistics buckets per verb ──

    [Fact]
    public async Task Statistics_InventedVerbsAndMethodMismatchesAddNoRouteBuckets()
    {
        string path = Path.Combine(_statsDir, "RequestStatistics.json");
        var store = new KliveApiStatisticsStore(path, saveInterval: TimeSpan.FromMinutes(10));
        for (int i = 0; i < 50; i++) store.RecordRequest("/ping", "FOO" + i, 405, TimeSpan.FromMilliseconds(1), matchedRoute: true);
        for (int i = 0; i < 50; i++) store.RecordRequest("/ping", "BAR" + i, 200, TimeSpan.FromMilliseconds(1), matchedRoute: true);
        store.RecordRequest("/ping", "GET", 200, TimeSpan.FromMilliseconds(1), matchedRoute: true);
        await store.FlushAsync();

        var saved = Newtonsoft.Json.Linq.JObject.Parse(await File.ReadAllTextAsync(path));
        var keys = saved["Routes"]!.Select(r => (string)r["RouteKey"]!).OrderBy(k => k).ToList();
        Assert.Equal(new[] { "GET /ping", "OTHER /ping" }, keys);
        Assert.Equal(101, store.TotalRequests);
    }

    [Fact]
    public async Task Statistics_SavedInventedVerbsAreFoldedOnLoad()
    {
        Directory.CreateDirectory(_statsDir);
        string path = Path.Combine(_statsDir, "RequestStatistics.json");
        var routes = Enumerable.Range(0, 30).Select(i => new { RouteKey = $"X{i} /ping", Route = "/ping", Method = $"X{i}", Requests = 2L })
            .Append(new { RouteKey = "GET /ping", Route = "/ping", Method = "GET", Requests = 5L });
        await File.WriteAllTextAsync(path, JsonConvert.SerializeObject(new { TotalRequests = 65, Days = Array.Empty<object>(), Routes = routes }));

        var store = new KliveApiStatisticsStore(path, saveInterval: TimeSpan.FromMinutes(10));
        await store.InitializeAsync();
        await store.FlushAsync();

        var saved = Newtonsoft.Json.Linq.JObject.Parse(await File.ReadAllTextAsync(path));
        var byKey = saved["Routes"]!.ToDictionary(r => (string)r["RouteKey"]!, r => (long)r["Requests"]!);
        Assert.Equal(2, byKey.Count);
        Assert.Equal(60, byKey["OTHER /ping"]);
        Assert.Equal(5, byKey["GET /ping"]);
    }

    // ── I0904: route series keyed by caller casing / verb ──

    [Fact]
    public void Telemetry_CasingVariantsShareOneSeriesAndMethodMismatchIsUnmatched()
    {
        var tel = NewEngine();
        tel.Fold(TraceHelpers.Make("/KliveAPI/Ping"));
        tel.Fold(TraceHelpers.Make("/kliveapi/ping"));
        tel.Fold(TraceHelpers.Make("/KLIVEAPI/PING"));
        for (int i = 0; i < 20; i++)
        {
            var t = TraceHelpers.Make("/KliveAPI/Ping", method: "FOO" + i, status: 405);
            t.DenyReason = "IncorrectHTTPMethod";
            tel.Fold(t);
        }

        var m1 = tel.RequestStore(TelemetryTier.M1);
        Assert.Equal(3, m1.Get(m1.OpenStart, "GET /KliveAPI/Ping")!.Count);
        Assert.Null(m1.Get(m1.OpenStart, "GET /kliveapi/ping"));
        Assert.Equal(20, m1.Get(m1.OpenStart, ApiTelemetry.UnmatchedSeries)!.Count);
        Assert.DoesNotContain(m1.Open.Keys, k => k.StartsWith("FOO", StringComparison.Ordinal));
    }

    // ── I0914 + I0904: history load reads only what is kept, known routes from recent tiers ──

    [Fact]
    public void LoadHistory_SkipsOldRouteRowsAndRebuildsKnownRoutesFromRecentTiers()
    {
        var db = new TelemetryDb(_dbPath);
        db.Migrate();
        long hour = TelemetryTiers.Align(_now, TelemetryTier.H1);
        long old = hour - 20 * 86_400_000L;
        long recent = hour - 3_600_000;
        byte[] payload = new TelemetryBucket { Count = 1 }.Serialize();
        db.UpsertBuckets(new List<TelemetryDb.BucketRow>
        {
            new(TelemetryDb.KindRequests, TelemetryTier.H1, old, ApiTelemetry.GlobalSeries, payload),
            new(TelemetryDb.KindRequests, TelemetryTier.H1, old, ApiTelemetry.UnmatchedSeries, payload),
            new(TelemetryDb.KindRequests, TelemetryTier.H1, old, "GET /old", payload),
            new(TelemetryDb.KindRequests, TelemetryTier.H1, recent, "GET /Recent", payload),
            new(TelemetryDb.KindRequests, TelemetryTier.H1, recent, "FOO1 /ping", payload),
        });

        var tel = NewEngine(db);
        tel.LoadHistory();

        var h1 = tel.RequestStore(TelemetryTier.H1);
        Assert.NotNull(h1.Get(old, ApiTelemetry.GlobalSeries));
        Assert.NotNull(h1.Get(old, ApiTelemetry.UnmatchedSeries));
        Assert.Null(h1.Get(old, "GET /old"));
        Assert.NotNull(h1.Get(recent, "GET /Recent"));

        // The casing seen in recent history is the one new traffic joins.
        tel.Fold(TraceHelpers.Make("/recent"));
        var m1 = tel.RequestStore(TelemetryTier.M1);
        Assert.Equal(1, m1.Get(m1.OpenStart, "GET /Recent")!.Count);
    }

    [Fact]
    public void LoadHistory_KeepsTheCasingMostCallersUse()
    {
        var db = new TelemetryDb(_dbPath);
        db.Migrate();
        long hour = TelemetryTiers.Align(_now, TelemetryTier.H1);
        db.UpsertBuckets(new List<TelemetryDb.BucketRow>
        {
            new(TelemetryDb.KindRequests, TelemetryTier.H1, hour - 7_200_000, "GET /RECENT", new TelemetryBucket { Count = 1 }.Serialize()),
            new(TelemetryDb.KindRequests, TelemetryTier.H1, hour - 3_600_000, "GET /Recent", new TelemetryBucket { Count = 50 }.Serialize()),
        });
        var tel = NewEngine(db);
        tel.LoadHistory();
        tel.Fold(TraceHelpers.Make("/recent"));
        var m1 = tel.RequestStore(TelemetryTier.M1);
        Assert.Equal(1, m1.Get(m1.OpenStart, "GET /Recent")!.Count);
    }

    private static JsonDocument RouteDetail(ApiTelemetry tel, string route)
    {
        var p = new NameValueCollection { ["range"] = "24h", ["route"] = route };
        Assert.True(TelemetryQuery.TryParse(p, TelemetryQueryKind.Route, tel.NowMs(), out var q, out _));
        return JsonDocument.Parse(tel.BuildQuery(q));
    }

    [Theory]
    [InlineData(false)] // the casing first seen names the series
    [InlineData(true)]  // the registered path does
    public async Task RouteAndTraceQueries_FindTrafficWhateverCasingCameFirst(bool registered)
    {
        var db = new TelemetryDb(_dbPath);
        var tel = NewEngine(db);
        if (registered) tel.Options.RegisteredPath = path => path.Equals("/KliveAPI/x", StringComparison.OrdinalIgnoreCase) ? "/KliveAPI/x" : null;
        tel.LoadHistory();
        tel.Fold(TraceHelpers.Make("/KLIVEAPI/x", status: 401));
        tel.Fold(TraceHelpers.Make("/KliveAPI/x"));

        string name = registered ? "/KliveAPI/x" : "/KLIVEAPI/x";
        foreach (string asked in new[] { "/KliveAPI/x", "/KLIVEAPI/x", "/kliveapi/x" })
        {
            using var detail = RouteDetail(tel, asked);
            Assert.Equal(name, detail.RootElement.GetProperty("route").GetString());
            Assert.Equal(2, detail.RootElement.GetProperty("kpi").GetProperty("count").GetInt64());
            Assert.Equal(2, detail.RootElement.GetProperty("exemplars").GetArrayLength());
        }

        tel.FlushForTest();
        long realNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); // traces carry the real clock
        using var views = new TelemetryTraceViews(db, () => realNow);
        var query = new TelemetryTraceViews.ListQuery("24h", null, null, "/KliveAPI/x", "GET", null, null, "recent", 100);
        await WaitUntil(() => views.TryGetList(query) != null);
        using var list = JsonDocument.Parse(views.TryGetList(query)!.RawBody);
        Assert.Equal(2, list.RootElement.GetProperty("traces").GetArrayLength());
    }

    [Fact]
    public void RowsSavedUnderAnotherCasingJoinTheRegisteredRoute()
    {
        var db = new TelemetryDb(_dbPath);
        db.Migrate();
        long hour = TelemetryTiers.Align(_now, TelemetryTier.H1);
        // The table reads the minutes, its sparklines the hours.
        foreach (TelemetryTier tier in new[] { TelemetryTier.M1, TelemetryTier.H1 })
        {
            db.UpsertBuckets(new List<TelemetryDb.BucketRow>
            {
                new(TelemetryDb.KindRequests, tier, hour - 7_200_000, "GET /KLIVEAPI/x", new TelemetryBucket { Count = 50 }.Serialize()),
                new(TelemetryDb.KindRequests, tier, hour - 3_600_000, "GET /KliveAPI/x", new TelemetryBucket { Count = 3 }.Serialize()),
            });
        }
        var tel = NewEngine(db);
        tel.LoadHistory();
        // As on a first start: the history is loaded before the routes are registered.
        tel.Options.RegisteredPath = path => path.Equals("/KliveAPI/x", StringComparison.OrdinalIgnoreCase) ? "/KliveAPI/x" : null;
        tel.Fold(TraceHelpers.Make("/kliveapi/X"));

        var m1 = tel.RequestStore(TelemetryTier.M1);
        Assert.Equal(1, m1.Get(m1.OpenStart, "GET /KliveAPI/x")!.Count);
        using var detail = RouteDetail(tel, "/KliveAPI/x");
        Assert.Equal(54, detail.RootElement.GetProperty("kpi").GetProperty("count").GetInt64());

        using var table = JsonDocument.Parse(tel.BuildQuery(new TelemetryQuery { Kind = TelemetryQueryKind.Routes, RangeKey = "24h" }));
        var row = Assert.Single(table.RootElement.GetProperty("routes").EnumerateArray());
        Assert.Equal("GET /KliveAPI/x", row.GetProperty("s").GetString());
        Assert.Equal(54, row.GetProperty("count").GetInt64());
        Assert.Equal(54, row.GetProperty("spark").GetProperty("count").EnumerateArray().Sum(v => v.GetDouble()));

        var sample = new RumSample { Route = "/KLIVEAPI/x", Method = "GET" };
        sample.PhaseMicros[(int)RumPhase.Total] = 40_000;
        tel.RecordRum(sample);
        tel.DrainForTest();
        var rum = tel.RumStore(TelemetryTier.M1);
        Assert.Equal(1, rum.Get(rum.OpenStart, "GET /KliveAPI/x")!.Count);
    }

    [Fact]
    public async Task RegisteredPaths_ReachTheEngineAndTheOneCreatedAfterARestart()
    {
        var api = new Omnipotent.Services.KliveAPI.KliveAPI();
        var options = new TelemetryOptions();
        var first = new ApiTelemetry(options) { NowMs = () => _now };
        await TelemetryRoutes.RegisterAsync(api, () => first, () => null, () => null, _ => null);
        // A route registered later, by another service, is known too.
        await api.CreateRoute("/KliveAPI/x", _ => Task.CompletedTask, HttpMethod.Get, Omnipotent.Profiles.Permissions.Perms.SignedIn);

        var restarted = new ApiTelemetry(options) { NowMs = () => _now };
        foreach (var tel in new[] { first, restarted })
        {
            tel.AdvanceClock(_now);
            tel.Fold(TraceHelpers.Make("/KLIVEAPI/x"));
            tel.Fold(TraceHelpers.Make("/kliveapi/TELEMETRY/health"));
            var open = tel.RequestStore(TelemetryTier.M1).Open;
            Assert.Contains("GET /KliveAPI/x", open.Keys);
            Assert.Contains("GET /KliveAPI/telemetry/health", open.Keys);
        }
        Assert.Null(options.RegisteredPath!("/KliveAPI/nothing"));
    }

    [Fact]
    public void TraceRouteIndex_IsReplacedInAnExistingStore()
    {
        var db = new TelemetryDb(_dbPath);
        db.Migrate();
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DROP INDEX ix_traces_route_nocase_ts; CREATE INDEX ix_traces_route_ts ON traces(route, ts);";
        cmd.ExecuteNonQuery();

        NewEngine(db).LoadHistory();

        cmd.CommandText = "SELECT group_concat(name) FROM sqlite_master WHERE type = 'index' AND name LIKE 'ix_traces_route%';";
        Assert.Equal("ix_traces_route_nocase_ts", cmd.ExecuteScalar());
        cmd.CommandText = "EXPLAIN QUERY PLAN SELECT id FROM traces WHERE ts >= 1 AND ts < 9 AND route = '/x' COLLATE NOCASE ORDER BY ts DESC;";
        using var plan = cmd.ExecuteReader();
        Assert.True(plan.Read());
        Assert.Contains("ix_traces_route_nocase_ts", plan.GetString(3));
    }

    // ── I0912: RUM binned by the beacon timestamp ──

    [Fact]
    public void Rum_LateSampleLandsInTheMinuteItWasMadeAndIsSavedAgain()
    {
        var db = new TelemetryDb(_dbPath);
        var tel = NewEngine(db);
        tel.LoadHistory();
        tel.Fold(TraceHelpers.Make("/j"));
        long madeAt = _now;
        long minute = TelemetryTiers.Align(madeAt, TelemetryTier.M1);

        _now += 61_000; // that minute has closed
        tel.Pump();

        var sample = new RumSample { Route = "/j", Method = "GET", TimestampUtcMs = madeAt };
        sample.PhaseMicros[(int)RumPhase.Total] = 40_000;
        tel.RecordRum(sample);
        tel.DrainForTest();

        var rumM1 = tel.RumStore(TelemetryTier.M1);
        Assert.NotEqual(minute, rumM1.OpenStart);
        Assert.Equal(1, rumM1.Get(minute, "GET /j")!.Count);
        Assert.Null(rumM1.Get(rumM1.OpenStart, "GET /j"));

        _now += 10_000;
        tel.Pump();
        var persisted = db.ReadBuckets(TelemetryDb.KindRum, TelemetryTier.M1, minute, minute + 1, "GET /j").ToList();
        Assert.Single(persisted);
        Assert.Equal(1, RumBucket.Deserialize(persisted[0].Payload).Count);
    }

    // ── I0915: bucket width bounds ──

    [Theory]
    [InlineData("9999999999999s")]
    [InlineData("31d")]
    [InlineData("15s")]
    [InlineData("99999999999999999w")]
    public void Query_RejectsBucketsNoTierCanWalk(string bucket)
    {
        var p = new NameValueCollection { ["range"] = "15m", ["bucket"] = bucket };
        Assert.False(TelemetryQuery.TryParse(p, TelemetryQueryKind.Runtime, _now, out _, out string? error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("10s", 10_000L)]
    [InlineData("1d", 86_400_000L)]
    [InlineData("30d", 2_592_000_000L)]
    public void Query_AcceptsTheWebsiteBuckets(string bucket, long ms)
    {
        var p = new NameValueCollection { ["range"] = "24h", ["bucket"] = bucket };
        Assert.True(TelemetryQuery.TryParse(p, TelemetryQueryKind.Overview, _now, out var q, out _));
        Assert.Equal(ms, q.BucketMs);
    }

    // ── I0916: non-numeric ts / xfer ──

    [Fact]
    public void Rum_NonNumericTimestampOrTransferIsIgnoredNotThrown()
    {
        using var doc = JsonDocument.Parse("""{"r":"/j","ts":null,"xfer":"123","tot":20}""");
        var sample = TelemetryRoutes.ParseRum(doc.RootElement, 5_000, r => r == "/j" ? "GET" : null);
        Assert.NotNull(sample);
        Assert.Equal(5_000, sample!.TimestampUtcMs);
        Assert.Equal(0, sample.TransferBytes);
    }

    // ── I0905 + I0913: shutdown through the writer queue ──

    [Fact]
    public void Stop_WritesTheFinalCheckpointThroughTheQueueAndLaterWritesDoNotThrow()
    {
        var db = new TelemetryDb(_dbPath);
        var tel = new ApiTelemetry(new TelemetryOptions(), db);
        tel.Start();
        tel.Record(TraceHelpers.Make("/stop"));
        Thread.Sleep(300);
        tel.Stop();

        long hour = TelemetryTiers.Align(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TelemetryTier.H1);
        var rows = db.ReadBuckets(TelemetryDb.KindRequests, TelemetryTier.H1, hour - 3_600_000, long.MaxValue, "GET /stop").ToList();
        Assert.NotEmpty(rows);

        // The queue is closed now; a late write runs inline instead of throwing.
        tel.FlushForTest();
    }

    [Fact]
    public async Task Stop_DuringTheHistoryLoadLeavesTheSavedPartialsAlone()
    {
        var db = new TelemetryDb(_dbPath);
        db.Migrate();
        long day = TelemetryTiers.Align(_now, TelemetryTier.D1);
        db.UpsertBuckets(new List<TelemetryDb.BucketRow>
        {
            new(TelemetryDb.KindRequests, TelemetryTier.D1, day, ApiTelemetry.GlobalSeries, new TelemetryBucket { Count = 500 }.Serialize()),
        });

        using var loading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        int calls = 0;
        var tel = new ApiTelemetry(new TelemetryOptions(), db) { Log = errors.Enqueue };
        // The first reading is Start's; the second is the engine thread entering the load.
        tel.NowMs = () =>
        {
            if (Interlocked.Increment(ref calls) == 2) { loading.Set(); release.Wait(5_000); }
            return _now;
        };
        tel.Start();
        Assert.True(loading.Wait(5_000));
        tel.Record(TraceHelpers.Make("/stop"));
        Task stopping = Task.Run(tel.Stop);
        await Task.Delay(300);
        release.Set();
        await stopping;

        var saved = db.ReadBuckets(TelemetryDb.KindRequests, TelemetryTier.D1, day, day + 1, ApiTelemetry.GlobalSeries).Single();
        Assert.Equal(500, TelemetryBucket.Deserialize(saved.Payload).Count);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task Stop_BackloggedOlderCheckpointCannotReplaceTheFinalOne()
    {
        var db = new TelemetryDb(_dbPath);
        long now = _now;
        var tel = new ApiTelemetry(new TelemetryOptions(), db) { NowMs = () => Interlocked.Read(ref now) };
        tel.Start();
        tel.Record(TraceHelpers.Make("/backlog"));
        await WaitUntil(() => tel.LiveTick != null && tel.Backlog == 0);

        await db.WriteLock.WaitAsync(); // the writer is now stuck, so the minute's checkpoint waits in the queue
        Task stopping;
        try
        {
            Interlocked.Add(ref now, 61_000);
            await Task.Delay(500);
            tel.Record(TraceHelpers.Make("/backlog"));
            await WaitUntil(() => tel.Backlog == 0);
            stopping = Task.Run(tel.Stop);
            await Task.Delay(500);
        }
        finally { db.WriteLock.Release(); }
        await stopping;

        long hour = TelemetryTiers.Align(_now, TelemetryTier.H1);
        var saved = db.ReadBuckets(TelemetryDb.KindRequests, TelemetryTier.H1, hour, hour + 1, "GET /backlog").Single();
        Assert.Equal(2, TelemetryBucket.Deserialize(saved.Payload).Count);
    }

    // ── I0917: the default trace list rests while nobody reads it ──

    [Fact]
    public async Task DefaultTraceList_StopsRefreshingWhenNobodyReadsIt()
    {
        var db = new TelemetryDb(_dbPath);
        db.Migrate();
        long now = _now;
        using var views = new TelemetryTraceViews(db, () => Interlocked.Read(ref now));
        var query = new TelemetryTraceViews.ListQuery("24h", null, null, null, null, null, null, "slowest", 150);
        await WaitUntil(() => views.TryGetList(query) != null);

        // Read a moment ago: kept warm by the worker alone.
        Interlocked.Add(ref now, 130_000);
        await Task.Delay(800);
        Assert.NotNull(views.TryGetList(query));

        // Idle for ten minutes: nothing rebuilt it, so the first read asks for a fresh one.
        Interlocked.Add(ref now, 600_000);
        await Task.Delay(800);
        Assert.Null(views.TryGetList(query));
        await WaitUntil(() => views.TryGetList(query) != null);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(25);
        Assert.True(condition());
    }
}
