using System.Diagnostics;
using System.Formats.Tar;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Docker.DotNet;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;
using Omnipotent.Tests.Demiurge;

namespace Omnipotent.Tests.AuditFixes.R06_DemiurgeDesktops
{
    [Collection("DemiurgeSerial")]
    public sealed class DesktopCredentialAndReleaseTests : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "r06-" + Guid.NewGuid().ToString("N"));
        private readonly string steward = "r06" + Guid.NewGuid().ToString("N");

        public DesktopCredentialAndReleaseTests()
        {
            ComputerDaemonToken.KeyOverride = () => Encoding.UTF8.GetBytes("unit-test-host-key-0123456789abcd");
            ComputerDaemonClient.ResetForTests();
            BrowserServiceClient.ResetRejectionsForTests();
        }

        public void Dispose()
        {
            ComputerDaemonToken.KeyOverride = null;
            ComputerDaemonClient.ResetForTests();
            BrowserServiceClient.ResetRejectionsForTests();
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }

        private ContainerRegistry Registry(params DesktopContainerRecord[] records)
        {
            var registry = new ContainerRegistry(_ => { }, Path.Combine(folder, "registry.json"));
            foreach (var record in records) registry.Add(record);
            return registry;
        }

        private static ContainerOrchestrator Orchestrator(ContainerRegistry registry, HttpMessageHandler? docker = null) => new(registry,
            docker == null
                ? new DockerClientConfiguration(new Uri("http://127.0.0.1:1"), defaultTimeout: TimeSpan.FromSeconds(2)).CreateClient()
                : new DockerClientConfiguration(new Uri("http://localhost"), new FakeCredentials(docker)).CreateClient());

        // ── I0014 ──

        [Fact]
        public async Task TheEndOfAWake_ReleasesWhatTheDaemonRouteStillHolds_OnThatAgentsDesktopsOnly()
        {
            using var own = new ComputerDaemonTests.FakeDaemon();
            using var shared = new ComputerDaemonTests.FakeDaemon();
            using var peer = new ComputerDaemonTests.FakeDaemon();
            var desktops = new[] { ("own", own, "commander"), ("shared", shared, null), ("peer", peer, "worker") }
                .Select(d => (ID: steward + d.Item1, Daemon: d.Item2, Agent: (string?)d.Item3)).ToArray();
            var registry = Registry(desktops.Select(d => new DesktopContainerRecord
                { ContainerID = d.ID, StewardID = steward, AgentID = d.Agent, BrowserServiceHostPort = d.Daemon.Port }).ToArray());
            var manager = new ContainerDesktopManager(registry, Orchestrator(registry));
            foreach (var (id, daemon, _) in desktops)
            {
                using var transport = new VncTransport("127.0.0.1", 1, _ => { }); // VNC is down
                var adapter = new ContainerToolAdapter(transport, id, "commander", new SemaphoreSlim(1, 1),
                    browserServiceHostPort: daemon.Port, desktopWidth: 1280, desktopHeight: 800);
                var held = await adapter.ExecuteAsync("computer_key_down", "{\"key\":\"w\"}");
                Assert.True(held.Success, held.Text);
            }
            static int Releases(ComputerDaemonTests.FakeDaemon daemon) =>
                daemon.InputEvents.Count(e => e.Contains("\"keyup\"", StringComparison.Ordinal) && e.Contains("\"w\"", StringComparison.Ordinal));
            Assert.All(desktops, d => Assert.Equal(0, Releases(d.Daemon)));

            await manager.ReleaseAgentInputsAsync(steward, "commander");
            Assert.Equal((1, 1, 0), (Releases(own), Releases(shared), Releases(peer)));

            // Nothing is held any more, so the next wake's end sends nothing.
            int calls = own.InputCalls;
            await manager.ReleaseAgentInputsAsync(steward, "commander");
            Assert.Equal(calls, own.InputCalls);
        }

        [Fact]
        public async Task AReleaseTheDaemonDidNotTake_IsTriedAgain()
        {
            using var daemon = new ComputerDaemonTests.FakeDaemon();
            var dead = new DaemonDesktopInput(new ComputerDaemonClient("127.0.0.1", 1, "gone"), 1280, 800);
            Assert.False(dead.Reaches(new ComputerDaemonClient("127.0.0.1", daemon.Port, "gone")));

            var refusing = new ComputerDaemonTests.FakeDaemon();
            var route = new DaemonDesktopInput(new ComputerDaemonClient("127.0.0.1", refusing.Port, "c"), 1280, 800);
            await route.KeyDownAsync("w");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await route.ReleaseAllAsync(cancelled.Token);
            int before = refusing.InputCalls;
            await route.ReleaseHeldAsync();
            Assert.Equal(before + 1, refusing.InputCalls);
            refusing.Dispose();
        }

        // ── I0001 ──

        [Fact]
        public async Task CredentialsAreWrittenTogether_AndEachDesktopHasItsOwn()
        {
            var docker = new ArchiveHost();
            await Orchestrator(Registry(), docker).DeliverComputerTokenAsync("c1");

            var (path, files) = Assert.Single(docker.Archives);
            Assert.Equal("/etc", path);
            Assert.Equal(ComputerDaemonToken.For("c1") + "\n", files["klive-computerd.token"]);
            Assert.Equal(ComputerDaemonToken.VncPasswordFor("c1") + "\n", files["klive-vnc.passwd"]);
            Assert.Equal(8, ComputerDaemonToken.VncPasswordFor("c1").Length);
            Assert.NotEqual(ComputerDaemonToken.VncPasswordFor("c1"), ComputerDaemonToken.VncPasswordFor("c2"));
        }

        [PythonFact]
        public async Task TheRealBrowserService_RequiresTheTokenOnRun_AndTakesOurs()
        {
            const string id = "r06-run-container";
            int port = FreePort();
            var start = new ProcessStartInfo(PythonFactAttribute.Interpreter, $"-I \"{Containers("browser-service.py")}\"") { UseShellExecute = false, CreateNoWindow = true };
            start.Environment["KLIVE_BROWSER_SERVICE_PORT"] = port.ToString();
            start.Environment["KLIVE_COMPUTERD_TOKEN"] = ComputerDaemonToken.For(id);
            start.Environment["KLIVE_COMPUTERD_TOKEN_FILE"] = Path.Combine(folder, "none");
            start.Environment["KLIVE_CDP_ROOT"] = "http://127.0.0.1:1";
            using var service = Process.Start(start)!;
            try
            {
                var daemon = new ComputerDaemonClient("127.0.0.1", port, id);
                for (int i = 0; i < 100 && await daemon.HealthAsync(CancellationToken.None, fresh: true) == null; i++) await Task.Delay(100);
                using var http = new HttpClient();
                // Without the token even a malformed request learns nothing but 401.
                Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync($"http://127.0.0.1:{port}/run", new { mode = "exec" })).StatusCode);

                Assert.Null(await new BrowserServiceClient("127.0.0.1", port, "another").RunAsync("tabs", "", null, 5, CancellationToken.None));
                var parked = new BrowserServiceClient("127.0.0.1", port, id);
                Assert.Null(await parked.RunAsync("tabs", "", null, 5, CancellationToken.None)); // still backing off
                daemon.Forget(); // the token was just delivered
                Assert.NotNull(await parked.RunAsync("tabs", "", null, 20, CancellationToken.None));
            }
            finally { try { service.Kill(entireProcessTree: true); } catch { } }
        }

        [Fact]
        public void TheEntrypoint_AsksForThePasswordOnlyWhenItHasOne()
        {
            string script = File.ReadAllText(Containers("desktop-entrypoint.sh"));
            Assert.Contains("[ -s /etc/klive-vnc.passwd ]", script);
            Assert.Contains("-passwdfile read:/etc/klive-vnc.passwd", script);
            Assert.Contains("\"${VNC_AUTH[@]}\"", script);
            Assert.DoesNotContain("-forever -nopw", script);
        }

        private static string Containers(string file) => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "Omnipotent", "Services", "Demiurge", "Containers", file));

        private static int FreePort()
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        private sealed class FakeCredentials(HttpMessageHandler handler) : Credentials
        {
            public override bool IsTlsCredentials() => false;
            public override HttpMessageHandler GetHandler(HttpMessageHandler original) { original.Dispose(); return handler; }
        }

        private sealed class ArchiveHost : HttpMessageHandler
        {
            public readonly List<(string Path, Dictionary<string, string> Files)> Archives = new();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/archive"))
                {
                    var files = new Dictionary<string, string>();
                    using var tar = new TarReader(new MemoryStream(await request.Content!.ReadAsByteArrayAsync(ct)));
                    while (tar.GetNextEntry(copyData: true) is { } entry)
                        files[entry.Name] = await new StreamReader(entry.DataStream!).ReadToEndAsync(ct);
                    string query = Uri.UnescapeDataString(request.RequestUri.Query);
                    lock (Archives) Archives.Add((query.Split("path=")[1].Split('&')[0], files));
                }
                return new(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            }
        }
    }
}
