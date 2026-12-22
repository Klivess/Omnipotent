using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Omnipotent.Benchmarks;

/// <summary>One operation to time. Setup is never timed. Cold is the first call after Setup;
/// warm calls follow it on the same instance.</summary>
public interface IBenchmark
{
    /// <summary>Stable name; before and after are joined on it.</summary>
    string Name { get; }
    /// <summary>The data volume it runs on, in words.</summary>
    string DataSize { get; }
    int WarmIterations { get; }
    Task SetupAsync(string workDirectory);
    Task RunAsync(int iteration);
    /// <summary>A digest of what the operation produced. Two versions of the code must agree on it.</summary>
    Task<string> OutputDigestAsync();
    Task CleanupAsync();
}

public sealed record RunResult(
    int Run, double ColdMs, double P50Ms, double P95Ms, double P99Ms, double MaxMs,
    int Samples, long AllocatedBytesPerCall, double CpuMsPerCall, string OutputDigest);

public sealed record BenchmarkResult(
    string Name, string DataSize, IReadOnlyList<RunResult> Runs,
    double MedianColdMs, double MedianP50Ms, double MedianP95Ms, double P50SpreadPct, bool DigestStable);

public static class Harness
{
    public static async Task<BenchmarkResult> MeasureAsync(Func<IBenchmark> create, int runs, string root)
    {
        var results = new List<RunResult>();
        string name = "", size = "";
        for (int run = 0; run < runs; run++)
        {
            IBenchmark benchmark = create();
            name = benchmark.Name;
            size = benchmark.DataSize;
            string directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                await benchmark.SetupAsync(directory);

                long start = Stopwatch.GetTimestamp();
                await benchmark.RunAsync(0);
                double cold = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

                var samples = new double[benchmark.WarmIterations];
                using var process = Process.GetCurrentProcess();
                TimeSpan cpuBefore = process.TotalProcessorTime;
                long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
                for (int i = 0; i < samples.Length; i++)
                {
                    start = Stopwatch.GetTimestamp();
                    await benchmark.RunAsync(i + 1);
                    samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                }
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
                process.Refresh();
                double cpu = (process.TotalProcessorTime - cpuBefore).TotalMilliseconds;
                Array.Sort(samples);
                results.Add(new RunResult(run + 1, cold, Percentile(samples, 0.50), Percentile(samples, 0.95),
                    Percentile(samples, 0.99), samples[^1], samples.Length, allocated / samples.Length,
                    cpu / samples.Length, await benchmark.OutputDigestAsync()));
            }
            finally
            {
                await benchmark.CleanupAsync();
                try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
            }
        }

        double[] p50 = results.Select(r => r.P50Ms).Order().ToArray();
        double median = Percentile(p50, 0.5);
        return new BenchmarkResult(name, size, results,
            Percentile(results.Select(r => r.ColdMs).Order().ToArray(), 0.5), median,
            Percentile(results.Select(r => r.P95Ms).Order().ToArray(), 0.5),
            median > 0 ? (p50[^1] - p50[0]) / median * 100 : 0,
            results.Select(r => r.OutputDigest).Distinct().Count() == 1);
    }

    /// <summary>Nearest-rank percentile of an ascending array.</summary>
    public static double Percentile(double[] ascending, double p)
        => ascending[Math.Clamp((int)Math.Ceiling(p * ascending.Length) - 1, 0, ascending.Length - 1)];

    public static string Digest(byte[] bytes)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes))[..16];

    /// <summary>Share of all cores busy over one second: a run on a loaded machine is not evidence.</summary>
    public static async Task<double> MachineBusyPercentAsync()
    {
        if (!OperatingSystem.IsWindows()) return double.NaN;
        GetSystemTimes(out long idle0, out long kernel0, out long user0);
        await Task.Delay(1000);
        GetSystemTimes(out long idle1, out long kernel1, out long user1);
        double total = (kernel1 - kernel0) + (user1 - user0); // kernel time includes idle time
        return total <= 0 ? double.NaN : (1 - (idle1 - idle0) / total) * 100;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    public static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
}
