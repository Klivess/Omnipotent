using System.Text;
using Newtonsoft.Json;
using Omnipotent.Services.KliveAgent;

namespace Omnipotent.Benchmarks;

/// <summary>KliveAgent's 6-minute refresh of its code index when no file changed, on this repository's source.</summary>
public sealed class CodebaseIndexRefreshBenchmark : IBenchmark
{
    private readonly CancellationTokenSource stop = new();
    private KliveAgentCodebaseIndex index = null!;
    private string cache = "";

    public string Name => "data/kliveagent/code-index-refresh-unchanged";
    public string DataSize => "every .cs file of this repository";
    public int WarmIterations => 10;

    public async Task SetupAsync(string workDirectory)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "Omnipotent.sln"))) root = root.Parent;
        string source = Environment.GetEnvironmentVariable("OMNIPOTENT_SOURCE") ?? root?.FullName
            ?? throw new InvalidOperationException("Run from inside the repository or set OMNIPOTENT_SOURCE.");
        cache = Path.Combine(workDirectory, "codebase_index.json");
        index = new KliveAgentCodebaseIndex(source, workDirectory);
        await index.InitializeAsync(stop.Token);
    }

    public Task RunAsync(int iteration) => index.RefreshAsync(stop.Token);

    public async Task<string> OutputDigestAsync()
    {
        // Files are parsed in parallel, so their order in the cache is not fixed.
        var files = JsonConvert.DeserializeObject<SortedDictionary<string, object>>(await File.ReadAllTextAsync(cache))!;
        return Harness.Digest(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(files)));
    }

    public Task CleanupAsync()
    {
        stop.Cancel();
        return Task.CompletedTask;
    }
}
