using System.Text;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Benchmarks;

/// <summary>All observables of one Steward, as the overview refresh reads them every ten seconds.</summary>
public sealed class ObservableListBenchmark : IBenchmark
{
    private static readonly DateTime At = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private StewardObservableStore store = null!;
    private List<StewardObservable> list = null!;

    public string Name => "data/demiurge/observables-list";
    public string DataSize => "12 observables with 500 samples each, file unchanged between reads";
    public int WarmIterations => 50;

    public async Task SetupAsync(string workDirectory)
    {
        OmniPaths.GlobalPaths.DemiurgeDirectory = workDirectory;
        store = new StewardObservableStore(_ => { });
        var all = Enumerable.Range(0, 12).Select(o => new StewardObservable
        {
            ObservableID = o.ToString("x32"), StewardID = "bench", Name = "observable " + o, NumericValue = 499,
            CreatedBy = "commander", UpdatedBy = "commander", CreatedAt = At, UpdatedAt = At, ObservedAt = At,
            History = Enumerable.Range(0, 500).Select(i => new ObservableSample
            {
                Timestamp = At.AddMinutes(i - 500), NumericValue = i, UpdatedBy = "commander",
            }).ToList(),
        }).ToList();
        string path = Path.Combine(workDirectory, "Observables", "bench.observables.json");
        await File.WriteAllTextAsync(path, JsonConvert.SerializeObject(all, Formatting.Indented));
        File.SetLastWriteTimeUtc(path, At);
    }

    public Task RunAsync(int iteration)
    {
        list = store.List("bench");
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync() =>
        Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(list))));
    public Task CleanupAsync() => Task.CompletedTask;
}
