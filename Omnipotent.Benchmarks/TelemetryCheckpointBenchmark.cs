using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.KliveAPI.Telemetry;

namespace Omnipotent.Benchmarks;

/// <summary>The API statistics' once-a-minute save of the open hour and day, most of whose rows did not change in that minute.</summary>
public sealed class TelemetryCheckpointBenchmark : IBenchmark
{
    private const int Series = 300, HourRows = 100, Changed = 30, LogRounds = 10;
    private const long Hour = 3_600_000, Day = 24 * Hour, OpenDay = 20_370 * Day, OpenHour = OpenDay + 12 * Hour;
    private readonly Random random = new(42);
    private readonly List<TelemetryDb.BucketRow[]> checkpoints = [];
    private string path = "";
    private TelemetryDb db = null!;

    public string Name => "api/telemetry/minute-checkpoint";
    public string DataSize => $"{Series} rows, {Series - Changed} unchanged, over 7 days of hourly and 30 of daily rows for {Series} routes";
    public int WarmIterations => 60;

    public Task SetupAsync(string workDirectory)
    {
        path = Path.Combine(workDirectory, "telemetry.db");
        db = new TelemetryDb(path);
        db.Migrate();

        var history = new List<TelemetryDb.BucketRow>();
        for (int s = 0; s < Series; s++)
        {
            for (int back = 1; back <= 7 * 24; back++) history.Add(Row(TelemetryTier.H1, OpenHour - back * Hour, s));
            for (int back = 1; back <= 30; back++) history.Add(Row(TelemetryTier.D1, OpenDay - back * Day, s));
        }
        db.UpsertBuckets(history);

        TelemetryDb.BucketRow[] open = Enumerable.Range(0, Series)
            .Select(s => s < HourRows ? Row(TelemetryTier.H1, OpenHour, s) : Row(TelemetryTier.D1, OpenDay, s)).ToArray();
        db.UpsertBuckets(open);
        for (int i = 0; i < 1 + WarmIterations + LogRounds; i++)
        {
            for (int c = 0; c < Changed; c++)
            {
                int s = (i + c * Series / Changed) % Series;
                open[s] = open[s] with { Payload = Payload() };
            }
            checkpoints.Add([.. open]);
        }
        return Task.CompletedTask;
    }

    private TelemetryDb.BucketRow Row(TelemetryTier tier, long ts, int series)
        => new(TelemetryDb.KindRequests, tier, ts, $"GET /Service{series % 20}/route{series}", Payload());

    private byte[] Payload()
    {
        var bucket = new TelemetryBucket { Count = random.Next(1, 20) };
        for (int i = 0; i < bucket.Count; i++)
        {
            bucket.Latency.Add(random.Next(300, 400_000));
            foreach (LogHistogram stage in bucket.Stages) stage.Add(random.Next(400));
            bucket.Size.Add(random.Next(200, 200_000));
        }
        return bucket.Serialize();
    }

    public Task RunAsync(int iteration)
    {
        db.UpsertBuckets(checkpoints[iteration]);
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync()
    {
        // The same checkpoints again with a reader open, so the log only grows and its length is what they wrote.
        using (var reader = db.Open())
        {
            Execute(reader, "PRAGMA wal_checkpoint(TRUNCATE);");
            Execute(reader, "BEGIN; SELECT COUNT(*) FROM meta;");
            long before = new FileInfo(path + "-wal").Length;
            for (int i = 0; i < LogRounds; i++) db.UpsertBuckets(checkpoints[1 + WarmIterations + i]);
            long written = new FileInfo(path + "-wal").Length - before;
            Execute(reader, "COMMIT;");
            Console.Error.WriteLine($"{Name}: {written / LogRounds:N0} bytes added to the write-ahead log per checkpoint");
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int rows = 0;
        foreach (TelemetryTier tier in new[] { TelemetryTier.H1, TelemetryTier.D1 })
        {
            foreach (var (ts, series, payload) in db.ReadBuckets(TelemetryDb.KindRequests, tier, 0, long.MaxValue)
                .OrderBy(r => r.Ts).ThenBy(r => r.Series, StringComparer.Ordinal))
            {
                hash.AppendData(Encoding.UTF8.GetBytes($"{tier} {ts} {series} "));
                hash.AppendData(payload);
                rows++;
            }
        }
        return Task.FromResult($"{rows} rows, {Convert.ToHexString(hash.GetHashAndReset())[..16]}");
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteScalar();
    }

    public Task CleanupAsync()
    {
        SqliteConnection.ClearAllPools();
        return Task.CompletedTask;
    }
}
