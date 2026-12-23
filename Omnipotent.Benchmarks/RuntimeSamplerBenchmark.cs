using System.Diagnostics;
using System.Text;
using Omnipotent.Services.KliveAPI.Telemetry;

namespace Omnipotent.Benchmarks;

/// <summary>One pass of the process gauges KliveAPI samples every second.</summary>
public sealed class RuntimeSamplerBenchmark : IBenchmark
{
    private readonly RuntimeSampler sampler = new(new ApiTelemetry(new TelemetryOptions()), new RuntimeSampler.Inputs());
    private readonly Process process = Process.GetCurrentProcess();
    private double[] sample = [];

    public string Name => "api/telemetry/runtime-sample";
    public string DataSize => "one sample, with the processes this machine is running";
    public int WarmIterations => 200;

    public Task SetupAsync(string workDirectory) => Task.CompletedTask;

    public Task RunAsync(int iteration)
    {
        sample = sampler.Sample(process);
        return Task.CompletedTask;
    }

    /// <summary>The gauges move, so the digest covers which are filled in and whether the working set matches the process snapshot.</summary>
    public Task<string> OutputDigestAsync()
    {
        process.Refresh();
        double expected = process.WorkingSet64 / (1024.0 * 1024.0);
        bool matches = Math.Abs(sample[(int)RuntimeGauge.WorkingSetMB] - expected) < Math.Max(16, expected * 0.1);
        return Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes($"{sample.Length} gauges, working set matches: {matches}")));
    }

    public Task CleanupAsync()
    {
        process.Dispose();
        return Task.CompletedTask;
    }
}
