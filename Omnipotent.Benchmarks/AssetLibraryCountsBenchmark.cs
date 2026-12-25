using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Omnipotent.Services.OmniBlox.Assets;

namespace Omnipotent.Benchmarks;

/// <summary>
/// What a studio overview poll costs while the harvester works: one failed download recorded, then the library's counts.
/// The database is in the machine's file cache, so the server's cold reads are not shown.
/// </summary>
public class AssetLibraryCountsBenchmark : IBenchmark
{
    private const int Labeled = 38_000, Rejected = 22_000, Previewed = 7_300, Failed = 1_400;
    protected readonly List<long> rejected = new();
    protected AssetLibrary library = null!;
    private LibraryStats stats = null!;

    public virtual string Name => "requests/omniblox/library-counts";
    public string DataSize => $"{Labeled + Rejected + Previewed + Failed:N0} models with random ids, {Previewed:N0} previewed, 36 downloadable";
    public int WarmIterations => 100;

    public virtual Task SetupAsync(string workDirectory)
    {
        string directory = Path.Combine(workDirectory, "assets");
        using (var empty = new AssetLibrary(directory)) empty.Open();
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(directory, "library.db")};Pooling=False"))
        {
            conn.Open();
            Fill(conn);
        }
        library = new AssetLibrary(directory);
        library.Open();
        return Task.CompletedTask;
    }

    private void Fill(SqliteConnection conn)
    {
        var random = new Random(7);
        var ids = new HashSet<long>();
        string json = "{\"Colors\":\"" + new string('c', 1_500) + "\"}";
        var found = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"INSERT INTO assets (asset_id, name, description, status, attempts, placeable, triangles, script_count, measurements, category, discovered_utc, analyzed_utc)
VALUES ($id, $name, $desc, $status, $attempts, $placeable, $tri, $scripts, $m, $cat, $disc, $an)";
        var p = new[] { "$id", "$name", "$desc", "$status", "$attempts", "$placeable", "$tri", "$scripts", "$m", "$cat", "$disc", "$an" }
            .ToDictionary(name => name, name => cmd.Parameters.AddWithValue(name, DBNull.Value));
        int row = 0;
        void Add(int count, string status)
        {
            for (int i = 0; i < count; i++, row++)
            {
                long id;
                do id = random.NextInt64(1_000_000, 100_000_000_000); while (!ids.Add(id));
                if (status == "rejected") rejected.Add(id);
                bool analyzed = status != "previewed";
                p["$id"].Value = id;
                p["$name"].Value = "Model " + row;
                p["$desc"].Value = "A free model from the Creator Store, " + new string('y', 160);
                p["$status"].Value = status;
                p["$attempts"].Value = 0;
                p["$placeable"].Value = status == "labeled" ? 1 : 0;
                p["$tri"].Value = !analyzed && i >= 36 && i % 2 == 0 ? 150_000 : 4_000;
                p["$scripts"].Value = !analyzed && i >= 36 && i % 2 == 1 ? 14 : 0;
                p["$m"].Value = analyzed ? json : DBNull.Value;
                // Different sizes, so the order of the top categories is never a tie.
                p["$cat"].Value = status == "labeled" ? "category " + (int)Math.Sqrt(i % 400) : "";
                p["$disc"].Value = found.AddMinutes(row).ToString("o");
                p["$an"].Value = analyzed ? found.AddMinutes(row + 5).ToString("o") : DBNull.Value;
                cmd.ExecuteNonQuery();
            }
        }
        Add(Labeled, "labeled");
        Add(Rejected, "rejected");
        Add(Failed, "failed");
        Add(Previewed, "previewed");
        tx.Commit();
    }

    public virtual Task RunAsync(int iteration)
    {
        library.MarkFailed(rejected[iteration], "download timed out");
        stats = library.CurrentStats();
        return Task.CompletedTask;
    }

    public virtual Task<string> OutputDigestAsync() => Task.FromResult(Digest(stats));

    protected static string Digest(LibraryStats stats) => Harness.Digest(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
    {
        ByStatus = stats.ByStatus.OrderBy(s => s.Key, StringComparer.Ordinal), stats.Total, stats.Placeable, stats.TopCategories, stats.Downloadable, stats.NewestUtc, stats.Counting,
    })));

    public virtual Task CleanupAsync()
    {
        library.Dispose();
        return Task.CompletedTask;
    }
}

/// <summary>
/// How long one write waits while the counts are being made: a second thread asks for them without a pause, and every
/// write puts them out of date, so it is nearly always counting. Each time includes a fixed pause of 2 ms before the
/// write: without it the next write takes the lock back before a count that waits for it can begin, and the wait is hidden.
/// </summary>
public sealed class AssetLibraryWriteDuringCountsBenchmark : AssetLibraryCountsBenchmark
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(2);
    private volatile bool stop;
    private Task reader = Task.CompletedTask;

    public override string Name => "requests/omniblox/write-during-counts";

    public override async Task SetupAsync(string workDirectory)
    {
        await base.SetupAsync(workDirectory);
        library.CurrentStats();
        reader = Task.Factory.StartNew(() => { while (!stop) library.CurrentStats(); }, TaskCreationOptions.LongRunning);
    }

    public override Task RunAsync(int iteration)
    {
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < Pause) Thread.SpinWait(50);
        library.MarkFailed(rejected[iteration], "download timed out");
        return Task.CompletedTask;
    }

    /// <summary>The counts once every write is in and the reader has stopped; an error of the reader's shows here.</summary>
    public override async Task<string> OutputDigestAsync()
    {
        stop = true;
        await reader;
        return Digest(library.CurrentStats());
    }

    public override async Task CleanupAsync()
    {
        stop = true;
        await Task.WhenAny(reader);
        await base.CleanupAsync();
    }
}
