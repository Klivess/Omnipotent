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
            Assert.All(desktops, d => Assert.Equal(0, Releases(d.Daemon)));

            await manager.ReleaseAgentInputsAsync(steward, "commander");
            Assert.Equal((1, 1, 0), (Releases(own), Releases(shared), Releases(peer)));

            // Nothing is held any more, so the next wake's end sends nothing.
            int calls = own.InputCalls;
            await manager.ReleaseAgentInputsAsync(steward, "commander");
            Assert.Equal(calls, own.InputCalls);
        }

        private static int Releases(ComputerDaemonTests.FakeDaemon daemon)
        {
            lock (daemon.InputEvents)
                return daemon.InputEvents.Count(e => e.Contains("\"keyup\"", StringComparison.Ordinal) && e.Contains("\"w\"", StringComparison.Ordinal));
        }

        [Fact]
        public async Task ReleaseAll_AfterVncCameBack_ReleasesWhatTheDaemonRoutePressed()
        {
            using var daemon = new ComputerDaemonTests.FakeDaemon();
            int vncPort = FreePort();
            using var transport = new VncTransport("127.0.0.1", vncPort, _ => { });
            var adapter = new ContainerToolAdapter(transport, steward + "back", "commander", new SemaphoreSlim(1, 1),
                browserServiceHostPort: daemon.Port, desktopWidth: 1280, desktopHeight: 800);
            var held = await adapter.ExecuteAsync("computer_key_down", "{\"key\":\"w\"}"); // VNC is down
            Assert.True(held.Success, held.Text);
            Assert.Equal((1, 0), (daemon.InputCalls, Releases(daemon)));

            using var vnc = new TcpListener(IPAddress.Loopback, vncPort);
            vnc.Start();
            var server = ServeVncAsync(vnc);
            await transport.ConnectAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
            Assert.True(transport.Connected);
            var released = await adapter.ExecuteAsync("computer_release_all", "{}");
            Assert.True(released.Success, released.Text);
            Assert.Equal(1, Releases(daemon));

            transport.Dispose();
            await server;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task WhatVncPressedBeforeItDropped_IsReleasedThroughTheDaemon(bool endOfWake)
        {
            using var daemon = new ComputerDaemonTests.FakeDaemon();
            using var vnc = new TcpListener(IPAddress.Loopback, 0);
            vnc.Start();
            var drop = new TaskCompletionSource();
            var server = ServeVncAsync(vnc, drop.Task);
            string id = steward + "drop" + endOfWake;
            var registry = Registry(new DesktopContainerRecord
            {
                ContainerID = id, StewardID = steward, AgentID = "commander", BrowserServiceHostPort = daemon.Port,
                VncHostPort = ((IPEndPoint)vnc.LocalEndpoint).Port,
            });
            var manager = new ContainerDesktopManager(registry, Orchestrator(registry));
            using var transport = manager.GetTransportByContainerID(id)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await transport.KeyDownAsync("w", timeout.Token);
            await transport.KeyDownAsync("pagedown", timeout.Token);
            await transport.MouseDownAsync(10, 10, 3, timeout.Token);
            Assert.True(transport.HoldsInput);

            vnc.Stop(); // nothing answers a reconnect
            drop.SetResult();
            await server;
            while (transport.Connected) await Task.Delay(20, timeout.Token);

            var adapter = new ContainerToolAdapter(transport, id, "commander", new SemaphoreSlim(1, 1),
                browserServiceHostPort: daemon.Port, desktopWidth: 1280, desktopHeight: 800);
            async Task<string> Release()
            {
                if (endOfWake) { await manager.ReleaseAgentInputsAsync(steward, "commander"); return ""; }
                var result = await adapter.ExecuteAsync("computer_release_all", "{}");
                Assert.True(result.Success, result.Text);
                return result.Text;
            }

            // Unconfirmed: kept for the next release, and the agent is not told it is up.
            daemon.DropInput = true;
            string text = await Release();
            Assert.True(transport.HoldsInput);
            if (!endOfWake) Assert.Contains("did not confirm", text);
            daemon.DropInput = false;
            lock (daemon.InputEvents) daemon.InputEvents.Clear();

            text = await Release();
            Assert.False(transport.HoldsInput);
            if (!endOfWake) Assert.Contains("Released all held inputs", text);
            Assert.Equal(1, Releases(daemon));
            lock (daemon.InputEvents)
            {
                Assert.Single(daemon.InputEvents, e => e.Contains("\"keyup\"") && e.Contains("\"pagedown\""));
                Assert.Single(daemon.InputEvents, e => e.Contains("\"up\"") && e.Contains("\"b\":3"));
            }

            if (!endOfWake) return;
            int calls = daemon.InputCalls;
            await Release();
            Assert.Equal(calls, daemon.InputCalls); // nothing is held any more
        }

        [Fact]
        public async Task ScrollingOverVnc_PressesAndReleasesTheWheelForEveryNotch()
        {
            using var vnc = new TcpListener(IPAddress.Loopback, 0);
            vnc.Start();
            var received = new MemoryStream();
            var server = ServeVncAsync(vnc, received: received);
            using (var transport = new VncTransport("127.0.0.1", ((IPEndPoint)vnc.LocalEndpoint).Port, _ => { }))
            {
                await transport.ScrollAsync(10, 10, -2, 0);
                Assert.False(transport.HoldsInput);
            }
            await server;
            // After SetPixelFormat (20 bytes) and SetEncodings (8), four 6-byte pointer events; byte 1 is the mask.
            byte[] bytes = received.ToArray();
            Assert.Equal(28 + 4 * 6, bytes.Length);
            Assert.Equal(new byte[] { 16, 0, 16, 0 }, Enumerable.Range(0, 4).Select(i => bytes[28 + i * 6 + 1]));
        }

        [Fact]
        public void EveryKeyVncCanHold_HasANameThatMeansTheSameKey()
        {
            foreach (string key in new[] { "enter", "tab", "escape", "backspace", "delete", "insert", "home", "end", "pageup", "pagedown",
                "left", "right", "up", "down", "shift", "ctrl", "alt", "super", "space", "f1", "f12", "a", "7", "/", "!", "\u00e9", "\u20ac" })
                Assert.Equal(key, VncKeysyms.ToName(VncKeysyms.FromName(key)!.Value));
            Assert.Equal("W", VncKeysyms.ToName('W'));
            Assert.Null(VncKeysyms.ToName(0x0100D83D)); // half a surrogate pair is no key
        }

        private static async Task ServeVncAsync(TcpListener listener, Task? drop = null, MemoryStream? received = null)
        {
            using var client = await listener.AcceptTcpClientAsync();
            await using var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n"));
            await stream.ReadExactlyAsync(new byte[12]);
            await stream.WriteAsync(new byte[] { 1, 1 });
            await stream.ReadExactlyAsync(new byte[1]);
            await stream.WriteAsync(new byte[4]);
            await stream.ReadExactlyAsync(new byte[1]);
            // 1280x800, 32 bits per pixel, depth 24, true colour, no name.
            byte[] init = new byte[24];
            (init[0], init[1], init[2], init[3], init[4], init[5], init[7]) = (5, 0, 3, 32, 32, 24, 1);
            await stream.WriteAsync(init);
            var sink = new byte[256];
            try
            {
                while (true)
                {
                    var read = stream.ReadAsync(sink).AsTask();
                    if (drop != null && await Task.WhenAny(read, drop) == drop) { _ = read.ContinueWith(t => t.Exception); return; }
                    int count = await read;
                    if (count == 0) return;
                    received?.Write(sink, 0, count);
                }
            }
            catch (IOException) { }
        }

        [Fact]
        public async Task APressTheDaemonNeverConfirmed_IsReleased_AndARefusedOneIsNot()
        {
            using var daemon = new ComputerDaemonTests.FakeDaemon { DropInput = true };
            var route = new DaemonDesktopInput(new ComputerDaemonClient("127.0.0.1", daemon.Port, "unconfirmed"), 1280, 800);
            var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => route.KeyDownAsync("w"));
            Assert.Contains("may have been applied", error.Message);
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => route.MouseDownAsync(5, 5, 3));
            daemon.DropInput = false;
            await route.ReleaseHeldAsync();
            Assert.Equal(1, Releases(daemon));
            Assert.Contains("\"up\"", daemon.InputEvents[^1]);

            foreach (int status in new[] { 400, 503 })
            {
                using var refusing = new ComputerDaemonTests.FakeDaemon { RefuseInput = status };
                var refused = new DaemonDesktopInput(new ComputerDaemonClient("127.0.0.1", refusing.Port, "refused" + status), 1280, 800);
                await Assert.ThrowsAnyAsync<InvalidOperationException>(() => refused.KeyDownAsync("w"));
                await refused.ReleaseHeldAsync();
                Assert.Equal(1, refusing.InputCalls);
            }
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
