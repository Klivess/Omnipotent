using Microsoft.Data.Sqlite;
using Omnipotent.Services.KliveAPI.Telemetry;

namespace Omnipotent.Tests.KliveAPI.Telemetry;

public sealed class TelemetryDbUpsertTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"telemetry-upsert-{Guid.NewGuid():N}.db");
    private readonly TelemetryDb _db;

    public TelemetryDbUpsertTests()
    {
        _db = new TelemetryDb(_dbPath);
        _db.Migrate();
    }

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(_dbPath);
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); } catch { }
        }
    }

    private static TelemetryDb.BucketRow Row(string series, params byte[] payload) =>
        new(TelemetryDb.KindRequests, TelemetryTier.H1, 3_600_000, series, payload);

    private static string[] Stored(TelemetryDb db) =>
        db.ReadBuckets(TelemetryDb.KindRequests, TelemetryTier.H1, 0, long.MaxValue)
            .Select(r => $"{r.Ts} {r.Series} {Convert.ToHexString(r.Payload)}").Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void ChangedNewAndRepeatedRows_AreReadBackAtOnceAndAfterReopening()
    {
        _db.UpsertBuckets(new[] { Row("*", 1), Row("GET /a", 1), Row("GET /b", 1) });
        // Unchanged, changed, back to an older value, and new; the last of two rows for one key wins.
        _db.UpsertBuckets(new[] { Row("*", 1), Row("GET /a", 2), Row("GET /b", 2), Row("GET /b", 1), Row("GET /A", 3) });

        string[] expected = { "3600000 * 01", "3600000 GET /A 03", "3600000 GET /a 02", "3600000 GET /b 01" };
        Assert.Equal(expected, Stored(_db));
        // The reads that go through the series index find the current payload too.
        Assert.Equal(new byte[] { 2 }, Assert.Single(_db.ReadBuckets(TelemetryDb.KindRequests, TelemetryTier.H1, 0, long.MaxValue, "GET /a")).Payload);
        Assert.Equal(new byte[] { 1 }, Assert.Single(_db.ReadPseudoSeriesBuckets(TelemetryDb.KindRequests, TelemetryTier.H1, 0, long.MaxValue)).Payload);

        TestSqlitePools.ClearUnder(_dbPath);
        Assert.Equal(expected, Stored(new TelemetryDb(_dbPath)));
        using var conn = _db.Open();
        using var check = conn.CreateCommand();
        check.CommandText = "PRAGMA integrity_check;";
        Assert.Equal("ok", check.ExecuteScalar());
    }

    [Fact]
    public void UnchangedRows_WriteNothing()
    {
        var rows = Enumerable.Range(0, 50).Select(i => Row("GET /r" + i, (byte)i)).ToArray();
        using SqliteConnection held = _db.Open(); // keeps the write-ahead log from being folded in on a close
        _db.UpsertBuckets(rows);
        long before = new FileInfo(_dbPath + "-wal").Length;
        _db.UpsertBuckets(rows);
        Assert.Equal(before, new FileInfo(_dbPath + "-wal").Length);

        rows[7] = Row("GET /r7", 200);
        _db.UpsertBuckets(rows);
        Assert.True(new FileInfo(_dbPath + "-wal").Length > before);
        Assert.Contains("3600000 GET /r7 C8", Stored(_db));
    }

    [Fact]
    public void AFailedRow_LeavesTheWholeBatchOut()
    {
        _db.UpsertBuckets(new[] { Row("GET /a", 1) });
        Assert.ThrowsAny<Exception>(() => _db.UpsertBuckets(new[] { Row("GET /a", 2), Row("GET /b", null!) }));
        Assert.Equal(new[] { "3600000 GET /a 01" }, Stored(_db));
    }
}
