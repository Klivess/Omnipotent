using System.Text;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Benchmarks;

/// <summary>A Steward volume of 5,000 files in 200 folders, already reconciled, so each call meets the
/// usual case of nothing changed outside.</summary>
public abstract class StewardFileBenchmark : IBenchmark
{
    protected const string StewardID = "bench";
    protected static readonly StewardFileActor Actor = new(StewardFileActorType.Agent, "agent-1", "Agent");
    protected StewardFileStore Store = null!;

    public abstract string Name { get; }
    public virtual string DataSize => "5,000 files in 200 folders";
    public virtual int WarmIterations => 30;

    public virtual Task SetupAsync(string workDirectory)
    {
        Store = new StewardFileStore(new StewardFileStoreOptions
        {
            VolumesRoot = Path.Combine(workDirectory, "volumes"),
            MetadataRoot = Path.Combine(workDirectory, "metadata"),
            MaxFileBytes = 1024 * 1024,
            MaxChunkBytes = 1024 * 1024,
            MinimumFreeDiskBytes = 0,
            UploadTimeToLive = TimeSpan.FromHours(24),
        });
        Store.EnsureStewardScaffold(StewardID);
        for (int folder = 0; folder < 200; folder++)
        {
            string directory = Path.Combine(workDirectory, "volumes", StewardID, "work", $"d{folder / 20:00}", $"s{folder:000}");
            Directory.CreateDirectory(directory);
            for (int file = 0; file < 25; file++)
                File.WriteAllText(Path.Combine(directory, $"file-{file:00}.txt"), new string('x', folder + file));
        }
        Store.Reconcile(StewardID);
        return Task.CompletedTask;
    }

    public abstract Task RunAsync(int iteration);

    public Task<string> OutputDigestAsync()
    {
        // Ids and times differ from run to run; everything else must not.
        var rows = new StringBuilder();
        for (int offset = 0; ;)
        {
            var page = Store.List(StewardID, new StewardFileListRequest { Recursive = true, Limit = 500, Offset = offset });
            foreach (var e in page.Entries)
                rows.Append(JsonConvert.SerializeObject(new { e.Path, e.Kind, e.Size, e.MimeType, e.Sha256, e.Origin, e.CreatedBy, e.ModifiedBy })).Append('\n');
            offset += page.Entries.Count;
            if (page.Entries.Count == 0 || offset >= page.Total) break;
        }
        return Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(rows.ToString())));
    }

    public Task CleanupAsync()
    {
        // The store pools its connections, which would keep the database file from being deleted.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        return Task.CompletedTask;
    }
}

public sealed class StewardFileListBenchmark : StewardFileBenchmark
{
    public override string Name => "demiurge/files/list";
    public override Task RunAsync(int iteration)
    {
        Store.List(StewardID, new StewardFileListRequest { Directory = "work", Recursive = true, Limit = 100 });
        return Task.CompletedTask;
    }
}

public sealed class StewardFileWriteBenchmark : StewardFileBenchmark
{
    public override string Name => "demiurge/files/agent-write";
    public override Task RunAsync(int iteration)
        => Store.WriteTextAsync(StewardID, "work/d00/s000/report.md", $"report {iteration:000}", Actor);
}

/// <summary>Several agents and the website asking about one Steward's files at once.</summary>
public sealed class StewardFileConcurrentStatBenchmark : StewardFileBenchmark
{
    public override string Name => "demiurge/files/stat-burst-8";
    public override string DataSize => "8 concurrent stats over 5,000 files in 200 folders";
    public override int WarmIterations => 15;
    public override Task RunAsync(int iteration) => Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Factory.StartNew(
        () => Store.Stat(StewardID, $"work/d00/s00{i}/file-00.txt"), TaskCreationOptions.LongRunning)));
}
