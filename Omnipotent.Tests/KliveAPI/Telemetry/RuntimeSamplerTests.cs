using System.Diagnostics;
using Omnipotent.Services.KliveAPI.Telemetry;

namespace Omnipotent.Tests.KliveAPI.Telemetry;

public sealed class RuntimeSamplerTests
{
    [Fact]
    public void WorkingSet_IsTheNumberTheProcessSnapshotGives_AndFollowsIt()
    {
        using var process = Process.GetCurrentProcess();
        var sampler = new RuntimeSampler(new ApiTelemetry(new TelemetryOptions()), new RuntimeSampler.Inputs());

        AssertSameWorkingSet(sampler, process);

        // Touched pages join the working set: the second sample must be a fresh reading.
        byte[] block = GC.AllocateUninitializedArray<byte>(200 * 1024 * 1024, pinned: true);
        for (int i = 0; i < block.Length; i += 4096) block[i] = 1;
        AssertSameWorkingSet(sampler, process);
        GC.KeepAlive(block);
    }

    [Fact]
    public void Cpu_IsStillMeasuredBetweenSamples()
    {
        using var process = Process.GetCurrentProcess();
        var sampler = new RuntimeSampler(new ApiTelemetry(new TelemetryOptions()), new RuntimeSampler.Inputs());
        sampler.Sample(process);

        var busy = Stopwatch.StartNew();
        while (busy.ElapsedMilliseconds < 300) { }

        Assert.InRange(sampler.Sample(process)[(int)RuntimeGauge.CpuPct], 0.01, 100);
    }

    // Other tests allocate at the same time, so the readings are taken close together and one near match is enough.
    private static void AssertSameWorkingSet(RuntimeSampler sampler, Process process)
    {
        double closest = double.MaxValue;
        for (int i = 0; i < 20 && closest > 8; i++)
        {
            double sampled = sampler.Sample(process)[(int)RuntimeGauge.WorkingSetMB];
            process.Refresh();
            closest = Math.Min(closest, Math.Abs(sampled - process.WorkingSet64 / (1024.0 * 1024.0)));
        }
        Assert.True(closest <= 8, $"The closest of 20 readings was {closest:0.0} MB away.");
    }
}
