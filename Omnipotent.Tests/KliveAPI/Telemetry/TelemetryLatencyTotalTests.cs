using System.Text.Json;
using Omnipotent.Services.KliveAPI.Telemetry;

namespace Omnipotent.Tests.KliveAPI.Telemetry;

/// <summary>
/// The table's sparklines and previous figures and the overview's top routes are built from a count
/// and one histogram. These compare them with the same figures taken from whole merged buckets.
/// </summary>
public sealed class TelemetryLatencyTotalTests : IDisposable
{
    private const long Now = 1_760_000_430_000, Day = 86_400_000;
    private const string Mixed = "GET /Mixed", MixedLower = "GET /mixed";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"telemetry-latency-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(_dbPath);
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); } catch { }
        }
    }

    /// <summary>70 days of daily rows: two casings of one route, two routes that tie, an empty bucket and more users than one bucket keeps.</summary>
    private ApiTelemetry NewEngine()
    {
        var rng = new Random(7);
        TelemetryBucket Bucket(int requests)
        {
            var b = new TelemetryBucket();
            for (int i = 0; i < requests; i++)
                b.Fold(TraceHelpers.Make("/x", handlerMs: Math.Exp(rng.NextDouble() * 6), status: rng.Next(20) == 0 ? 500 : 200,
                    origin: "origin" + rng.Next(20), user: "user" + rng.Next(60), span: "span" + rng.Next(30)));
            return b;
        }

        var rows = new List<TelemetryDb.BucketRow>();
        long today = TelemetryTiers.Align(Now, TelemetryTier.D1);
        for (int back = 0; back < 70; back++)
        {
            void Add(string series, TelemetryBucket b) =>
                rows.Add(new(TelemetryDb.KindRequests, TelemetryTier.D1, today - back * Day, series, b.Serialize()));
            Add(ApiTelemetry.GlobalSeries, Bucket(3));
            Add(ApiTelemetry.UnmatchedSeries, Bucket(1));
            if (back % 3 != 1) Add(Mixed, Bucket(12));
            if (back % 3 != 2) Add(MixedLower, Bucket(12));
            var tie = Bucket(2);
            Add("GET /tie-b", tie);
            Add("GET /tie-a", tie);
            if (back % 9 == 0) Add("GET /rare", Bucket(4));
            Add("GET /empty", new TelemetryBucket());
        }
        var db = new TelemetryDb(_dbPath);
        db.Migrate();
        db.UpsertBuckets(rows);

        var tel = new ApiTelemetry(new TelemetryOptions
        {
            RegisteredPath = path => path.Equals("/Mixed", StringComparison.OrdinalIgnoreCase) ? "/Mixed" : null,
        }, db) { NowMs = () => Now };
        tel.LoadHistory();
        return tel;
    }

    /// <summary>Whole buckets merged per route name, in the order the routes were first seen.</summary>
    private static Dictionary<string, TelemetryBucket> Whole(ApiTelemetry tel, long from, long to)
    {
        var result = new Dictionary<string, TelemetryBucket>();
        foreach (var (series, b) in tel.RequestStore(TelemetryTier.D1).MergeAllSeries(from, to, s => s != ApiTelemetry.GlobalSeries))
        {
            string name = series == MixedLower ? Mixed : series;
            if (!result.TryAdd(name, b)) result[name].Merge(b);
        }
        return result;
    }

    private static double Ms(double micros) => ApiTelemetry.Round3(micros / 1000);

    [Fact]
    public void RoutesTable_PreviousFiguresAndSparklinesMatchWholeBuckets()
    {
        var tel = NewEngine();
        var q = new TelemetryQuery { Kind = TelemetryQueryKind.Routes, RangeKey = "30d" };
        var w = tel.PlanWindow(q, Now, routeClass: true, hasS10: false);
        var sw = tel.PlanWindow(q, Now, routeClass: true, hasS10: false, targetPoints: 24);
        Assert.Equal((TelemetryTier.D1, TelemetryTier.D1), (w.Tier, sw.Tier));
        var totals = Whole(tel, w.From, w.To);
        var previous = Whole(tel, w.From - (w.To - w.From), w.From);
        var sparks = Enumerable.Range(0, sw.Points).Select(i => Whole(tel, sw.From + i * sw.BucketMs, sw.From + (i + 1) * sw.BucketMs)).ToArray();

        using var json = JsonDocument.Parse(tel.BuildQuery(q));
        var rows = json.RootElement.GetProperty("routes").EnumerateArray().ToList();
        Assert.Equal(totals.OrderByDescending(kv => kv.Value.Latency.Sum).Select(kv => kv.Key), rows.Select(r => r.GetProperty("s").GetString()));
        foreach (var row in rows)
        {
            string series = row.GetProperty("s").GetString()!;
            TelemetryBucket prev = previous[series];
            Assert.Equal(prev.Count, row.GetProperty("prevCount").GetInt64());
            Assert.Equal(prev.Count == 0 ? (double?)null : Ms(prev.Latency.Percentile(0.95)), NumberOrNull(row.GetProperty("prevP95")));
            var spark = row.GetProperty("spark");
            Assert.Equal(sparks.Select(s => s.TryGetValue(series, out var b) ? ApiTelemetry.Round3(b.Count) : 0),
                spark.GetProperty("count").EnumerateArray().Select(v => v.GetDouble()));
            Assert.Equal(sparks.Select(s => s.TryGetValue(series, out var b) && b.Count > 0 ? Ms(b.Latency.Percentile(0.95)) : (double?)null),
                spark.GetProperty("p95").EnumerateArray().Select(NumberOrNull));
        }
    }

    [Fact]
    public void Overview_TopRoutesMatchWholeBuckets()
    {
        var tel = NewEngine();
        var q = new TelemetryQuery { Kind = TelemetryQueryKind.Overview, RangeKey = "1y" };
        var w = tel.PlanWindow(q, Now, routeClass: false, hasS10: true);
        Assert.Equal(TelemetryTier.D1, w.Tier);
        var totals = Whole(tel, w.From, w.To);
        double all = totals.Values.Sum(b => (double)b.Latency.Sum);

        using var json = JsonDocument.Parse(tel.BuildQuery(q));
        Assert.Equal(
            totals.OrderByDescending(kv => kv.Value.Latency.Sum).Take(10).Select(kv => (kv.Key, kv.Value.Count, Ms(kv.Value.Latency.Sum),
                ApiTelemetry.Round3(kv.Value.Latency.Sum / all), Ms(kv.Value.Latency.Percentile(0.95)))),
            json.RootElement.GetProperty("topCost").EnumerateArray().Select(r => (r.GetProperty("s").GetString()!, r.GetProperty("count").GetInt64(),
                r.GetProperty("costMs").GetDouble(), r.GetProperty("share").GetDouble(), r.GetProperty("p95").GetDouble())));
    }

    /// <summary>Which users, origins and spans survive their caps depends on the order buckets are merged in.</summary>
    [Fact]
    public void RouteDetail_KeepsTheSameUsersOriginsAndSpans()
    {
        var tel = NewEngine();
        var q = new TelemetryQuery { Kind = TelemetryQueryKind.Route, Series = Mixed, RangeKey = "30d", BucketMs = 7 * Day };
        var w = tel.PlanWindow(q, Now, routeClass: true, hasS10: false);
        Assert.Equal((TelemetryTier.D1, 7 * Day), (w.Tier, w.BucketMs));

        // Per point: each casing on its own, then one after the other into a fresh bucket.
        var store = tel.RequestStore(TelemetryTier.D1);
        var total = new TelemetryBucket();
        for (int i = 0; i < w.Points; i++)
        {
            long from = w.From + i * w.BucketMs;
            var point = new TelemetryBucket();
            foreach (string casing in new[] { Mixed, MixedLower }) point.Merge(store.MergeRange(casing, from, from + w.BucketMs));
            total.Merge(point);
        }
        Assert.Equal(TelemetryBucket.MaxUsers, total.Users!.Count);

        using var json = JsonDocument.Parse(tel.BuildQuery(q));
        Assert.Equal(total.Count, json.RootElement.GetProperty("kpi").GetProperty("count").GetInt64());
        Assert.Equal(total.Users.OrderByDescending(kv => kv.Value).Take(10).Select(kv => (kv.Key, kv.Value)),
            json.RootElement.GetProperty("users").EnumerateArray().Select(u => (u.GetProperty("name").GetString()!, u.GetProperty("count").GetInt64())));
        Assert.Equal(total.Origins!.OrderByDescending(kv => kv.Value).Select(kv => (kv.Key, kv.Value)),
            json.RootElement.GetProperty("origins").EnumerateObject().Select(o => (o.Name, o.Value.GetInt64())));
        Assert.Equal(total.Spans!.OrderByDescending(kv => kv.Value.SumMicros).Select(kv => (kv.Key, kv.Value.Count)),
            json.RootElement.GetProperty("spans").EnumerateArray().Select(s => (s.GetProperty("name").GetString()!, s.GetProperty("count").GetInt64())));
    }

    private static double? NumberOrNull(JsonElement e) => e.ValueKind == JsonValueKind.Null ? null : e.GetDouble();
}
