using System.Formats.Tar;
using System.Net;
using System.Text;
using System.Text.Json;
using Docker.DotNet;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>What becomes of agent computers when Docker, their image or they themselves had trouble:
    /// their records follow what really runs, and nothing waits that does not have to.</summary>
    [Collection("DemiurgeSerial")]
    public sealed class ComputerSupervisionTests : IDisposable
    {
        private const string Steward = "supervised";
        private readonly string folder = Path.Combine(Path.GetTempPath(), "computer-supervision-" + Guid.NewGuid().ToString("N"));
        private readonly FakeDocker docker = new();
        private readonly DockerRecoveryTests.FakeHost machine = new() { Engine = DockerEngineState.Answering };
        private readonly DockerClient client;
        private readonly ContainerRegistry registry;
        private readonly ContainerOrchestrator orchestrator;
        private readonly ContainerDesktopManager manager;

        public ComputerSupervisionTests()
        {
            client = new DockerClientConfiguration(new Uri("http://localhost"), new FakeCredentials(docker)).CreateClient();
            registry = new ContainerRegistry(_ => { }, Path.Combine(folder, "registry.json"));
            orchestrator = new ContainerOrchestrator(registry, client, StewardContainerConfig.DockerUriDefault);
            manager = new ContainerDesktopManager(registry, orchestrator, machine);
        }

        public void Dispose()
        {
            manager.StopSupervision();
            client.Dispose();
            docker.Dispose();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }

        private static string ID(char c) => new(c, 64);

        private DesktopContainerRecord Computer(char id, string? state, bool suspended = false, bool lost = false, string agent = "commander", int daemonPort = 0)
        {
            if (state != null) docker.States[ID(id)] = state;
            var record = new DesktopContainerRecord
            {
                ContainerID = ID(id), StewardID = Steward, AgentID = agent, Suspended = suspended, Lost = lost,
                BrowserServiceHostPort = daemonPort, CreatedAt = DateTime.UtcNow.AddHours(-1), LastUsedAt = DateTime.UtcNow.AddMinutes(-1),
            };
            registry.Add(record);
            return record;
        }

        // ── records follow Docker ──

        [Theory]
        // One that stopped by itself stayed "awake", and every action in it failed.
        [InlineData("exited", false, false, "suspended", true, false)]
        // A start that was given up on finished after all; nothing counted it or ever put it to sleep.
        [InlineData("running", true, false, "resumed", false, false)]
        // Missing during an outage and back after it.
        [InlineData("running", false, true, "restored", false, false)]
        [InlineData("exited", false, true, "suspended", true, false)]
        [InlineData(null, false, false, "unavailable", false, true)]
        [InlineData("running", false, false, null, false, false)]
        [InlineData("exited", true, false, null, true, false)]
        [InlineData("restarting", false, false, null, false, false)]
        public async Task ARecordFollowsWhatReallyRuns(string? state, bool suspended, bool lost, string? change, bool nowSuspended, bool nowLost)
        {
            var record = Computer('a', state, suspended, lost);

            var changes = await orchestrator.MatchRecordsAsync(_ => false);

            Assert.Equal(change, changes.Select(c => c.Change).SingleOrDefault());
            Assert.Equal((nowSuspended, nowLost), (record.Suspended, record.Lost));
            if (change is "resumed" or "restored") Assert.Equal((45123, 45124), (record.VncHostPort, record.BrowserServiceHostPort));
            Assert.DoesNotContain(docker.Requests, r => r.StartsWith("POST") || r.StartsWith("DELETE"));
        }

        // Docker had given a running computer other ports. It was awake in the records and running in Docker, so
        // nothing looked further, and its agent had no screen for up to an hour.
        [Fact]
        public async Task ARunningComputerOnOtherPortsIsReachedAgainWithoutBeingRestarted()
        {
            var record = Computer('a', "running", daemonPort: 45124);
            (record.VncHostPort, docker.ListedPorts) = (45000, (45123, 45124));
            var used = record.LastUsedAt;

            var (_, change) = Assert.Single(await orchestrator.MatchRecordsAsync(_ => false));

            Assert.Equal(("restored", 45123, 45124), (change, record.VncHostPort, record.BrowserServiceHostPort));
            Assert.Equal(used, record.LastUsedAt); // it was not used, only found
            Assert.DoesNotContain(docker.Requests, r => r.StartsWith("POST") || r.StartsWith("DELETE"));
            Assert.Empty(await orchestrator.MatchRecordsAsync(_ => false));
            record.BrowserServiceHostPort = 1; // the control program's port alone
            Assert.Single(await orchestrator.MatchRecordsAsync(_ => false));
            Assert.Equal(45124, record.BrowserServiceHostPort);
        }

        [Fact]
        public async Task ARecordSomeoneIsWorkingOnIsLeftAlone()
        {
            var record = Computer('a', "exited");
            Assert.Empty(await orchestrator.MatchRecordsAsync(_ => true));
            // The listing said "exited"; it was started before its turn came.
            docker.StateWhenInspected[ID('a')] = "running";
            Assert.Empty(await orchestrator.MatchRecordsAsync(_ => false));
            Assert.False(record.Suspended);
            var young = Computer('b', null, agent: "new-worker");
            young.CreatedAt = DateTime.UtcNow;
            Assert.Empty(await orchestrator.MatchRecordsAsync(r => r != young));
            Assert.False(young.Lost);
        }

        [Fact]
        public async Task AFoundComputerDoesNotReplaceTheOneItsAgentWasGivenMeanwhile()
        {
            var old = Computer('a', "running", lost: true);
            Computer('b', "running");
            Assert.Empty(await orchestrator.MatchRecordsAsync(_ => false));
            Assert.True(old.Lost);
        }

        // Starting all of them at once loaded a host that had only just come back.
        [Fact]
        public async Task ComputersThatStoppedWithDockerSleepUntilTheyAreNeeded()
        {
            var one = Computer('a', "exited");
            var two = Computer('b', "exited", lost: true, agent: "worker");
            await orchestrator.ReconcileAsync();
            Assert.All(new[] { one, two }, r => Assert.Equal((true, false), (r.Suspended, r.Lost)));
            Assert.DoesNotContain(docker.Requests, r => r.EndsWith("/start"));
        }

        // The listing is as old as the slowest look after it; a computer woken meanwhile was put to sleep in
        // the records, and one made meanwhile counted as gone, both while their agents used them.
        [Fact]
        public async Task AComputerWokenDuringAReconcileStaysAwake()
        {
            var woken = Computer('a', "exited");
            docker.StateWhenInspected[ID('a')] = "running";
            var inUse = Computer('b', "exited", agent: "worker");
            await orchestrator.ReconcileAsync(busy: r => r == inUse);
            Assert.False(woken.Suspended);
            Assert.False(inUse.Suspended);
        }

        [Fact]
        public async Task TheHostPageReportsAFailedLookAsWatchedNotAsBroken()
        {
            docker.Down = true;
            machine.Engine = DockerEngineState.Failing;
            machine.Processes = new(3, machine.UtcNow.AddDays(-1));
            string health = JsonSerializer.Serialize(await manager.GetHostHealthAsync());
            Assert.DoesNotContain("\"State\":\"up\"", health);
            Assert.DoesNotContain("Docker answers.", health);
        }

        // Build after build of an image that could not be built kept Docker too busy to answer.
        [Fact]
        public async Task AMissingImageThatCannotBeBuiltIsNotBuiltAgainEveryMinute()
        {
            docker.ImageHash = null;
            docker.BuildFails = true;
            manager.KeepsImage = true;
            for (int minute = 0; minute < 3; minute++)
            {
                await manager.SuperviseOnceAsync();
                for (int i = 0; i < 100 && docker.Builds.Count == 0; i++) await Task.Delay(20);
                await Task.Delay(200);
            }
            Assert.Single(docker.Builds);
        }

        [Fact]
        public async Task WhenDockerComesBackItsComputersAreMatchedAtOnce()
        {
            var record = Computer('a', "running");
            var changes = new System.Collections.Concurrent.ConcurrentQueue<string>();
            manager.DesktopChanged += (_, change) => changes.Enqueue(change);
            docker.Down = true;
            machine.Engine = DockerEngineState.Absent;
            var back = new TaskCompletionSource();
            machine.Started = _ => { docker.States[ID('a')] = "exited"; docker.Down = false; back.TrySetResult(); };

            await manager.SuperviseOnceAsync();
            await back.Task.WaitAsync(TimeSpan.FromSeconds(20));
            for (int i = 0; i < 500 && changes.IsEmpty; i++) await Task.Delay(20);

            Assert.True(record.Suspended);
            Assert.Contains("suspended", changes);
            Assert.Equal("up", manager.Recovery.State);
        }

        // ── an agent needs no Docker to go on working ──

        [Fact]
        public async Task AnAwakeComputerIsUsedWhileDockerIsAway()
        {
            using var daemon = new ComputerDaemonTests.FakeDaemon();
            Computer('a', "running", daemonPort: daemon.Port);
            docker.Down = true;
            machine.Engine = DockerEngineState.Absent;
            var steward = new Steward { StewardID = Steward };

            Assert.Null(await manager.PrepareAsync(steward, "commander", StewardSettings.Defaults.DesktopImage));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var ready = await manager.EnsureDesktopReadyAsync(steward, "commander", StewardSettings.Defaults.DesktopImage);

            Assert.True(ready.Ok, ready.Summary);
            Assert.Equal("computerd", ready.Capabilities["frame-route"]); // nothing listens for VNC here
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), watch.Elapsed.ToString());
            Assert.Empty(docker.Requests);
            Assert.Equal(0, machine.Starts);
        }

        // It was called broken after 8 seconds, with the picture on its way.
        [Fact]
        public async Task ARunningComputerIsWaitedForWhileItsFirstPictureIsOnTheWay()
        {
            using var daemon = new ComputerDaemonTests.FakeDaemon { ScreenshotDelay = TimeSpan.FromSeconds(11) };
            Computer('a', "running", daemonPort: daemon.Port);
            var ready = await manager.EnsureDesktopReadyAsync(new Steward { StewardID = Steward }, "commander", StewardSettings.Defaults.DesktopImage);
            Assert.True(ready.Ok, ready.Summary);
            Assert.Equal("computerd", ready.Capabilities["frame-route"]);
            Assert.Equal(1, daemon.ScreenshotCalls);
        }

        // With a picture there, only the window manager was missing, and its repair waited for a second picture.
        [Fact]
        public async Task ADeadWindowManagerIsRepairedWithoutWaitingForAPictureNobodyNeeds()
        {
            await using var screen = await ComputerUseReliabilityTests.FakeRfbServer.StartAsync();
            using var daemon = new ComputerDaemonTests.FakeDaemon { ScreenshotDelay = TimeSpan.FromSeconds(20), WindowManager = false };
            var watch = System.Diagnostics.Stopwatch.StartNew();
            TimeSpan? repaired = null;
            daemon.OnExec = body =>
            {
                if (body.Contains("xfwm4 --compositor")) { repaired ??= watch.Elapsed; daemon.WindowManager = true; }
                return (200, "{\"exitCode\":0,\"stdout\":\"\",\"stderr\":\"\"}");
            };
            Computer('a', "running", daemonPort: daemon.Port).VncHostPort = screen.Port;

            var ready = await manager.EnsureDesktopReadyAsync(new Steward { StewardID = Steward }, "commander", StewardSettings.Defaults.DesktopImage);

            Assert.True(ready.Ok, ready.Summary);
            Assert.Equal("vnc", ready.Capabilities["frame-route"]);
            Assert.NotNull(repaired);
            Assert.InRange(repaired.Value.TotalSeconds, 7, 16); // 8 seconds after the picture came
        }

        [Theory]
        // Seconds at which the first VNC attempt and the first picture of the control program fail, and the end of the watch.
        [InlineData(0, 27, true, 27)]
        [InlineData(17, 27, true, 27)]
        [InlineData(17, 2, true, 25)]   // 8 seconds after the last thing that changed
        [InlineData(0, 1, true, 8)]     // both failed at once: later attempts are no reason to wait
        [InlineData(0, 999, true, 30)]  // never answers and never fails
        [InlineData(0, 27, false, 8)]   // the control program is silent, or the display is down
        public void OnlyTheFirstPictureHoldsUpTheVerdictOnARunningComputer(int vncFails, int pictureFails, bool answersAndHasDisplay, int over)
        {
            var watch = ContainerDesktopManager.StartWatch.Awake;
            double clock = 0;
            while (!watch.IsOver(TimeSpan.FromSeconds(clock), lastAnswer: TimeSpan.FromSeconds(clock), lastChange: TimeSpan.FromSeconds(clock >= vncFails ? vncFails : 0),
                answers: true, firstPicture: answersAndHasDisplay && (clock < vncFails || clock < pictureFails))) clock += 0.25;
            Assert.Equal(over, clock);
        }

        [Fact]
        public void TheOtherLimitsOfAWatchDoNotWaitForAPicture()
        {
            static TimeSpan S(int seconds) => TimeSpan.FromSeconds(seconds);
            var awake = ContainerDesktopManager.StartWatch.Awake;
            Assert.True(awake.IsOver(S(90), S(90), S(90), answers: true, firstPicture: true));
            Assert.True(awake.IsOver(S(60), S(0), S(0), answers: false, firstPicture: true));
            Assert.False(awake.IsOver(S(59), S(0), S(0), answers: false, firstPicture: false));
            var starting = ContainerDesktopManager.StartWatch.Starting;
            Assert.False(starting.IsOver(S(59), S(59), S(0), answers: true, firstPicture: false));
            Assert.True(starting.IsOver(S(60), S(60), S(0), answers: true, firstPicture: true));
        }

        [Fact]
        public async Task AComputerThatStoppedByItselfIsStartedAgainWithinSeconds()
        {
            using var daemon = new ComputerDaemonTests.FakeDaemon();
            docker.DaemonPort = daemon.Port;
            var record = Computer('a', "exited", daemonPort: 1);
            record.VncHostPort = 1;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var ready = await manager.EnsureDesktopReadyAsync(new Steward { StewardID = Steward }, "commander", "custom:image");
            Assert.True(ready.Ok, ready.Summary);
            Assert.Equal("running", docker.States[ID('a')]);
            Assert.Equal(daemon.Port, record.BrowserServiceHostPort);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), watch.Elapsed.ToString());
        }

        [Fact]
        public async Task OnlyOpeningTheBrowserMayTakeTwoMinutes()
        {
            var limits = new System.Collections.Concurrent.ConcurrentQueue<int>();
            using var daemon = new ComputerDaemonTests.FakeDaemon
            {
                OnExec = body =>
                {
                    limits.Enqueue(JsonDocument.Parse(body).RootElement.GetProperty("timeoutSeconds").GetInt32());
                    return (200, "{\"exitCode\":0,\"stdout\":\"\",\"stderr\":\"\"}");
                },
            };
            Computer('a', "running", daemonPort: daemon.Port);
            await orchestrator.ExecuteDesktopControlAsync(ID('a'), ContainerDesktopControlCommand.LaunchBrowser, null);
            await orchestrator.ExecuteDesktopControlAsync(ID('a'), ContainerDesktopControlCommand.FocusBrowser, null);
            Assert.Equal(new[] { 120, 60 }, limits);
        }

        // ── one that runs without a screen port ──

        private int Count(string verb) { lock (docker.Requests) return docker.Requests.Count(r => r == $"POST /containers/{ID('a')}/{verb}"); }

        // Docker ran it without publishing its port, and since it was "running" nothing ever started it again.
        [Fact]
        public async Task ASleepingComputerThatRunsWithoutAScreenPortIsStartedAgain()
        {
            orchestrator.ScriptsDirectory = ContainerDesktopManager.ResolveBuildContextDirectory();
            orchestrator.RunningPortBudget = TimeSpan.FromMilliseconds(600);
            var record = Computer('a', "running", suspended: true);
            docker.InspectsWithoutPorts = int.MaxValue;
            docker.StartedAt = DateTime.UtcNow.AddHours(-4).ToString("yyyy-MM-ddTHH:mm:ss.fffffff") + "89Z"; // nanoseconds, as Docker writes them

            var steward = new Steward { StewardID = Steward };
            await Task.WhenAll(manager.EnsureDesktopAsync(steward, "commander", requireVisualReady: false),
                manager.EnsureDesktopAsync(steward, "commander", requireVisualReady: false));

            Assert.Equal((1, 1), (Count("stop"), Count("start")));
            Assert.Equal((false, 45123), (record.Suspended, record.VncHostPort));
            Assert.Single(docker.Archives); // everything a stopped computer gets before its start
            Assert.True(docker.Requests.IndexOf($"POST /containers/{ID('a')}/stop") < docker.Requests.IndexOf($"PUT /containers/{ID('a')}/archive"));
        }

        [Theory]
        [InlineData(true, 240, 2)]  // healthy, its port only shows late
        [InlineData(true, 0, 5)]    // just started by a call that was given up on
        [InlineData(false, 240, 5)] // awake: an agent is using it
        [InlineData(true, null, 5)] // Docker does not say since when it runs
        public async Task AComputerThatMayBeFineIsWaitedForAndNotStopped(bool suspended, int? minutesUp, int looksWithoutPort)
        {
            orchestrator.RunningPortBudget = TimeSpan.FromMilliseconds(minutesUp == 240 && suspended ? 5000 : 100);
            var record = Computer('a', "running", suspended);
            docker.InspectsWithoutPorts = looksWithoutPort;
            docker.StartedAt = minutesUp is { } up ? DateTime.UtcNow.AddMinutes(-up).ToString("o") : "";

            await orchestrator.ResumeContainerAsync(record);

            Assert.Equal((0, 0), (Count("stop"), Count("start")));
            Assert.Equal((false, 45123), (record.Suspended, record.VncHostPort));
        }

        [Fact]
        public async Task AComputerWhosePortNeverComesIsRestartedOncePerTryAndStaysAsleep()
        {
            orchestrator.RunningPortBudget = orchestrator.ScreenPortBudget = TimeSpan.FromMilliseconds(300);
            var record = Computer('a', "running", suspended: true);
            docker.InspectsWithoutPorts = int.MaxValue;
            docker.StartWiresPorts = false;
            docker.StartedAt = DateTime.UtcNow.AddHours(-4).ToString("o");

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.ResumeContainerAsync(record));

            Assert.Contains("no screen port", error.Message);
            Assert.Equal((1, 1), (Count("stop"), Count("start")));
            Assert.True(record.Suspended);
        }

        // One mark covered four Docker calls, so nobody could tell which of them took a minute.
        [Fact]
        public async Task EachStepOfWakingAComputerIsTimedByItself()
        {
            docker.InspectDelay = TimeSpan.FromMilliseconds(60);
            var record = Computer('a', "exited", suspended: true);
            using (var run = new StewardTimingRun(null, StewardTimingKinds.ComputerStart, Steward, "commander", makeCurrent: true))
            {
                await orchestrator.ResumeContainerAsync(record);
                Assert.Equal(new[] { "inspect container", "network check", "limits check", "start container", "network ports" }, run.StageNames);
            }
            using (var run = new StewardTimingRun(null, StewardTimingKinds.ComputerStart, Steward, "commander", makeCurrent: true))
            {
                await orchestrator.ResumeContainerAsync(record); // runs already
                Assert.DoesNotContain("start container", run.StageNames);
            }
        }

        // Supervision waited 40 seconds for that port, every minute.
        [Fact]
        public async Task SupervisionLooksOnceForAMissingPortAndTakesALateOneTheNextTime()
        {
            var record = Computer('a', "running", suspended: true);
            docker.InspectsWithoutPorts = int.MaxValue;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.Empty(await orchestrator.MatchRecordsAsync(_ => false));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
            Assert.True(record.Suspended);
            Assert.DoesNotContain(docker.Requests, r => r.StartsWith("POST"));

            docker.InspectsWithoutPorts = 0;
            Assert.Equal("resumed", Assert.Single(await orchestrator.MatchRecordsAsync(_ => false)).Change);
            Assert.False(record.Suspended);
        }

        // ── this build's scripts reach computers from an earlier one ──

        [Fact]
        public async Task ASleepingComputerWakesWithThisBuildsScriptsAndTheyAreWrittenOnce()
        {
            orchestrator.ScriptsDirectory = ContainerDesktopManager.ResolveBuildContextDirectory();
            var record = Computer('a', "exited", suspended: true);

            await orchestrator.ResumeContainerAsync(record);

            var files = Assert.Single(docker.Archives);
            Assert.Contains("usr/local/bin/desktop-entrypoint.sh", files.Keys);
            Assert.Contains("usr/local/bin/browser-service.py", files.Keys);
            Assert.DoesNotContain((byte)'\r', files["usr/local/bin/desktop-entrypoint.sh"]);
            Assert.Contains(files.Keys, k => k.EndsWith(ComputerDaemonToken.VncPasswordFileName));
            Assert.Contains("\"Name\":\"no\"", docker.UpdateBody);
            Assert.True(docker.Requests.IndexOf($"PUT /containers/{ID('a')}/archive") < docker.Requests.IndexOf($"POST /containers/{ID('a')}/start"));
            Assert.NotEqual("", record.ScriptsHash);

            await orchestrator.SuspendContainerAsync(record);
            await orchestrator.ResumeContainerAsync(record);
            Assert.Single(docker.Archives);
        }

        [Fact]
        public async Task AComputerWhoseScriptsCannotBeWrittenStillWakes()
        {
            orchestrator.ScriptsDirectory = ContainerDesktopManager.ResolveBuildContextDirectory();
            docker.RefuseArchives = true;
            var record = Computer('a', "exited", suspended: true);
            await orchestrator.ResumeContainerAsync(record);
            Assert.False(record.Suspended);
            Assert.Equal("", record.ScriptsHash);
        }

        // ── the image ──

        // An update that touched the image held up every computer for the minutes its build takes.
        [Fact]
        public async Task AnOldImageIsUsedWhileTheNewOneIsBuilt()
        {
            string context = ContainerDesktopManager.ResolveBuildContextDirectory();
            docker.ImageHash = "an-earlier-build";
            docker.HoldBuild = new TaskCompletionSource();

            Assert.Null(await orchestrator.EnsureImageBuiltAsync("img:latest", context, "desktop.Dockerfile").WaitAsync(TimeSpan.FromSeconds(20)));
            Assert.Null(await orchestrator.EnsureImageBuiltAsync("img:latest", context, "desktop.Dockerfile").WaitAsync(TimeSpan.FromSeconds(20)));
            var build = orchestrator.BackgroundBuildOf("img:latest");
            Assert.False(build.IsCompleted);
            docker.HoldBuild.SetResult();
            await build.WaitAsync(TimeSpan.FromSeconds(20));

            string request = Assert.Single(docker.Builds);
            Assert.Contains("cpushares=128", request);
        }

        [Fact]
        public async Task AFailedBackgroundBuildIsNotRepeatedEveryMinuteAndAMissingImageIsWaitedFor()
        {
            string context = ContainerDesktopManager.ResolveBuildContextDirectory();
            docker.ImageHash = "an-earlier-build";
            docker.BuildFails = true;
            Assert.Null(await orchestrator.EnsureImageBuiltAsync("img:latest", context, "desktop.Dockerfile"));
            await orchestrator.BackgroundBuildOf("img:latest").WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Null(await orchestrator.EnsureImageBuiltAsync("img:latest", context, "desktop.Dockerfile"));
            await orchestrator.BackgroundBuildOf("img:latest").WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Single(docker.Builds);

            docker.ImageHash = null;
            Assert.NotNull(await orchestrator.EnsureImageBuiltAsync("img:latest", context, "desktop.Dockerfile"));
            docker.BuildFails = false;
            Assert.Null(await orchestrator.EnsureImageBuiltAsync("img:latest", context, "desktop.Dockerfile"));
            Assert.Equal(3, docker.Builds.Count);
        }

        // ── the brief ──

        [Fact]
        public async Task AWakeGoesOnWithoutAPartOfItsBriefThatTakesTooLong()
        {
            var log = new List<string>();
            var wake = new StewardWakeCycle(null!, null!, null!) { OptionalPartBudget = TimeSpan.FromMilliseconds(100), Log = log.Add };
            var slow = new TaskCompletionSource<string>();
            int reads = 0;
            Task<string> Read() { Interlocked.Increment(ref reads); return slow.Task; }

            Assert.Null(await wake.ReadOptionalAsync("s", "log search", Read));
            Assert.Contains("log search", Assert.Single(log));
            Assert.Null(await wake.ReadOptionalAsync("s", "log search", Read)); // the first still runs
            Assert.Equal(1, reads);
            Assert.Equal("quick", await wake.ReadOptionalAsync("other", "log search", () => Task.FromResult("quick")));
            Assert.Null(await wake.ReadOptionalAsync<string>("s", "failing", () => throw new IOException("no")));

            wake.OptionalPartHung = TimeSpan.Zero; // a read that never ends must not cost every later wake that part
            Assert.Null(await wake.ReadOptionalAsync("s", "log search", Read));
            Assert.Equal(2, reads);
            wake.OptionalPartHung = TimeSpan.FromMinutes(30);

            slow.SetResult("late");
            for (int i = 0; i < 200 && reads < 3; i++) { await Task.Delay(10); await wake.ReadOptionalAsync("s", "log search", Read); }
            Assert.Equal("late", await ReadUntilFreeAsync());

            async Task<string?> ReadUntilFreeAsync()
            {
                for (int i = 0; i < 200; i++) { if (await wake.ReadOptionalAsync("s", "log search", Read) is { } text) return text; await Task.Delay(10); }
                return null;
            }
        }

        internal sealed class FakeCredentials(HttpMessageHandler handler) : Credentials
        {
            public override bool IsTlsCredentials() => false;
            public override HttpMessageHandler GetHandler(HttpMessageHandler original) { original.Dispose(); return handler; }
        }

        internal sealed class FakeDocker : HttpMessageHandler
        {
            public readonly Dictionary<string, string> States = new();
            public readonly Dictionary<string, string> StateWhenInspected = new();
            public readonly List<string> Requests = new();
            public readonly List<Dictionary<string, byte[]>> Archives = new();
            public readonly List<string> Builds = new();
            public string UpdateBody = "";
            public string? ImageHash = "current";
            public volatile bool Down;
            public long MemoryBytes = 8L << 30;
            public bool RefuseArchives, BuildFails;
            /// <summary>How many more looks at a running container show no published ports.</summary>
            public int InspectsWithoutPorts;
            public bool StartWiresPorts = true;
            public string StartedAt = "";
            /// <summary>How long a look at a container, or a change of its limits, takes.</summary>
            public TimeSpan InspectDelay;
            public int DaemonPort = 45124;
            /// <summary>The published ports in the list of containers; none by default.</summary>
            public (int Screen, int Service)? ListedPorts;
            public TaskCompletionSource? HoldBuild;
            /// <summary>A stop does not answer until then, and the computer runs on.</summary>
            public volatile TaskCompletionSource? HoldStop;

            private static HttpResponseMessage Reply(object content, HttpStatusCode code = HttpStatusCode.OK) =>
                new(code) { Content = new StringContent(content as string ?? JsonSerializer.Serialize(content), Encoding.UTF8, "application/json") };

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (Down) throw new HttpRequestException("Engine unavailable");
                string path = request.RequestUri!.AbsolutePath;
                int at = new[] { "/containers", "/networks", "/images", "/info", "/_ping", "/build" }
                    .Select(p => path.IndexOf(p, StringComparison.Ordinal)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
                string route = Uri.UnescapeDataString(path[at..]);
                lock (Requests) Requests.Add(request.Method + " " + route);
                if (route == "/_ping") return Reply("OK");
                if (route == "/info") return Reply(new { MemTotal = MemoryBytes });
                if (route == "/networks" ) return Reply("[]");
                if (route == "/networks/create") return Reply(new { Id = "net1" });
                if (route == "/images/json")
                    return Reply(ImageHash == null ? Array.Empty<object>() : new object[]
                        { new { Id = "sha256:1", RepoTags = new[] { "img:latest" }, Labels = new Dictionary<string, string> { [ContainerLabels.ContextHash] = ImageHash } } });
                if (route == "/build")
                {
                    string query = request.RequestUri.Query;
                    lock (Builds) Builds.Add(query);
                    if (HoldBuild != null) await HoldBuild.Task.WaitAsync(ct);
                    if (BuildFails) return Reply("{\"errorDetail\":{\"message\":\"no network\"},\"error\":\"no network\"}\n");
                    ImageHash = ContainerOrchestrator.ComputeContextHash(ContainerDesktopManager.ResolveBuildContextDirectory());
                    return Reply("{\"stream\":\"done\"}\n");
                }
                if (route == "/containers/json")
                    lock (States) return Reply(States.Select(c => new
                    {
                        Id = c.Key, State = c.Value, Labels = Labels(),
                        Ports = ListedPorts is { } p ? new[] { new { PrivatePort = 5901, PublicPort = p.Screen, Type = "tcp" }, new { PrivatePort = 5902, PublicPort = p.Service, Type = "tcp" } } : null,
                    }));
                if (!route.StartsWith("/containers/")) return Reply("[]");

                string id = route.Split('/')[2];
                if (!States.TryGetValue(id, out string? state)) return Reply(new { message = "No such container: " + id }, HttpStatusCode.NotFound);
                if (route.EndsWith("/archive"))
                {
                    if (RefuseArchives) return Reply(new { message = "refused" }, HttpStatusCode.InternalServerError);
                    using var tar = new TarReader(new MemoryStream(await request.Content!.ReadAsByteArrayAsync(ct)));
                    var files = new Dictionary<string, byte[]>();
                    while (tar.GetNextEntry() is { } entry)
                    {
                        using var content = new MemoryStream();
                        entry.DataStream?.CopyTo(content);
                        files[entry.Name] = content.ToArray();
                    }
                    Archives.Add(files);
                }
                if (InspectDelay > TimeSpan.Zero && (route.EndsWith("/json") || route.EndsWith("/update"))) await Task.Delay(InspectDelay, ct);
                if (route.EndsWith("/update")) UpdateBody = await request.Content!.ReadAsStringAsync(ct);
                if (route.EndsWith("/start"))
                {
                    States[id] = "running";
                    StartedAt = DateTime.UtcNow.ToString("o");
                    if (StartWiresPorts) InspectsWithoutPorts = 0;
                }
                if (route.EndsWith("/stop"))
                {
                    if (HoldStop != null) await HoldStop.Task.WaitAsync(ct);
                    States[id] = "exited";
                }
                if (!route.EndsWith("/json")) return Reply("{}");
                state = StateWhenInspected.GetValueOrDefault(id, States[id]);
                bool running = state == "running";
                bool wired = running && InspectsWithoutPorts <= 0;
                if (running && !wired) InspectsWithoutPorts--;
                return Reply(new
                {
                    Id = id,
                    State = new { Running = running, Status = state, ExitCode = running ? 0 : 1, StartedAt },
                    Config = new { Hostname = "h", Env = Array.Empty<string>(), Labels = Labels() },
                    HostConfig = new { Binds = Array.Empty<string>() },
                    NetworkSettings = new
                    {
                        Networks = new Dictionary<string, object> { [ContainerOrchestrator.DesktopNetworkName] = new { } },
                        Ports = wired ? new Dictionary<string, object>
                        {
                            ["5901/tcp"] = new[] { new { HostIp = "127.0.0.1", HostPort = "45123" } },
                            ["5902/tcp"] = new[] { new { HostIp = "127.0.0.1", HostPort = DaemonPort.ToString() } },
                        } : new(),
                    },
                });
            }

            private static Dictionary<string, string> Labels() => new()
            {
                [ContainerLabels.Owner] = ContainerLabels.OwnerValue, [ContainerLabels.StewardID] = Steward, [ContainerLabels.AgentID] = "commander",
            };
        }
    }
}
