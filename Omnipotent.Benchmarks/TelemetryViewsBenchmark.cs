using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.KliveAPI.Telemetry;

namespace Omnipotent.Benchmarks;

/// <summary>Every API statistics view rebuilt once, as the engine does through the day. Compression of each view is included.</summary>
public sealed class TelemetryViewsBenchmark : IBenchmark
{
    private const int Routes = 470, MixedCaseEvery = 39, Days = 365;
    private const long Now = 1_760_000_430_000, Minute = 60_000, Hour = 60 * Minute, Day = 24 * Hour;
    private readonly Random random = new(42);
    private readonly List<string> failures = [];
    private readonly List<TelemetryDb.BucketRow> rows = [];
    private ApiTelemetry engine = null!;

    public string Name => "api/telemetry/rebuild-all-views";
    public string DataSize => $"{Routes} routes: {Days} days of daily rows, 8 of hourly, 1 of minutes; 400 days of hourly totals";
    public int WarmIterations => 10;

    public Task SetupAsync(string workDirectory)
    {
        var registered = Enumerable.Range(0, Routes).Select(RoutePath).ToDictionary(path => path, StringComparer.OrdinalIgnoreCase);

        Seed(TelemetryTier.D1, Day, Days, r => 0.1 + 8.0 / (r + 1));
        Seed(TelemetryTier.H1, Hour, 8 * 24, r => 1 / (1 + 0.2 * r));
        Seed(TelemetryTier.M1, Minute, 24 * 60, r => 0.3 / (r + 1));
        for (int hour = 8 * 24 + 1; hour <= 400 * 24; hour++) Add(TelemetryTier.H1, hour * Hour, ApiTelemetry.GlobalSeries, 20);

        var db = new TelemetryDb(Path.Combine(workDirectory, "telemetry.db"));
        db.Migrate();
        db.UpsertBuckets(rows);
        rows.Clear();

        engine = new ApiTelemetry(new TelemetryOptions { RegisteredPath = path => registered.GetValueOrDefault(path) }, db)
        {
            NowMs = () => Now,
            Log = failures.Add,
        };
        engine.LoadHistory();
        return Task.CompletedTask;
    }

    /// <summary>Rows for the window that is still open and <paramref name="windows"/> before it; a route is present as often as its rank says.</summary>
    private void Seed(TelemetryTier tier, long width, int windows, Func<int, double> presence)
    {
        for (int back = 0; back <= windows; back++)
        {
            Add(tier, back * width, ApiTelemetry.GlobalSeries, 40);
            if (back % 5 == 0) Add(tier, back * width, ApiTelemetry.UnmatchedSeries, 3);
            for (int r = 0; r < Routes; r++)
            {
                if (random.NextDouble() >= presence(r)) continue;
                string route = RoutePath(r);
                bool otherCasing = r % MixedCaseEvery == 0 && random.Next(2) == 0;
                Add(tier, back * width, "GET " + (otherCasing ? route.ToLowerInvariant() : route), 1 + random.Next(8));
            }
        }
    }

    private void Add(TelemetryTier tier, long backMs, string series, int requests)
        => rows.Add(new(TelemetryDb.KindRequests, tier, TelemetryTiers.Align(Now - backMs, tier), series, Bucket(requests).Serialize()));

    private TelemetryBucket Bucket(int requests)
    {
        var bucket = new TelemetryBucket
        {
            Count = requests,
            BytesOut = requests * 900L,
            BytesOutRaw = requests * 2_700L,
            EncBrotli = requests,
            InFlightSum = requests,
            InFlightMax = 1,
            Origins = new(StringComparer.Ordinal),
            Users = new(StringComparer.Ordinal),
            Spans = new(StringComparer.Ordinal),
        };
        bucket.Status[0] = requests - 1;
        bucket.Status[random.Next(TelemetryBucket.StatusSlots)]++;
        bucket.CacheHit = random.Next(requests + 1);
        bucket.CacheMiss = requests - bucket.CacheHit;
        for (int i = 0; i < requests; i++)
        {
            long handler = (long)(1000 * Math.Exp(random.NextDouble() * 6));
            bucket.Latency.Add(handler + 300);
            for (int s = 0; s < bucket.Stages.Length; s++)
                bucket.Stages[s].Add(s == (int)TelemetryStage.Handler ? handler : random.Next(60));
            bucket.Size.Add(random.Next(200, 200_000));
            Count(bucket.Origins, "origin" + random.Next(4));
            if (bucket.Users.Count < TelemetryBucket.MaxUsers) Count(bucket.Users, "user" + random.Next(48)); // more than one bucket keeps
        }
        bucket.Spans["span" + random.Next(20)] = new() { Count = 1, SumMicros = random.Next(1, 5_000), MaxMicros = 5_000 };
        return bucket;
    }

    private static string RoutePath(int route) => $"/Service{route % 20}/route{route}";

    private static void Count(Dictionary<string, long> counts, string name) => counts[name] = counts.GetValueOrDefault(name) + 1;

    public Task RunAsync(int iteration)
    {
        engine.RebuildAllViewsForTest();
        return Task.CompletedTask;
    }

    /// <summary>Every view byte for byte, but for the build times and database size that the health view reports.</summary>
    public Task<string> OutputDigestAsync()
    {
        if (failures.Count > 0) throw new InvalidOperationException(failures[0]);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        string[] keys = engine.ViewKeys.Order(StringComparer.Ordinal).ToArray();
        long bytes = 0;
        foreach (string key in keys)
        {
            byte[] json = engine.TryGetView(key)!.RawBody;
            if (key == "health")
            {
                JsonObject health = JsonNode.Parse(json)!.AsObject();
                health.Remove("buildMs");
                health.Remove("dbBytes");
                json = Encoding.UTF8.GetBytes(health.ToJsonString());
            }
            hash.AppendData(Encoding.UTF8.GetBytes(key));
            hash.AppendData(json);
            bytes += json.Length;
        }
        return Task.FromResult($"{keys.Length} views, {bytes} bytes, {Convert.ToHexString(hash.GetHashAndReset())[..16]}");
    }

    public Task CleanupAsync()
    {
        SqliteConnection.ClearAllPools();
        return Task.CompletedTask;
    }
}
