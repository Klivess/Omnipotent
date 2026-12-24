using System.Net;
using System.Text;
using System.Text.Json;
using Docker.DotNet;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Benchmarks;

/// <summary>
/// Waking an agent's computer through a made-up Docker that takes 5 ms a call. With <paramref name="portMissing"/>
/// Docker already runs it but publishes no port until it is stopped and started, which used to fail after 40 s; the
/// digest then says so and differs from the old one on purpose. Otherwise the digest is the list of Docker calls.
/// </summary>
public sealed class ComputerWakeBenchmark(bool portMissing) : IBenchmark
{
    private static readonly string Id = new('a', 64);
    private FakeDocker docker = null!;
    private DockerClient client = null!;
    private ContainerOrchestrator orchestrator = null!;
    private DesktopContainerRecord record = null!;
    private string outcome = "";

    public string Name => portMissing ? "demiurge/computers/wake-without-port" : "demiurge/computers/wake";
    public string DataSize => "one sleeping computer, 5 ms per Docker call";
    public int WarmIterations => portMissing ? 1 : 100;

    public Task SetupAsync(string workDirectory)
    {
        docker = new FakeDocker();
        client = new DockerClientConfiguration(new Uri("http://localhost"), new FakeCredentials(docker)).CreateClient();
        var registry = new ContainerRegistry(_ => { }, Path.Combine(workDirectory, "registry.json"));
        orchestrator = new ContainerOrchestrator(registry, client);
        record = new DesktopContainerRecord { ContainerID = Id, StewardID = "bench", AgentID = "commander" };
        registry.Add(record);
        return Task.CompletedTask;
    }

    public async Task RunAsync(int iteration)
    {
        docker.Running = portMissing;
        docker.Wired = false;
        docker.StartedAt = DateTime.UtcNow.AddHours(-4).ToString("o");
        lock (docker.Requests) docker.Requests.Clear();
        record.Suspended = true;
        try { await orchestrator.ResumeContainerAsync(record); outcome = "awake"; }
        catch (InvalidOperationException) { outcome = "no screen port"; }
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(
        portMissing ? outcome : outcome + "\n" + string.Join("\n", docker.Requests))));

    public Task CleanupAsync()
    {
        client.Dispose();
        docker.Dispose();
        return Task.CompletedTask;
    }

    private sealed class FakeCredentials(HttpMessageHandler handler) : Credentials
    {
        public override bool IsTlsCredentials() => false;
        public override HttpMessageHandler GetHandler(HttpMessageHandler original) { original.Dispose(); return handler; }
    }

    private sealed class FakeDocker : HttpMessageHandler
    {
        public readonly List<string> Requests = new();
        public bool Running, Wired;
        public string StartedAt = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            lock (Requests) Requests.Add(request.Method + " " + path);
            await Task.Delay(5, ct);
            if (path.EndsWith("/stop")) Running = Wired = false;
            if (path.EndsWith("/start")) { Running = Wired = true; StartedAt = DateTime.UtcNow.ToString("o"); }
            object body = path.EndsWith("/networks") ? Array.Empty<object>()
                : path.EndsWith("/networks/create") ? new { Id = "net1" }
                : !path.EndsWith("/json") ? new { }
                : new
                {
                    Id,
                    State = new { Running, Status = Running ? "running" : "exited", StartedAt },
                    NetworkSettings = new
                    {
                        Networks = new Dictionary<string, object> { [ContainerOrchestrator.DesktopNetworkName] = new { } },
                        Ports = !Wired ? new Dictionary<string, object>() : new()
                        {
                            ["5901/tcp"] = new[] { new { HostIp = "127.0.0.1", HostPort = "45123" } },
                            ["5902/tcp"] = new[] { new { HostIp = "127.0.0.1", HostPort = "45124" } },
                        },
                    },
                };
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        }
    }
}

/// <summary>
/// The readiness check of a running computer whose VNC is gone and whose control program needs 12 s for its first
/// picture. It used to be given up on before that; the digest says whether it was ready, so it differs on purpose.
/// </summary>
public sealed class SlowFirstPictureBenchmark : IBenchmark
{
    private const int Width = 1280, Height = 800;
    private readonly HttpListener control = new();
    private ContainerDesktopManager manager = null!;
    private bool ready;

    public string Name => "demiurge/computers/slow-first-picture";
    public string DataSize => "one running computer, 12 s for a 1280x800 picture";
    public int WarmIterations => 1;

    public Task SetupAsync(string workDirectory)
    {
        ComputerDaemonToken.KeyOverride = () => Encoding.UTF8.GetBytes("benchmark-host-key-0123456789abcd");
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            control.Prefixes.Add($"http://127.0.0.1:{port}/");
            var registry = new ContainerRegistry(_ => { }, Path.Combine(workDirectory, "registry.json"));
            registry.Add(new DesktopContainerRecord { ContainerID = new string('b', 64), StewardID = "bench", AgentID = "commander", VncHostPort = 1, BrowserServiceHostPort = port });
            manager = new ContainerDesktopManager(registry, new ContainerOrchestrator(registry, new DockerClientConfiguration(new Uri("http://127.0.0.1:1")).CreateClient()));
        }
        control.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                HttpListenerContext context;
                try { context = await control.GetContextAsync(); } catch { return; }
                _ = Task.Run(() => AnswerAsync(context));
            }
        });
        return Task.CompletedTask;
    }

    private static async Task AnswerAsync(HttpListenerContext context)
    {
        try
        {
            byte[] body;
            if (context.Request.Url!.AbsolutePath == "/screenshot")
            {
                await Task.Delay(TimeSpan.FromSeconds(12));
                body = new byte[Width * Height * 4];
                context.Response.Headers["X-Image-Width"] = Width.ToString();
                context.Response.Headers["X-Image-Height"] = Height.ToString();
            }
            else body = Encoding.UTF8.GetBytes(context.Request.Url.AbsolutePath == "/health"
                ? "{\"ok\":true,\"protocol\":2,\"components\":{\"display\":true,\"xvfb\":true,\"windowManager\":true,\"panel\":true,\"session\":true,\"desktop\":true},\"tools\":{\"xdotool\":true},\"capabilities\":[\"exec\",\"input\",\"screenshot\"],\"authConfigured\":true}"
                : "{\"exitCode\":0,\"stdout\":\"\",\"stderr\":\"\"}");
            context.Response.ContentLength64 = body.Length;
            await context.Response.OutputStream.WriteAsync(body);
            context.Response.Close();
        }
        catch { } // the client gave up on it
    }

    public async Task RunAsync(int iteration) =>
        ready = (await manager.EnsureDesktopReadyAsync(new Steward { StewardID = "bench" }, "commander", "none")).Ok;

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(ready ? "ready" : "not ready")));

    public Task CleanupAsync()
    {
        control.Close();
        ComputerDaemonToken.KeyOverride = null;
        return Task.CompletedTask;
    }
}
