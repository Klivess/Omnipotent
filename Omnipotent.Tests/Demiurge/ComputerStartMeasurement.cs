using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;
using Xunit.Abstractions;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>
    /// Measures real agent computers on this machine's Docker, through the code Demiurge itself uses. Opt-in: set
    /// DEMIURGE_MEASURE_COMPUTERS=1. The first run builds the desktop image. Its computers are removed at the end.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public class ComputerStartMeasurement(ITestOutputHelper output)
    {
        [Fact]
        public async Task MeasureComputerStarts()
        {
            if (Environment.GetEnvironmentVariable("DEMIURGE_MEASURE_COMPUTERS") != "1") return;
            string dir = Path.Combine(Path.GetTempPath(), "computer-start-measurement", Guid.NewGuid().ToString("N"));
            var timings = new StewardTimingLog(dir, output.WriteLine);
            var manager = new ContainerDesktopManager(output.WriteLine, _ => StewardSettings.Defaults.DesktopImage, StewardContainerConfig.ResolveDockerUri()) { Timings = timings };
            var steward = new Steward { StewardID = "measure-" + Guid.NewGuid().ToString("N")[..8], Name = "Measurement" };
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(25));
            async Task Ready(string agent)
            {
                var readiness = await manager.EnsureDesktopReadyAsync(steward, agent, StewardSettings.Defaults.DesktopImage, limit.Token);
                Assert.True(readiness.Ok, readiness.Summary);
            }
            async Task Browser(string agent) => await manager.Orchestrator.ExecuteDesktopControlAsync(
                manager.Registry.ForSteward(steward.StewardID).Single(r => r.AgentID == agent).ContainerID,
                ContainerDesktopControlCommand.LaunchBrowser, null, limit.Token);
            try
            {
                Assert.Null(await manager.TryBootstrapAsync(StewardSettings.Defaults.DesktopImage, limit.Token)); // the image build is not a start
                for (int i = 0; i < 3; i++) { await Ready($"a{i}"); await Browser($"a{i}"); }
                await Ready("a0"); // running already
                for (int i = 0; i < 4; i++)
                {
                    await manager.Orchestrator.SuspendContainerAsync(manager.Registry.ForSteward(steward.StewardID).Single(r => r.AgentID == "a0"), limit.Token);
                    await Ready("a0");
                    await Browser("a0");
                }
                await Task.WhenAll(Enumerable.Range(3, 3).Select(i => Ready($"a{i}"))); // three workers at once
            }
            finally
            {
                foreach (var record in manager.Registry.ForSteward(steward.StewardID).ToList())
                    try { await manager.Orchestrator.StopContainerAsync(record.ContainerID, CancellationToken.None); }
                    catch (Exception ex) { output.WriteLine($"Could not remove {record.ContainerID}: {ex.Message}"); }
                foreach (var t in timings.Read(DateTime.MinValue))
                    output.WriteLine($"{t.Kind} {t.Case} {t.AgentID} ok={t.Ok} {t.TotalMs / 1000:0.00}s | " + string.Join(" · ", t.Stages.Select(s => $"{s.Name} {s.Ms / 1000:0.00}")));
                foreach (var s in StewardTimingLog.Summarise(timings.Read(DateTime.MinValue)))
                    output.WriteLine($"SUMMARY {s.Kind} {s.Case}: n={s.Count} failed={s.Failed} median={s.MedianMs / 1000:0.00}s max={s.MaxMs / 1000:0.00}s");
                Directory.Delete(dir, true);
            }
        }
    }
}
