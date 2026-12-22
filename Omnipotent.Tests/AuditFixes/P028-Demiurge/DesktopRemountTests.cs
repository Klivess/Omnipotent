using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Docker.DotNet;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.AuditFixes.P028_Demiurge;

/// <summary>I0010: a sleeping desktop with the old mounts is rebuilt from its own filesystem with the
/// covered ones, and nothing that goes wrong on the way costs the old desktop.</summary>
[Collection("DemiurgeSerial")]
public sealed class DesktopRemountTests : IDisposable
{
    private readonly string steward = "p028remount" + Guid.NewGuid().ToString("N");
    private readonly string folder = Path.Combine(Path.GetTempPath(), "p028-remount-" + Guid.NewGuid().ToString("N"));
    private readonly FakeHost host;
    private readonly DockerClient client;
    private readonly ContainerRegistry registry;
    private readonly ContainerOrchestrator orchestrator;
    private readonly ContainerDesktopManager manager;
    private readonly DesktopContainerRecord record;

    public DesktopRemountTests()
    {
        host = new FakeHost(steward);
        client = new DockerClientConfiguration(new Uri("http://localhost"), new FakeCredentials(host)).CreateClient();
        registry = new ContainerRegistry(_ => { }, Path.Combine(folder, "registry.json"));
        orchestrator = new ContainerOrchestrator(registry, client) { ReplacementReadyBudget = TimeSpan.FromSeconds(5) };
        manager = new ContainerDesktopManager(registry, orchestrator);
        record = new DesktopContainerRecord
        {
            ContainerID = FakeHost.OldID, StewardID = steward, AgentID = "commander", Suspended = true,
            Width = 1600, Height = 900, ImageContextHash = "hash", LastUsedAt = DateTime.UtcNow.AddHours(-1),
        };
        registry.Add(record);
    }

    public void Dispose()
    {
        client.Dispose();
        host.Dispose();
        SecretEchoScrubber.ForgetForTests(FakeHost.OldID);
        SecretEchoScrubber.ForgetForTests(FakeHost.NewID);
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        string volume = StewardWorkspaceLocator.HostRoot(steward);
        if (Directory.Exists(volume)) Directory.Delete(volume, recursive: true);
    }

