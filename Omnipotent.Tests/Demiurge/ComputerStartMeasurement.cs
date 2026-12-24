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

        /// <summary>
        /// How long a viewer of a real computer looks at nothing, with a whole processor and with a tenth of one,
        /// just woken and warm. Opt-in: set DEMIURGE_MEASURE_SCREENS=1.
        /// </summary>
        [Fact]
        public async Task MeasureFirstPictures()
        {
            if (Environment.GetEnvironmentVariable("DEMIURGE_MEASURE_SCREENS") != "1") return;
            string dir = Path.Combine(Path.GetTempPath(), "first-pictures", Guid.NewGuid().ToString("N"));
            var registry = new ContainerRegistry(output.WriteLine, Path.Combine(dir, "registry.json"));
            var orchestrator = new ContainerOrchestrator(registry, output.WriteLine, _ => StewardSettings.Defaults.DesktopImage, StewardContainerConfig.ResolveDockerUri());
            var manager = new ContainerDesktopManager(registry, orchestrator, picturesDirectory: Path.Combine(dir, "screens"));
            var steward = new Steward { StewardID = "measure-" + Guid.NewGuid().ToString("N")[..8], Name = "Measurement" };
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
            async Task Watch(string id, string what)
            {
                await using var viewer = await ScreenStreamTests.Viewer.OpenAsync(manager.ScreenOf(id)!);
                double? stored = null;
                bool live = false;
                while (true)
                {
                    var (note, picture) = await viewer.NextAsync();
                    if (note is { } n) live = n.GetProperty("live").GetBoolean();
                    else if (!live) stored = viewer.Open.Elapsed.TotalSeconds;
                    else { output.WriteLine($"MEASURED {what}: stored {(stored is { } s ? $"{s:0.000}s" : "none")}, live {viewer.Open.Elapsed.TotalSeconds:0.00}s, {picture!.Length / 1024} KB"); break; }
                }
                while (true) // what a viewer waited for before: a picture over VNC
                    try { await manager.ScreenOf(id)!.OverVncAsync(); output.WriteLine($"MEASURED {what}: over VNC {viewer.Open.Elapsed.TotalSeconds:0.00}s"); return; }
                    catch when (!limit.IsCancellationRequested) { await Task.Delay(200, limit.Token); }
            }
            async Task Processors(string id, string count) =>
                await ContainerDependencyBootstrapper.RunProcessAsync("docker.exe", new[] { "update", "--cpus", count, id }, TimeSpan.FromSeconds(20), limit.Token);
            try
            {
                Assert.Null(await manager.TryBootstrapAsync(StewardSettings.Defaults.DesktopImage, limit.Token)); // no build beside the measurement
                var ready = await manager.EnsureDesktopReadyAsync(steward, "a0", StewardSettings.Defaults.DesktopImage, limit.Token);
                Assert.True(ready.Ok, ready.Summary);
                var record = registry.ForSteward(steward.StewardID).Single();
                string id = record.ContainerID;
                await Watch(id, "first viewer ever");
                await manager.TakePicturesAsync(limit.Token);
                await Watch(id, "warm");
                await Processors(id, "0.1");
                await Watch(id, "warm, a tenth of a processor");
                foreach (string count in new[] { "2", "0.3", "0.2" })
                {
                    await Processors(id, count);
                    await orchestrator.SuspendContainerAsync(registry.ForSteward(steward.StewardID).Single(), limit.Token);
                    await orchestrator.ResumeContainerAsync(registry.ForSteward(steward.StewardID).Single(), limit.Token);
                    await Watch(id, $"just woken, {count} of a processor");
                }
            }
            finally
            {
                foreach (var record in registry.ForSteward(steward.StewardID).ToList())
                    try { await orchestrator.StopContainerAsync(record.ContainerID, CancellationToken.None); }
                    catch (Exception ex) { output.WriteLine($"Could not remove {record.ContainerID}: {ex.Message}"); }
                Directory.Delete(dir, true);
            }
        }

        /// <summary>
        /// Kills a real computer's browser and gives the computer other ports, and checks that both come back: with
        /// the entrypoint of the given image and with this build's. Opt-in: set DEMIURGE_RESTART_COMPUTER to a tag
        /// of the desktop image that is not the built-in one, so that nothing is built.
        /// </summary>
        [Fact]
        public async Task ABrowserThatDiedStartsAgainAndAMovedScreenIsFound()
        {
            if (Environment.GetEnvironmentVariable("DEMIURGE_RESTART_COMPUTER") is not { Length: > 0 } image) return;
            string dir = Path.Combine(Path.GetTempPath(), "restart-computer", Guid.NewGuid().ToString("N"));
            var registry = new ContainerRegistry(output.WriteLine, Path.Combine(dir, "registry.json"));
            var orchestrator = new ContainerOrchestrator(registry, output.WriteLine, _ => image, StewardContainerConfig.ResolveDockerUri());
            var manager = new ContainerDesktopManager(registry, orchestrator, picturesDirectory: Path.Combine(dir, "screens"));
            var steward = new Steward { StewardID = "restart-" + Guid.NewGuid().ToString("N")[..8], Name = "Restart" };
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            DesktopContainerRecord Record() => registry.ForSteward(steward.StewardID).Single();
            async Task<string> Run(string script)
            {
                var result = await orchestrator.ExecuteDesktopShellAsync(Record().ContainerID, script, "/home/agent", 30, limit.Token);
                return (result.Stdout + result.Stderr).Trim();
            }
            const string cdp = "curl -s -o /dev/null -w '%{http_code}' --max-time 3 http://127.0.0.1:9222/json/version";
            const string dead = "ps -eo stat,comm | grep '^Z' | grep -c chromium";
            async Task KillBrowserAndRestartIt(string which)
            {
                await orchestrator.ExecuteDesktopControlAsync(Record().ContainerID, ContainerDesktopControlCommand.LaunchBrowser, null, limit.Token);
                Assert.Equal("200", await Run(cdp));
                await Run("pkill -KILL -x chromium; (nohup firefox-esr about:blank >/dev/null 2>&1 &); sleep 4");
                output.WriteLine($"{clock.Elapsed.TotalSeconds:0.0}s {which}: Chromium killed, {await Run(dead)} dead entries left; Firefox opened: {await Run("pgrep -c -x firefox-esr")}");
                string outcome = await manager.RepairComputerAsync(Record().ContainerID, "restart-browser", limit.Token, by: "a0");
                output.WriteLine($"{clock.Elapsed.TotalSeconds:0.0}s {which}: {outcome}");
                Assert.Equal("200", await Run(cdp));
                Assert.Equal("gone", await Run(ContainerOrchestrator.AliveShellFunction + "alive firefox-esr || echo gone"));
            }
            try
            {
                var ready = await manager.EnsureDesktopReadyAsync(steward, "a0", image, limit.Token);
                Assert.True(ready.Ok, ready.Summary);
                await KillBrowserAndRestartIt("the image's entrypoint");

                orchestrator.ScriptsDirectory = ContainerDesktopManager.ResolveBuildContextDirectory();
                output.WriteLine($"{clock.Elapsed.TotalSeconds:0.0}s {await manager.RepairComputerAsync(Record().ContainerID, "restart-computer", limit.Token, by: "a0")}");
                await KillBrowserAndRestartIt("this build's entrypoint");
                Assert.Equal("0", await Run(dead));
                await Run("pkill -KILL -x chromium; sleep 1.5");
                Assert.False((await manager.DaemonFor(Record().ContainerID).HealthAsync(limit.Token, fresh: true))!.Browser!.Process);

                int port = Record().VncHostPort;
                await ContainerDependencyBootstrapper.RunProcessAsync("docker.exe", new[] { "restart", Record().ContainerID }, TimeSpan.FromSeconds(60), limit.Token);
                Assert.Equal(port, Record().VncHostPort);
                string Started() => ContainerDependencyBootstrapper.RunProcessAsync("docker.exe", new[] { "inspect", "-f", "{{.State.StartedAt}}", Record().ContainerID }, TimeSpan.FromSeconds(20), limit.Token).Result.Output.Trim();
                string started = Started();
                await manager.MatchRecordsAsync(limit.Token);
                output.WriteLine($"{clock.Elapsed.TotalSeconds:0.0}s the screen moved from port {port} to {Record().VncHostPort}");
                Assert.NotEqual(port, Record().VncHostPort);
                ready = await manager.EnsureDesktopReadyAsync(steward, "a0", image, limit.Token);
                Assert.True(ready.Ok, ready.Summary);
                Assert.Equal(started, Started()); // found again, not restarted
                output.WriteLine($"{clock.Elapsed.TotalSeconds:0.0}s {ready.Summary}");
            }
            finally
            {
                foreach (var record in registry.ForSteward(steward.StewardID).ToList())
                    try { await orchestrator.StopContainerAsync(record.ContainerID, CancellationToken.None); }
                    catch (Exception ex) { output.WriteLine($"Could not remove {record.ContainerID}: {ex.Message}"); }
                Directory.Delete(dir, true);
            }
        }

        /// <summary>
        /// Breaks this machine's own Docker twice and watches the real recovery put it right: an engine that
        /// hangs for a minute must be left alone, and one whose programs were ended must come back with its
        /// computers. Opt-in: set DEMIURGE_BREAK_DOCKER=1, and only where nothing else uses Docker or WSL.
        /// </summary>
        [Fact]
        public async Task BreakDockerAndWatchItComeBack()
        {
            if (Environment.GetEnvironmentVariable("DEMIURGE_BREAK_DOCKER") != "1") return;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            void Say(string text) => output.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0}s {text}");
            string dir = Path.Combine(Path.GetTempPath(), "break-docker", Guid.NewGuid().ToString("N"));
            var registry = new ContainerRegistry(Say, Path.Combine(dir, "registry.json"));
            var orchestrator = new ContainerOrchestrator(registry, Say, _ => StewardSettings.Defaults.DesktopImage, StewardContainerConfig.ResolveDockerUri());
            var host = new CarefulHost(new WindowsDockerHost(Say));
            var manager = new ContainerDesktopManager(registry, orchestrator, host);
            var steward = new Steward { StewardID = "break-" + Guid.NewGuid().ToString("N")[..8], Name = "Break" };
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(12));
            async Task<TimeSpan> Ready(string agent)
            {
                var from = clock.Elapsed;
                var readiness = await manager.EnsureDesktopReadyAsync(steward, agent, StewardSettings.Defaults.DesktopImage, limit.Token);
                Assert.True(readiness.Ok, readiness.Summary);
                return clock.Elapsed - from;
            }
            static Task<(int ExitCode, string Output)> InDocker(string script) => ContainerDependencyBootstrapper.RunProcessAsync("wsl.exe",
                new[] { "-d", "docker-desktop", "-u", "root", "-e", "sh", "-c", script }, TimeSpan.FromSeconds(30), CancellationToken.None);
            try
            {
                Assert.Null(await manager.TryBootstrapAsync(StewardSettings.Defaults.DesktopImage, limit.Token));
                await Ready("a0"); await Ready("a1");
                string computer = registry.ForSteward(steward.StewardID).Single(r => r.AgentID == "a0").ContainerID;

                Say("── the engine hangs ──");
                Say("frozen: " + (await InDocker("kill -STOP $(pidof dockerd); pidof dockerd")).Output.Trim());
                try
                {
                    for (int i = 0; i < 4; i++)
                    {
                        await manager.SuperviseOnceAsync();
                        await Task.Delay(TimeSpan.FromSeconds(15), limit.Token);
                        Say($"{manager.Recovery.State}: {manager.Recovery.Doing}");
                    }
                    Assert.Equal("watching", manager.Recovery.State);
                    Say($"a0 is ready for its agent meanwhile, in {(await Ready("a0")).TotalSeconds:0.00} s");
                }
                finally { await InDocker("kill -CONT $(pidof dockerd)"); }
                for (int i = 0; i < 60 && manager.Recovery.State != "up"; i++) await Task.Delay(500, limit.Token);
                Say($"{manager.Recovery.State}: {manager.Recovery.Doing}");
                Assert.Equal("up", manager.Recovery.State);
                Assert.Equal(0, host.Stops);
                Assert.Empty(manager.Recovery.Attempts);

                Say("── Docker's programs are ended ──");
                await host.Real.StopDockerAsync(CancellationToken.None);
                await manager.SuperviseOnceAsync();
                while (manager.Recovery.State != "up") { await Task.Delay(2000, limit.Token); Say($"{manager.Recovery.State}: {manager.Recovery.Doing}"); }
                await Task.Delay(TimeSpan.FromSeconds(3), limit.Token);
                foreach (var record in registry.ForSteward(steward.StewardID)) Say($"{record.AgentID}: asleep={record.Suspended} missing={record.Lost}");
                Say($"a0 is ready again, in {(await Ready("a0")).TotalSeconds:0.00} s");
                Assert.Equal(computer, registry.ForSteward(steward.StewardID).Single(r => r.AgentID == "a0").ContainerID);
                Assert.True(manager.Recovery.Attempts[0].Worked);
            }
            finally
            {
                manager.StopSupervision();
                foreach (var record in registry.ForSteward(steward.StewardID).ToList())
                    try { await orchestrator.StopContainerAsync(record.ContainerID, CancellationToken.None); }
                    catch (Exception ex) { Say($"Could not remove a computer: {ex.Message}"); }
                Directory.Delete(dir, true);
            }
        }

        /// <summary>The real machine, without the changes to its settings that recovery makes on the server.</summary>
        private sealed class CarefulHost(WindowsDockerHost real) : IDockerHost
        {
            public WindowsDockerHost Real => real;
            public int Stops;
            private string? state;
            public DateTime UtcNow => real.UtcNow;
            public DateTime BootedUtc => real.BootedUtc;
            public Task DelayAsync(TimeSpan time, CancellationToken ct) => real.DelayAsync(time, ct);
            public string? FindDockerDesktop() => real.FindDockerDesktop();
            public Task<string?> InstallDockerAsync(CancellationToken ct) => Task.FromResult<string?>("not in a test");
            public DockerProcesses GetDockerProcesses() => real.GetDockerProcesses();
            public Task StartDockerAsync(string exe, CancellationToken ct) => real.StartDockerAsync(exe, ct);
            public Task StopDockerAsync(CancellationToken ct) { Stops++; return real.StopDockerAsync(ct); }
            public Task<WslState> GetWslAsync(CancellationToken ct) => real.GetWslAsync(ct);
            public Task<bool> DistroAnswersAsync(string distro, CancellationToken ct) => real.DistroAnswersAsync(distro, ct);
            public Task TerminateDistroAsync(string distro, CancellationToken ct) => real.TerminateDistroAsync(distro, ct);
            public Task<bool> ShutDownWslAsync(CancellationToken ct) => real.ShutDownWslAsync(ct);
            public Task<string> RestartWslServiceAsync(CancellationToken ct) => Task.FromResult("left alone in a test");
            public Task<string> RestartVirtualMachineServiceAsync(CancellationToken ct) => Task.FromResult("left alone in a test");
            public Task<string?> RepairWslPackageAsync(string wslStatus, CancellationToken ct) => Task.FromResult<string?>(null);
            public string? CapMemory() => null;
            public double? FreeMemoryGB() => real.FreeMemoryGB();
            public Task<bool> ReleaseDockerMemoryAsync(CancellationToken ct) => real.ReleaseDockerMemoryAsync(ct);
            public Task<DockerHostFacts> GetFactsAsync(string dockerExe, WslState wsl, CancellationToken ct) => real.GetFactsAsync(dockerExe, wsl, ct);
            public string? ReadState() => state;
            public void WriteState(string json) => state = json;
        }
    }
}
