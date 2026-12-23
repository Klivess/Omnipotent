using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Omnipotent.Services.OmniBlox.Assets;

namespace Omnipotent.Benchmarks;

/// <summary>
/// What a studio overview poll costs while the harvester works: one failed download recorded, then the library's counts.
/// The database is in the machine's file cache, so the server's cold reads are not shown.
/// </summary>
public sealed class AssetLibraryCountsBenchmark : IBenchmark
{
    private const int Labeled = 38_000, Rejected = 22_000, Previewed = 7_300, Failed = 1_400;
    private readonly List<long> rejected = new();
    private AssetLibrary library = null!;
    private LibraryStats stats = null!;

    public string Name => "requests/omniblox/library-counts";
    public string DataSize => $"{Labeled + Rejected + Previewed + Failed:N0} models with random ids, {Previewed:N0} previewed, 36 downloadable";
    public int WarmIterations => 100;

    public Task SetupAsync(string workDirectory)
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

    public Task RunAsync(int iteration)
    {
        library.MarkFailed(rejected[iteration], "download timed out");
        stats = library.Stats();
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
    {
        ByStatus = stats.ByStatus.OrderBy(s => s.Key, StringComparer.Ordinal), stats.Total, stats.Placeable, stats.TopCategories, stats.Downloadable, stats.NewestUtc, stats.Counting,
    }))));

    public Task CleanupAsync()
    {
        library.Dispose();
        return Task.CompletedTask;
    }
}
