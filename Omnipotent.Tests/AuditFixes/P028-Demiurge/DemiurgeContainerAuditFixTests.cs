using System.Net;
using System.Text;
using Docker.DotNet;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.AuditFixes.P028_Demiurge;

[Collection("DemiurgeSerial")]
public sealed class DemiurgeContainerAuditFixTests
{
    // I0001: a stopped desktop on the default bridge is moved onto the isolated network (created
    // with inter-container traffic off) before it starts again.
    [Fact]
    public async Task ResumingAStoppedBridgeDesktopMovesItOntoTheIsolatedNetworkFirst()
    {
        string folder = Path.Combine(Path.GetTempPath(), "p028-net-" + Guid.NewGuid().ToString("N"));
        try
        {
            var registry = new ContainerRegistry(_ => { }, Path.Combine(folder, "registry.json"));
            var record = new DesktopContainerRecord { ContainerID = FakeDocker.ID, StewardID = "steward", AgentID = "commander", Suspended = true };
            registry.Add(record);
            using var host = new FakeDocker { Running = false };
            using var client = new DockerClientConfiguration(new Uri("http://localhost"), new FakeCredentials(host)).CreateClient();
            var orchestrator = new ContainerOrchestrator(registry, client);

            await orchestrator.ResumeContainerAsync(record);

            int create = host.Requests.FindIndex(r => r == "POST /networks/create");
            int connect = host.Requests.FindIndex(r => r == $"POST /networks/{ContainerOrchestrator.DesktopNetworkName}/connect");
            int disconnect = host.Requests.FindIndex(r => r == "POST /networks/bridge/disconnect");
            int start = host.Requests.FindIndex(r => r.EndsWith("/start"));
            Assert.True(create >= 0 && connect > create && disconnect > connect && start > disconnect, string.Join(", ", host.Requests));
            Assert.Contains("\"com.docker.network.bridge.enable_icc\":\"false\"", host.CreateBody);
            Assert.False(record.Suspended);
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    // I0036: a stopped desktop the registry lost is adopted asleep rather than started.
    [Fact]
    public async Task ReconcileAdoptsAStoppedUntrackedDesktopAsSuspendedWithoutStartingIt()
    {
        string folder = Path.Combine(Path.GetTempPath(), "p028-adopt-" + Guid.NewGuid().ToString("N"));
        try
        {
            var registry = new ContainerRegistry(_ => { }, Path.Combine(folder, "registry.json"));
            using var host = new FakeDocker { Running = false };
            using var client = new DockerClientConfiguration(new Uri("http://localhost"), new FakeCredentials(host)).CreateClient();
            var orchestrator = new ContainerOrchestrator(registry, client);

            await orchestrator.ReconcileAsync();

            var adopted = Assert.Single(registry.All());
            Assert.True(adopted.Suspended);
            Assert.False(host.Running);
            Assert.DoesNotContain(host.Requests, r => r.EndsWith("/start"));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    // I0036: an unreadable registry is copied aside before the first save replaces it.
    [Fact]
    public void CorruptRegistryIsKeptBeforeTheFirstSaveOverwritesIt()
    {
        string folder = Path.Combine(Path.GetTempPath(), "p028-registry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "registry.json");
            File.WriteAllText(path, "[{ torn");
            var registry = new ContainerRegistry(_ => { }, path);
            registry.Add(new DesktopContainerRecord { ContainerID = "abc", StewardID = "s" });

            string kept = Assert.Single(Directory.GetFiles(folder, "registry.json.corrupt-*"));
            Assert.Equal("[{ torn", File.ReadAllText(kept));
            Assert.Contains("\"abc\"", File.ReadAllText(path));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // I0010: the handoff swaps the profile's contents and keeps the directory a desktop bind-mounts.
    [Fact]
    public void ProfileHandoffKeepsTheDestinationDirectoryItself()
    {
        string root = Path.Combine(Path.GetTempPath(), "p028-handoff-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(root, "source");
        string destination = Path.Combine(root, "destination");
        try
        {
            Directory.CreateDirectory(Path.Combine(source, "Default"));
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(source, "Default", "Cookies"), "new");
            File.WriteAllText(Path.Combine(destination, "old"), "old");
            var marker = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Directory.SetCreationTimeUtc(destination, marker);

            BrowserProfileHandoff.Copy(source, destination);

            Assert.Equal(marker, Directory.GetCreationTimeUtc(destination));
            Assert.Equal("new", File.ReadAllText(Path.Combine(destination, "Default", "Cookies")));
            Assert.False(File.Exists(Path.Combine(destination, "old")));
            Assert.Equal(new[] { "destination", "source" }, Directory.GetDirectories(root).Select(Path.GetFileName).OrderBy(n => n).ToArray());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void BrowserProfilePathInsideTheDesktopIsUnchanged()
    {
        Assert.Contains("OMNIPOTENT_BROWSER_PROFILE=/project/.klive/browser-profiles/worker_1",
            ContainerOrchestrator.BuildContainerEnv(1920, 1080, "worker_1", "steward"));
    }

    // I0032: typing and key repeats count toward the /input deadline, and long text is split.
    [Fact]
    public void InputDeadlineCountsTypingAndLongTextIsSplitIntoBoundedChunks()
    {
        string text = new string('a', 2500);
        var events = new List<DesktopInputEvent> { DesktopInputEvent.Type(text, 18) };
        Assert.True(ComputerDaemonClient.InputDeadline(events) > TimeSpan.FromSeconds(75));
        Assert.Equal(TimeSpan.FromSeconds(30), ComputerDaemonClient.InputDeadline(new List<DesktopInputEvent> { DesktopInputEvent.Move(1, 1) }));

        var split = ComputerDaemonClient.SplitLongTyping(new List<DesktopInputEvent> { DesktopInputEvent.Type(new string('b', 10_000), 18) });
        Assert.True(split.Count > 1);
        Assert.Equal(new string('b', 10_000), string.Concat(split.Select(e => e.Text)));
        Assert.All(split, e => Assert.True(e.Text!.Length * 21 <= 60_000 + 21));

        string emoji = string.Concat(Enumerable.Repeat("\U0001F600", 3000));
        var pairs = ComputerDaemonClient.SplitLongTyping(new List<DesktopInputEvent> { DesktopInputEvent.Type(emoji, 18) });
        Assert.Equal(emoji, string.Concat(pairs.Select(e => e.Text)));
        Assert.All(pairs, e => Assert.False(char.IsHighSurrogate(e.Text![^1])));
    }

    // I0034: only a real listing can authorise shutting the whole WSL VM down.
    [Theory]
    [InlineData("  NAME STATE VERSION\n* docker-desktop Running 2\n", true)]
    [InlineData("Timed out after 20s.", false)]
    [InlineData("", false)]
    public void WslListingIsRecognisedOnlyWhenItHasDistroRows(string output, bool listing)
        => Assert.Equal(listing, ContainerDependencyBootstrapper.IsDistroListing(output));

    // I0039: per-axis bounds, clamped as documented.
    [Theory]
    [InlineData("500", 640, 3840, 640)]
    [InlineData("5000", 640, 3840, 3840)]
    [InlineData("3500", 480, 2160, 2160)]
    [InlineData("1440", 480, 2160, 1440)]
    [InlineData("wide", 480, 2160, 1080)]
    public void DesktopDimensionIsClampedPerAxis(string value, int min, int max, int expected)
        => Assert.Equal(expected, StewardContainerConfig.ClampDimension(value, 1080, min, max));

    // I0012: the time declared for typing covers what the planner really takes, also for the slowest
    // persona, and it is restated key by key so it cannot run out while keys are still going in.
    [Fact]
    public async Task DeclaredTypingTimeCoversThePlanOfASlowPersona()
    {
        var profile = SlowPersona(out _);
        string text = LongPost(1600);
        long planned = HumanInputPlanner.PlanTyping(text, profile, new Random(profile.LiveSeed))
            .Sum(s => (long)s.PreDelayMs + s.HoldMs + (s.ThenBackspace ? 70 + 160 + 55 : 0));
        Assert.True(planned > text.Length * 300L + 60_000, $"the flat 300 ms estimate would have covered {planned} ms");

        using var stop = new CancellationTokenSource();
        TimeSpan? declared = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new HumanizedInput(new VncTransport("127.0.0.1", 1, _ => { }), profile)
            .TypeTextAsync(text, stop.Token, left => { declared ??= left; stop.Cancel(); }));
        Assert.True(declared >= TimeSpan.FromMilliseconds(planned), $"declared {declared}, planned {planned} ms");
    }

    [Fact]
    public async Task TypingRestatesItsRemainingTimeBeforeEveryKey()
    {
        using var daemon = new Omnipotent.Tests.Demiurge.ComputerDaemonTests.FakeDaemon();
        var input = new DaemonDesktopInput(new ComputerDaemonClient("127.0.0.1", daemon.Port, "p028-typing"), 1280, 800);
        var left = new List<TimeSpan>();
        await new HumanizedInput(input, HumanInputProfile.Test()).TypeTextAsync("hello there", CancellationToken.None, left.Add);
        Assert.True(left.Count >= 11);
        Assert.Equal(left.OrderByDescending(t => t), left);
        Assert.True(left[^1] > TimeSpan.Zero);
    }

    [Fact]
    public async Task AQueuedAgentIsToldBusyWhileASlowPersonaTypesALongText()
    {
        SlowPersona(out string container);
        using var daemon = new Omnipotent.Tests.Demiurge.ComputerDaemonTests.FakeDaemon();
        using var transport = new VncTransport("127.0.0.1", 1, _ => { });
        var gate = new SemaphoreSlim(1, 1);
        ContainerToolAdapter Adapter(string agent) => new(transport, container, agent, gate, browserServiceHostPort: daemon.Port,
            desktopWidth: 1280, desktopHeight: 800);
        using var stop = new CancellationTokenSource();
        var typing = Adapter("a").ExecuteAsync("computer_type",
            System.Text.Json.JsonSerializer.Serialize(new { text = LongPost(1600), force = true }), stop.Token);
        for (int i = 0; i < 200 && daemon.InputCalls < 3; i++) await Task.Delay(50);
        Assert.True(daemon.InputCalls >= 3);

        var queued = await Adapter("b").ExecuteAsync("computer_click", "{\"x\":10,\"y\":10}").WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(ContainerToolAdapter.ContainerToolFailureKind.Contention, queued.FailureKind);
        Assert.Contains("busy, not wedged", queued.Text);
        stop.Cancel();
        try { await typing; } catch (OperationCanceledException) { }
    }

    /// <summary>The first persona at the slow end (42-43 wpm) of the range desktops get.</summary>
    private static HumanInputProfile SlowPersona(out string container)
    {
        for (int i = 0; ; i++)
        {
            var profile = HumanInputProfile.ForSeed(container = "p028-slow-" + i, intensityOverride: 1.0);
            if (profile.TypingWpm < 43) return profile;
        }
    }

    private static string LongPost(int length) =>
        string.Concat(Enumerable.Repeat("We shipped the new release today, and it works well. ", length / 50 + 1))[..length];

    // I0038: masking happens before a line is cut short or JSON-escaped, both of which change the secret.
    [Fact]
    public void ScreenTextIsMaskedBeforeItIsCutOrEscaped()
    {
        string container = "p028-ocr-" + Guid.NewGuid().ToString("N");
        string password = "pa+ss&w'ord<9>";
        string key = "sk-" + string.Concat(Enumerable.Repeat("A1b2C3d4", 20));
        using var transport = new VncTransport("127.0.0.1", 1, _ => { });
        var adapter = new ContainerToolAdapter(transport, container, "agent", new SemaphoreSlim(1, 1));
        SecretEchoScrubber.Remember(container, new[] { password, key });
        try
        {
            string line = System.Text.Json.JsonSerializer.Serialize(adapter.ScrubbedOcrText($"Password: {password}", 500));
            Assert.DoesNotContain("ss\\u0026w", line);
            Assert.Contains("secret", line);

            string match = adapter.ScrubbedOcrText($"Key {key} copied", 120);
            Assert.DoesNotContain("sk-A1b2", match);
            Assert.Contains("copied", match);
        }
        finally { SecretEchoScrubber.ForgetForTests(container); }
    }

    [Fact]
    public async Task WindowTitlesAreMaskedBeforeTheListIsCut()
    {
        string container = "p028-windows-" + Guid.NewGuid().ToString("N");
        string key = "sk-" + string.Concat(Enumerable.Repeat("A1b2C3d4", 20));
        using var transport = new VncTransport("127.0.0.1", 1, _ => { });
        var adapter = new ContainerToolAdapter(transport, container, "agent", new SemaphoreSlim(1, 1),
            terminalAsync: (_, _, _, _) => Task.FromResult(new ContainerShellResult(0, new string('x', 15_850) + key, "", false, false)));
        SecretEchoScrubber.Remember(container, new[] { key });
        try
        {
            var state = await adapter.ExecuteAsync("computer_window_state", "{}");
            Assert.True(state.Success, state.Text);
            Assert.DoesNotContain("sk-A1", state.Text);
        }
        finally { SecretEchoScrubber.ForgetForTests(container); }
    }

    private sealed class FakeCredentials(HttpMessageHandler handler) : Credentials
    {
        public override bool IsTlsCredentials() => false;
        public override HttpMessageHandler GetHandler(HttpMessageHandler original) { original.Dispose(); return handler; }
    }

    private sealed class FakeDocker : HttpMessageHandler
    {
        public const string ID = "abcdef7890123456789012345678901234567890123456789012345678901234";
        public bool Running = true;
        public bool OnIsolatedNetwork;
        public string CreateBody = "";
        public List<string> Requests = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            int version = path.IndexOf("/networks", StringComparison.Ordinal) is var n and >= 0 ? n
                : path.IndexOf("/containers", StringComparison.Ordinal);
            string route = version >= 0 ? path[version..] : path;
            Requests.Add(request.Method + " " + route);
            string content = "{}";
            if (route.EndsWith("/stop")) Running = false;
            if (route.EndsWith("/start")) Running = true;
            if (route == "/networks" && request.Method == HttpMethod.Get) content = "[]";
            else if (route == "/networks/create")
            {
                CreateBody = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
                content = "{\"Id\":\"net1\"}";
            }
            else if (route.EndsWith("/connect")) OnIsolatedNetwork = true;
            else if (route == "/containers/json")
            {
                content = System.Text.Json.JsonSerializer.Serialize(new[] { new { Id = ID, State = Running ? "running" : "exited", Labels = new Dictionary<string, string>
                    { [ContainerLabels.Owner] = ContainerLabels.OwnerValue, [ContainerLabels.StewardID] = "steward", [ContainerLabels.AgentID] = "commander" } } });
            }
            else if (route.EndsWith("/json"))
            {
                var networks = new Dictionary<string, object> { ["bridge"] = new { } };
                if (OnIsolatedNetwork) networks[ContainerOrchestrator.DesktopNetworkName] = new { };
                content = System.Text.Json.JsonSerializer.Serialize(new
                {
                    Id = ID, State = new { Running },
                    NetworkSettings = new
                    {
                        Networks = networks,
                        Ports = Running
                            ? new Dictionary<string, object> { ["5901/tcp"] = new[] { new { HostIp = "127.0.0.1", HostPort = "45123" } },
                                ["5902/tcp"] = new[] { new { HostIp = "127.0.0.1", HostPort = "45124" } } }
                            : new Dictionary<string, object>(),
                    },
                });
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
        }
    }
}
