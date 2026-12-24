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
            public bool RefuseArchives, BuildFails;
            public int DaemonPort = 45124;
            /// <summary>The published ports in the list of containers; none by default.</summary>
            public (int Screen, int Service)? ListedPorts;
            public TaskCompletionSource? HoldBuild;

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
                if (route == "/info") return Reply(new { MemTotal = 8L << 30 });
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
                if (route.EndsWith("/update")) UpdateBody = await request.Content!.ReadAsStringAsync(ct);
                if (route.EndsWith("/start")) States[id] = "running";
                if (route.EndsWith("/stop")) States[id] = "exited";
                if (!route.EndsWith("/json")) return Reply("{}");
                state = StateWhenInspected.GetValueOrDefault(id, States[id]);
                bool running = state == "running";
                return Reply(new
                {
                    Id = id,
                    State = new { Running = running, Status = state, ExitCode = running ? 0 : 1 },
                    Config = new { Hostname = "h", Env = Array.Empty<string>(), Labels = Labels() },
                    HostConfig = new { Binds = Array.Empty<string>() },
                    NetworkSettings = new
                    {
                        Networks = new Dictionary<string, object> { [ContainerOrchestrator.DesktopNetworkName] = new { } },
                        Ports = running ? new Dictionary<string, object>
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
