using System.Text;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Benchmarks;

/// <summary>One artifact looked up among the records retention has reduced to their descriptions.</summary>
public sealed class StewardArtifactDegradedLookupBenchmark : IBenchmark
{
    private const int Records = 20_000;
    private StewardArtifactStore store = null!;

    public string Name => "demiurge/artifacts/degraded-lookup";
    public string DataSize => "20,000 degraded records";
    public int WarmIterations => 30;

    private static string ID(int i) => Harness.Digest(BitConverter.GetBytes(i)).ToLowerInvariant().PadRight(32, '0');

    public Task SetupAsync(string workDirectory)
    {
        var lines = new StringBuilder();
        for (int i = 0; i < Records; i++)
            lines.Append(JsonConvert.SerializeObject(new StewardArtifactStore.ArtifactRecord
            {
                ArtifactID = ID(i), StewardID = "bench", ContentType = "image/jpeg", Description = $"screenshot {i} " + new string('d', 150),
                CapturedAt = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i), Degraded = true,
                State = StewardArtifactStore.ArtifactLifecycleState.Degraded, SizeBytes = 100_000, Sha256 = ID(i) + ID(i),
            })).Append('\n');
        File.WriteAllText(Path.Combine(workDirectory, "bench.degraded.jsonl"), lines.ToString());
        store = new StewardArtifactStore(_ => { }, workDirectory);
        return Task.CompletedTask;
    }

    public Task RunAsync(int iteration)
    {
        store.GetRecord("bench", ID(iteration * 601 % Records));
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(
        string.Concat(Enumerable.Range(0, 20).Select(i => JsonConvert.SerializeObject(store.GetRecord("bench", ID(i * 997))))))));

    public Task CleanupAsync() => Task.CompletedTask;
}