    [Fact]
    public async Task ASleepingDesktopIsRebuiltFromItsOwnFilesystemWithOnlyItsOwnProfile()
    {
        SecretEchoScrubber.Remember(FakeHost.OldID, new[] { "typed-before-the-rebuild" });
        Assert.True(await manager.CoverOneSleepingDesktopAsync(CancellationToken.None));
        Assert.DoesNotContain("typed-before", SecretEchoScrubber.Scrub(FakeHost.NewID, "Key: typed-before-the-rebuild"));

        string log = string.Join("\n", host.Requests);
        int commit = host.Requests.FindIndex(r => r.StartsWith("POST /commit"));
        int create = host.Requests.IndexOf("POST /containers/create");
        int start = host.Requests.IndexOf($"POST /containers/{FakeHost.NewID}/start");
        int stop = host.Requests.IndexOf($"POST /containers/{FakeHost.NewID}/stop");
        int removeOld = host.Requests.IndexOf($"DELETE /containers/{FakeHost.OldID}");
        Assert.True(commit >= 0 && create > commit && start > create && stop > start && removeOld > stop, log);
        // The new container's credentials and the current entrypoint, before anything runs in it.
        Assert.Equal(2, host.Requests.Take(start).Count(r => r == $"PUT /containers/{FakeHost.NewID}/archive"));

        using var body = JsonDocument.Parse(host.CreateBody);
        var root = body.RootElement;
        Assert.Equal($"{ContainerOrchestrator.KeptImageRepository}:{FakeHost.OldID[..12]}", root.GetProperty("Image").GetString());
        Assert.Equal("oldhostname", root.GetProperty("Hostname").GetString());
        Assert.Contains("CUSTOM=kept", root.GetProperty("Env").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(steward, root.GetProperty("Labels").GetProperty(ContainerLabels.StewardID).GetString());
        Assert.Equal(FakeHost.OldID, root.GetProperty("Labels").GetProperty(ContainerLabels.Replaces).GetString());
        var hostConfig = root.GetProperty("HostConfig");
        Assert.Contains(hostConfig.GetProperty("Binds").EnumerateArray(),
            b => b.GetString()!.EndsWith(":/project/.klive/browser-profiles/commander", StringComparison.Ordinal));
        Assert.True(hostConfig.GetProperty("Tmpfs").TryGetProperty("/project/.klive", out _));
        Assert.Equal(ContainerOrchestrator.DesktopNetworkName, hostConfig.GetProperty("NetworkMode").GetString());

        var now = Assert.Single(registry.All());
        Assert.Equal(FakeHost.NewID, now.ContainerID);
        Assert.True(now.Suspended);
        Assert.Equal((1600, 900, "hash", record.LastUsedAt), (now.Width, now.Height, now.ImageContextHash, now.LastUsedAt));
        Assert.Equal(FakeHost.NewID, Assert.Single(new ContainerRegistry(_ => { }, Path.Combine(folder, "registry.json")).All()).ContainerID);

        // The rebuilt desktop is not rebuilt again, and it is the one that wakes up.
        Assert.False(await manager.CoverOneSleepingDesktopAsync(CancellationToken.None));
        await orchestrator.ResumeContainerAsync(now);
        Assert.True(host.Containers[FakeHost.NewID].Running);
        Assert.False(now.Suspended);
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("create")]
    [InlineData("vnc")]
    [InlineData("credentials")]
    public async Task AFailedRebuildLeavesTheOldDesktopRegisteredAndResumable(string failure)
    {
        host.Fail = failure;

        Assert.False(await manager.CoverOneSleepingDesktopAsync(CancellationToken.None));

        Assert.Equal(FakeHost.OldID, Assert.Single(registry.All()).ContainerID);
        Assert.Equal(new[] { FakeHost.OldID }, host.Containers.Keys);
        Assert.Contains(host.Requests, r => r.StartsWith($"DELETE /images/{ContainerOrchestrator.KeptImageRepository}"));
        host.Requests.Clear();
        Assert.False(await manager.CoverOneSleepingDesktopAsync(CancellationToken.None)); // not retried every minute
        Assert.DoesNotContain(host.Requests, r => r.StartsWith("POST /commit"));

        host.Fail = null;
        await orchestrator.ResumeContainerAsync(record);
        Assert.True(host.Containers[FakeHost.OldID].Running);
    }

    [Fact]
    public async Task AnAgentThatWantsTheDesktopDoesNotWaitForItsRebuild()
    {
        host.HoldCommit = true;
        var rebuild = manager.CoverOneSleepingDesktopAsync(CancellationToken.None);
        await host.CommitStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var desktop = await manager.EnsureDesktopAsync(new Steward { StewardID = steward }, "commander", requireVisualReady: false)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(await rebuild);
        Assert.Equal(FakeHost.OldID, desktop.ContainerID);
        Assert.False(desktop.Suspended);
        Assert.DoesNotContain("POST /containers/create", host.Requests);
    }

    [Fact]
    public async Task AnOldDesktopSomeoneElseWokeDuringItsRebuildIsNotReplaced()
    {
        host.OldWakesWhenTheReplacementStops = true;

        Assert.False(await manager.CoverOneSleepingDesktopAsync(CancellationToken.None));

        Assert.Equal(FakeHost.OldID, Assert.Single(registry.All()).ContainerID);
        Assert.Equal(new[] { FakeHost.OldID }, host.Containers.Keys);
        Assert.True(host.Containers[FakeHost.OldID].Running);
    }

    [Fact]
    public async Task AStoppedSupervisorCancelsItsTickAndNeverTouchesADesktopAgain()
    {
        host.HoldCommit = true;
        var tick = manager.SuperviseOnceAsync();
        await host.CommitStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        manager.StopSupervision();

        Assert.True(await manager.WaitForSupervisionTickAsync(TimeSpan.FromSeconds(10)));
        await tick;
        Assert.Equal(FakeHost.OldID, Assert.Single(registry.All()).ContainerID);
        Assert.DoesNotContain("POST /containers/create", host.Requests);

        host.HoldCommit = false;
        lock (host.Requests) host.Requests.Clear();
        manager.StartSupervision(TimeSpan.Zero); // the start-up task of the old service instance, finishing late
        await manager.SuperviseOnceAsync();
        await Task.Delay(300);
        lock (host.Requests) Assert.Empty(host.Requests);
    }

    [Fact]
    public async Task ADesktopIsNotRebuiltWhileEverySlotIsTaken()
    {
        host.MemoryTotal = 2L << 30; // one slot
        registry.Add(new DesktopContainerRecord { ContainerID = "busy", StewardID = "other", AgentID = "worker" });

        Assert.False(await manager.CoverOneSleepingDesktopAsync(CancellationToken.None));

        Assert.DoesNotContain(host.Requests, r => r.StartsWith("POST /commit"));
    }

    // A crash between creating the replacement and removing the old desktop leaves both.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconcileKeepsOnlyTheRegisteredOneOfAHalfFinishedPair(bool swapped)
    {
        host.Containers[FakeHost.NewID] = new FakeHost.Container { Replaces = FakeHost.OldID };
        if (swapped)
            Assert.True(registry.Replace(FakeHost.OldID, new DesktopContainerRecord
                { ContainerID = FakeHost.NewID, StewardID = steward, AgentID = "commander", Suspended = true, LastUsedAt = record.LastUsedAt }));

        await orchestrator.ReconcileAsync();

        string kept = swapped ? FakeHost.NewID : FakeHost.OldID;
        Assert.Equal(kept, Assert.Single(registry.All()).ContainerID);
        Assert.Equal(new[] { kept }, host.Containers.Keys);
    }

    [Fact]
    public async Task ReconcileNeverAdoptsAStaleCopyItCouldNotRemove()
    {
        host.Containers[FakeHost.NewID] = new FakeHost.Container { Replaces = FakeHost.OldID };
        host.Fail = "delete";

        await orchestrator.ReconcileAsync();

        Assert.Equal(FakeHost.OldID, Assert.Single(registry.All()).ContainerID);
        Assert.True(host.Containers.ContainsKey(FakeHost.OldID));
    }

    private sealed class FakeCredentials(HttpMessageHandler handler) : Credentials
    {
        public override bool IsTlsCredentials() => false;
        public override HttpMessageHandler GetHandler(HttpMessageHandler original) { original.Dispose(); return handler; }
    }

    private sealed class FakeHost : HttpMessageHandler
    {
        public sealed class Container
        {
            public bool Running;
            public bool Covered;
            public string? Replaces;
        }

        public const string OldID = "0ld0ld0ld0ld7890123456789012345678901234567890123456789012345678";
        public const string NewID = "4e34e34e34e37890123456789012345678901234567890123456789012345678";
        public readonly ConcurrentDictionary<string, Container> Containers = new() { [OldID] = new Container() };
        public readonly List<string> Requests = new();
        public readonly TaskCompletionSource CommitStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string CreateBody = "";
        public string? Fail;
        public bool HoldCommit;
        public bool OldWakesWhenTheReplacementStops;
        public long MemoryTotal = 8L << 30;
        private readonly string steward;
        private readonly TcpListener vnc = new(IPAddress.Loopback, 0);

        public FakeHost(string steward)
        {
            this.steward = steward;
            vnc.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    try
                    {
                        using var peer = await vnc.AcceptTcpClientAsync();
                        // Docker's port proxy accepts even when nothing inside answers.
                        if (Fail != "vnc") await peer.GetStream().WriteAsync("RFB 003.008\n"u8.ToArray());
                    }
                    catch (ObjectDisposedException) { return; }
                    catch (SocketException) { return; }
                    catch (IOException) { }
                }
            });
        }

        protected override void Dispose(bool disposing) { if (disposing) vnc.Stop(); base.Dispose(disposing); }

        private static HttpResponseMessage Reply(string content, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

        private Dictionary<string, string> Labels(Container c)
        {
            var labels = new Dictionary<string, string>
            {
                [ContainerLabels.Owner] = ContainerLabels.OwnerValue, [ContainerLabels.StewardID] = steward, [ContainerLabels.AgentID] = "commander",
            };
            if (c.Replaces != null) labels[ContainerLabels.Replaces] = c.Replaces;
            return labels;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            int at = new[] { "/containers", "/networks", "/images", "/commit", "/info", "/_ping" }
                .Select(p => path.IndexOf(p, StringComparison.Ordinal)).Where(i => i >= 0).DefaultIfEmpty(0).Min();
            string route = Uri.UnescapeDataString(path[at..]);
            lock (Requests) Requests.Add(request.Method + " " + route);

            if (route == "/info") return Reply(JsonSerializer.Serialize(new { MemTotal = MemoryTotal }));
            if (route == "/networks" || route == "/images/json") return Reply("[]");
            if (route == "/networks/create") return Reply("{\"Id\":\"net1\"}");
            if (route == "/commit")
            {
                CommitStarted.TrySetResult();
                if (HoldCommit) await Task.Delay(Timeout.Infinite, ct);
                return Fail == "commit" ? Reply("{\"message\":\"no space left on device\"}", HttpStatusCode.InternalServerError) : Reply("{\"Id\":\"sha256:1\"}");
            }
            if (route == "/containers/create")
            {
                CreateBody = await request.Content!.ReadAsStringAsync(ct);
                if (Fail == "create") return Reply("{\"message\":\"refused\"}", HttpStatusCode.InternalServerError);
                Containers[NewID] = new Container { Covered = true, Replaces = OldID };
                return Reply($"{{\"Id\":\"{NewID}\"}}", HttpStatusCode.Created);
            }
            if (route == "/containers/json")
                return Reply(JsonSerializer.Serialize(Containers.Select(c => new
                    { Id = c.Key, State = c.Value.Running ? "running" : "exited", Labels = Labels(c.Value) })));
            if (!route.StartsWith("/containers/")) return Reply("[]");

            string id = route.Split('/')[2];
            if (!Containers.TryGetValue(id, out var container)) return Reply("{\"message\":\"no such container\"}", HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Delete)
            {
                if (Fail == "delete") return Reply("{\"message\":\"busy\"}", HttpStatusCode.InternalServerError);
                Containers.TryRemove(id, out _);
            }
            if (route.EndsWith("/archive") && Fail == "credentials") return Reply("{\"message\":\"refused\"}", HttpStatusCode.InternalServerError);
            if (route.EndsWith("/start")) container.Running = true;
            if (route.EndsWith("/stop")) container.Running = false;
            if (route.EndsWith("/stop") && id == NewID && OldWakesWhenTheReplacementStops) Containers[OldID].Running = true;
            if (!route.EndsWith("/json")) return Reply("{}");

            var binds = new List<string> { "C:\\v:/project", "C:\\v\\.klive\\agent-runtime\\commander:/agent-runtime" };
            if (container.Covered) binds.Add("C:\\v\\.klive\\browser-profiles\\commander:/project/.klive/browser-profiles/commander");
            string port = ((IPEndPoint)vnc.LocalEndpoint).Port.ToString();
            return Reply(JsonSerializer.Serialize(new
            {
                Id = id,
                State = new { container.Running },
                Config = new
                {
                    Hostname = "oldhostname",
                    Env = new[] { "OMNIPOTENT_BROWSER_PROFILE=/project/.klive/browser-profiles/commander", "CUSTOM=kept" },
                    Labels = Labels(container),
                },
                HostConfig = new { Binds = binds },
                NetworkSettings = new
                {
                    Networks = new Dictionary<string, object> { [ContainerOrchestrator.DesktopNetworkName] = new { } },
                    Ports = container.Running
                        ? new Dictionary<string, object> { ["5901/tcp"] = new[] { new { HostIp = "127.0.0.1", HostPort = port } } }
                        : new Dictionary<string, object>(),
                },
            }));
        }
    }
}
