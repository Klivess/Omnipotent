using Omnipotent.Logging;
using Omnipotent.Service_Manager;
using Omnipotent.Services.OmniscienceCapture;
using Omnipotent.Services.OmniscienceCapture.Ingest;
using Omnipotent.Services.OmniscienceCapture.Ingest.Discord;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using OmniscienceService = Omnipotent.Services.OmniscienceCapture.OmniscienceCapture;

namespace Omnipotent.Tests.AuditFixes.F6Rest;

/// <summary>A token Discord refuses is tried once, not in a loop, and connections that keep dropping identify more and more slowly.</summary>
public sealed class DiscordGatewayCloseTests : IDisposable
{
    /// <summary>A gateway that says HELLO, waits for IDENTIFY and then closes with the given code (or keeps the connection when null).</summary>
    private sealed class FakeGateway : IDisposable
    {
        private readonly HttpListener listener = new();
        private readonly Func<int, int?> closeWith;
        public ConcurrentQueue<TimeSpan> Identifies { get; } = new();
        public Uri Url { get; }

        public FakeGateway(Func<int, int?> closeWith)
        {
            this.closeWith = closeWith;
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0)) { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
            Url = new Uri($"ws://localhost:{port}/");
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Start();
            _ = Task.Run(async () =>
            {
                try { while (true) { var context = await listener.GetContextAsync(); _ = ServeAsync(context); } }
                catch { }
            });
        }

        private async Task ServeAsync(HttpListenerContext context)
        {
            try
            {
                var ws = (await context.AcceptWebSocketAsync(null)).WebSocket;
                await ws.SendAsync(Encoding.UTF8.GetBytes("{\"op\":10,\"d\":{\"heartbeat_interval\":41250}}"), WebSocketMessageType.Text, true, CancellationToken.None);
                var buffer = new byte[16384];
                while (true)
                {
                    var received = await ws.ReceiveAsync(buffer, CancellationToken.None);
                    if (received.MessageType == WebSocketMessageType.Close) return;
                    if (!Encoding.UTF8.GetString(buffer, 0, received.Count).Contains("\"op\":2,")) continue;
                    Identifies.Enqueue(Stopwatch.GetElapsedTime(0));
                    if (closeWith(Identifies.Count) is { } code) await ws.CloseOutputAsync((WebSocketCloseStatus)code, "because", CancellationToken.None);
                }
            }
            catch { }
        }

        public void Dispose() { try { listener.Close(); } catch { } }
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (int i = 0; i < 300; i++) { if (condition()) return; await Task.Delay(100); }
        Assert.Fail("Never happened: " + what);
    }

    [Theory(Timeout = 60_000)]
    [InlineData(4004)]
    [InlineData(4014)]
    public async Task ACloseThatIsForGood_StopsAfterOneIdentify(int code)
    {
        using var server = new FakeGateway(_ => code);
        var closed = new ConcurrentQueue<int>();
        await using var gateway = new DiscordGateway("t", server.Url) { FirstIdentifyWait = TimeSpan.Zero };
        gateway.OnFatalClose += (c, _) => closed.Enqueue(c);
        await gateway.StartAsync(CancellationToken.None);
        await UntilAsync(() => !closed.IsEmpty, "the close was reported");
        // The client reconnects within a second of an ordinary close, 5 s after a failed one.
        await Task.Delay(7000);
        Assert.Single(server.Identifies);
        Assert.Equal(new[] { code }, closed);
    }

    [Fact(Timeout = 60_000)]
    public async Task ConnectionsThatKeepDropping_IdentifyMoreAndMoreSlowly()
    {
        using var server = new FakeGateway(n => n < 4 ? 1000 : null);
        await using var gateway = new DiscordGateway("t", server.Url) { FirstIdentifyWait = TimeSpan.FromSeconds(1) };
        int fatal = 0;
        gateway.OnFatalClose += (_, _) => fatal++;
        await gateway.StartAsync(CancellationToken.None);
        await UntilAsync(() => server.Identifies.Count >= 4, "a fourth IDENTIFY");
        var at = server.Identifies.ToArray();
        // A little slack: the two sides read the clock at different moments.
        Assert.True(at[1] - at[0] > TimeSpan.FromSeconds(0.9), $"{at[1] - at[0]}");
        Assert.True(at[2] - at[1] > TimeSpan.FromSeconds(1.9), $"{at[2] - at[1]}");
        Assert.True(at[3] - at[2] > TimeSpan.FromSeconds(3.9), $"{at[3] - at[2]}");
        Assert.Equal(0, fatal);
    }

    private readonly string dbPath = Path.Combine(Path.GetTempPath(), "f6_discord_" + Guid.NewGuid().ToString("N") + ".db");

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(dbPath);
        try { File.Delete(dbPath); } catch { }
    }

    private sealed class DiscordRest : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            bool self = request.RequestUri!.AbsolutePath.EndsWith("/users/@me");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(self ? "{\"id\":\"100\",\"username\":\"me\"}" : "[]") });
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task ASourceWhoseTokenDiscordRefuses_IsMarkedUnauthorised_AndStaysSo()
    {
        var db = new OmniscienceDb(dbPath);
        db.Migrate();
        var logger = new OmniLogging();
        Set(typeof(OmniService), logger, "ServiceActive", true);
        var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
        Set(typeof(OmniServiceManager), manager, "logger", logger);
        var service = (OmniscienceService)RuntimeHelpers.GetUninitializedObject(typeof(OmniscienceService));
        Set(typeof(OmniService), service, "serviceManager", manager);

        using var server = new FakeGateway(_ => 4004);
        var http = new HttpClient(new DiscordRest());
        var ingester = new DiscordIngester(service, db, new IngestPipeline(service, db, http), http, new DiscordEventRecorder(service, db))
        {
            CreateGateway = token => new DiscordGateway(token, server.Url),
        };
        await ingester.StartAsync(CancellationToken.None);
        Assert.True((await ingester.AddSourceAsync("a-token", "mine", CancellationToken.None)).ok);

        await UntilAsync(() => ingester.LoadActiveSources().Single().Status == "unauth", "the source was marked");
        await Task.Delay(1000);
        var source = ingester.LoadActiveSources().Single();
        Assert.Equal("unauth", source.Status);
        Assert.Contains("4004", source.LastStatusMessage);
        var listed = Assert.Single(ingester.ListSources()); // the Sources page still shows it, without its token
        Assert.Equal((source.SourceId, "mine", "unauth", (byte[]?)null), (listed.SourceId, listed.Label, listed.Status, listed.TokenEncrypted));
        Assert.False(ingester.IsRunning(source.SourceId));
        Assert.Single(server.Identifies);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ingester.RequestBackfillAsync(source.SourceId, CancellationToken.None));
        await ingester.StopAsync();
    }

    private static void Set(Type type, object target, string name, object value) =>
        type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(target, value);
}
