using System.Text.Json;
using Omnipotent.Benchmarks;

// dotnet run -c Release --project Omnipotent.Benchmarks -- --filter files --runs 3 --label before --out results.json
string Option(string name, string fallback)
{
    int index = Array.IndexOf(args, "--" + name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : fallback;
}

string filter = Option("filter", "");
int runs = int.Parse(Option("runs", "3"));
string label = Option("label", "unlabelled");
string output = Option("out", "");
string root = Path.Combine(Path.GetFullPath(Option("work", Path.GetTempPath())), "omnipotent-bench");
Directory.CreateDirectory(root);

double busy = await Harness.MachineBusyPercentAsync();
Console.WriteLine($"label {label} | machine {busy:F0}% busy before the run | .NET {Environment.Version}");
if (busy > 20) Console.WriteLine("WARNING: the machine is busy; do not use these figures as evidence.");

var results = new List<BenchmarkResult>();
foreach (Func<IBenchmark> create in Registry.All)
{
    string name = create().Name;
    if (!name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
    BenchmarkResult result = await Harness.MeasureAsync(create, runs, root);
    results.Add(result);
    Console.WriteLine($"{result.Name,-46} cold {result.MedianColdMs,10:F3} ms  p50 {result.MedianP50Ms,10:F3}  p95 {result.MedianP95Ms,10:F3}"
        + $"  spread {result.P50SpreadPct,4:F0}%  alloc {result.Runs[0].AllocatedBytesPerCall / 1024.0,10:F1} KB"
        + $"{(result.DigestStable ? "" : "  OUTPUT DIFFERS BETWEEN RUNS")}  [{result.DataSize}]");
}

if (output.Length > 0)
{
    double busyAfter = await Harness.MachineBusyPercentAsync();
    await File.WriteAllTextAsync(output, JsonSerializer.Serialize(new
    {
        label, takenUtc = DateTime.UtcNow, machineBusyBeforePct = busy, machineBusyAfterPct = busyAfter,
        runtime = Environment.Version.ToString(), processors = Environment.ProcessorCount, results,
    }, Harness.Json));
    Console.WriteLine("saved " + Path.GetFullPath(output));
}
