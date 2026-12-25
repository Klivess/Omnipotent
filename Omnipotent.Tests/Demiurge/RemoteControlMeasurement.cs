using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;
using Xunit.Abstractions;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>
    /// How long Klives waits between moving, clicking or typing and seeing it on a real computer: input and
    /// pictures over real WebSockets, read back from the pictures themselves. Opt-in: set DEMIURGE_MEASURE_CONTROL=1.
    /// Needs the desktop image on this machine; takes about a minute.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public class RemoteControlMeasurement(ITestOutputHelper output)
    {
        private const int Cell = 24;

        /// <summary>A page that writes what reached it into a row near its top, below the bar a browser may show as black and white squares: a 1, a 0 and a 1,
        /// then the pointer's x (11 bits), clicks, keys and wheel turns (8 bits each).</summary>
        private const string Page = """
            <!doctype html><title>t</title><style>body{margin:0;background:#fff;font:15px sans-serif;height:9000px;user-select:none}canvas{position:fixed;left:0;top:120px}p{margin:160px 20px;columns:4}</style>
            <canvas id=c width=1920 height=24></canvas><p id=p></p><script>
            const g=c.getContext('2d');let x=0,k=0,n=0,w=0;p.textContent=Array.from({length:4000},(_,i)=>(i*7919%9973).toString(36)+' lorem').join(' ');
            function draw(){let i=0;const put=(v,b)=>{while(b--){g.fillStyle=v>>b&1?'#fff':'#000';g.fillRect(24*i++,0,24,24)}};put(5,3);put(x,11);put(n&255,8);put(k&255,8);put(w&255,8)}
            onmousemove=e=>{x=e.screenX;draw()};onmousedown=()=>{n++;draw()};onkeydown=e=>{if(e.key!='F11'){k++;scrollTo(0,0);draw()}};onwheel=()=>{w++;draw()};draw()</script>
            """;

        private sealed record Seen(double At, int X, int Clicks, int Keys, int Wheel, int Bytes);

        [Fact]
        public async Task MeasureRemoteControl()
        {
            if (Environment.GetEnvironmentVariable("DEMIURGE_MEASURE_CONTROL") != "1") return;
            // A new desktop image may still be building when the test has ended, and nobody takes its messages then.
            void Log(string message) { try { if (!message.StartsWith("docker build:")) output.WriteLine(message); } catch (InvalidOperationException) { } }
            string dir = Path.Combine(Path.GetTempPath(), "remote-control", Guid.NewGuid().ToString("N"));
            var registry = new ContainerRegistry(Log, Path.Combine(dir, "registry.json"));
            var orchestrator = new ContainerOrchestrator(registry, Log, _ => StewardSettings.Defaults.DesktopImage, StewardContainerConfig.ResolveDockerUri())
            {
                ScriptsDirectory = ContainerDesktopManager.ResolveBuildContextDirectory(), // as on the server: this build's scripts, whatever the image has
            };
            var manager = new ContainerDesktopManager(registry, orchestrator, picturesDirectory: Path.Combine(dir, "screens"));
            var steward = new Steward { StewardID = "control-" + Guid.NewGuid().ToString("N")[..8], Name = "Control" };
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            try
            {
                var ready = await manager.EnsureDesktopReadyAsync(steward, "a0", StewardSettings.Defaults.DesktopImage, limit.Token);
                Assert.True(ready.Ok, ready.Summary);
                string id = registry.ForSteward(steward.StewardID).Single().ContainerID;
                string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(Page));
                await orchestrator.ExecuteDesktopShellAsync(id, $"mkdir -p /tmp/t && cd /tmp/t && echo {encoded} | base64 -d > index.html && (nohup python3 -m http.server 8099 >/dev/null 2>&1 &); sleep 1", "/home/agent", 30, limit.Token);
                await orchestrator.ExecuteDesktopControlAsync(id, ContainerDesktopControlCommand.LaunchBrowser, "http://127.0.0.1:8099/", limit.Token);
                await Task.Delay(1500, limit.Token);
                await orchestrator.ExecuteDesktopShellAsync(id, "DISPLAY=:1 xdotool key F11; sleep 1", "/home/agent", 30, limit.Token);

                foreach (var (link, bitsPerSecond, oneWayMs) in new[] { ("fast link", 0, 0), ("10 Mbit/s, 20 ms away", 10_000_000, 20) })
                {
                    await using var session = await Session.OpenAsync(manager, id, bitsPerSecond, oneWayMs, output);
                    if (await session.UntilAsync(_ => true, limit.Token, 10_000) == null)
                    {
                        string saved = Path.Combine(Path.GetTempPath(), "remote-control-unreadable.jpg");
                        if (session.Unreadable is { } picture) File.WriteAllBytes(saved, picture);
                        Assert.Fail($"The test page was not found in the pictures; see {saved}.");
                    }
                    await session.ClicksAsync(link, 12);
                    await session.MovesAsync(link, TimeSpan.FromSeconds(4));
                    if (bitsPerSecond != 0) continue;
                    for (int i = 0; i < 4; i++)
                    {
                        await session.BurstAsync("scrolling down a page", 60, 16, new { t = "scroll", x = 0.5, y = 0.5, dy = -1, dx = 0 }, s => s.Wheel);
                        await session.SendAsync(new { t = "key", keys = new[] { "right" } }); // back to its top
                    }
                    await session.BurstAsync("a key held for two seconds", 60, 33, new { t = "key", keys = new[] { "right" } }, s => s.Keys);

                    using var working = new CancellationTokenSource();
                    var agent = AgentAsync(await manager.GetAdapterForAgentAsync(steward, "a0", ct: limit.Token), working.Token);
                    await Task.Delay(300);
                    await session.ClicksAsync("while its agent works", 8);
                    working.Cancel();
                    await agent;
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

        /// <summary>An agent at work: it looks, waits and moves, with half a second of thought between.</summary>
        private async Task AgentAsync(ContainerToolAdapter adapter, CancellationToken ct)
        {
            var steps = new[] { ("computer_screenshot", "{}"), ("computer_wait", """{"ms":2500}"""), ("computer_move", """{"x":700,"y":800}""") };
            for (int i = 0; !ct.IsCancellationRequested; i++)
                try
                {
                    var clock = Stopwatch.StartNew();
                    var result = await adapter.ExecuteAsync(steps[i % 3].Item1, steps[i % 3].Item2, ct);
                    output.WriteLine($"   agent {steps[i % 3].Item1} {clock.ElapsedMilliseconds} ms: {result.Text.Split('\n')[0]}");
                    await Task.Delay(500, ct);
                }
                catch (OperationCanceledException) { }
        }

        private sealed class Session : IAsyncDisposable
        {
            private readonly HttpListener listener = new();
            private readonly ClientWebSocket screen = new(), input = new();
            private readonly CancellationTokenSource stop = new();
            private readonly ConcurrentQueue<Seen> seen = new();
            private readonly BlockingCollection<(double At, byte[] Jpeg, Point? Part)> pictures = new();
            private readonly Stopwatch clock = Stopwatch.StartNew();
            private readonly List<Task> running = new();
            private ITestOutputHelper output = null!;
            private volatile Seen? last;
            public byte[]? Unreadable;
            private readonly ConcurrentQueue<double> arrivals = new();

            public static async Task<Session> OpenAsync(ContainerDesktopManager manager, string id, int bitsPerSecond, int oneWayMs, ITestOutputHelper output)
            {
                var s = new Session { output = output };
                int port = FreePort(), front = FreePort();
                s.listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                s.listener.Start();
                s.running.Add(s.ForwardAsync(front, port, bitsPerSecond, oneWayMs));
                async Task<WebSocket> Open(ClientWebSocket client, string path)
                {
                    client.Options.SetRequestHeader("Host", $"127.0.0.1:{port}");
                    var accepted = s.listener.GetContextAsync();
                    var connecting = client.ConnectAsync(new Uri($"ws://127.0.0.1:{front}/{path}"), s.stop.Token);
                    var server = (await (await accepted).AcceptWebSocketAsync(null)).WebSocket;
                    await connecting;
                    return server;
                }
                var screenServer = await Open(s.screen, "screen");
                var inputServer = await Open(s.input, "input");
                s.running.Add(new ScreenStream(manager.ScreenOf(id)!, 20, 60, 1920, output.WriteLine) { Answers = true }.RunAsync(screenServer));
                s.running.Add(ServeInputAsync(manager, id, inputServer, output));
                s.running.Add(Task.Run(s.WatchAsync));
                s.running.Add(Task.Run(s.ReadPictures));
                return s;
            }

            private static Task ServeInputAsync(ContainerDesktopManager manager, string id, WebSocket socket, ITestOutputHelper output)
            {
                var (route, actionGate, _) = manager.GetRemoteControlByContainerID(id)!.Value;
                return new RemoteControlSession(id, actionGate, route, output.WriteLine).RunAsync(socket);
            }

            private static int FreePort()
            {
                using var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                return ((IPEndPoint)probe.LocalEndpoint).Port;
            }

            /// <summary>The way between server and viewer: so many bits a second to the viewer, and a delay both ways.</summary>
            private async Task ForwardAsync(int from, int to, int bitsPerSecond, int oneWayMs)
            {
                using var front = new TcpListener(IPAddress.Loopback, from);
                front.Start();
                var link = new SemaphoreSlim(1, 1);
                double freeAt = 0;
                async Task Pump(NetworkStream source, NetworkStream target, bool limited)
                {
                    var queue = System.Threading.Channels.Channel.CreateBounded<(double Due, byte[] Data)>(limited && bitsPerSecond > 0 ? 16 : 1024);
                    var writing = Task.Run(async () =>
                    {
                        await foreach (var (due, data) in queue.Reader.ReadAllAsync(stop.Token))
                        {
                            double wait = due - clock.Elapsed.TotalMilliseconds;
                            if (wait > 1) await Task.Delay((int)wait, stop.Token);
                            await target.WriteAsync(data, stop.Token);
                        }
                    });
                    try
                    {
                        var buffer = new byte[16 * 1024];
                        int read;
                        while ((read = await source.ReadAsync(buffer, stop.Token)) > 0)
                        {
                            double due = clock.Elapsed.TotalMilliseconds;
                            if (limited && bitsPerSecond > 0)
                            {
                                await link.WaitAsync(stop.Token);
                                due = freeAt = Math.Max(freeAt, due) + read * 8_000.0 / bitsPerSecond;
                                link.Release();
                            }
                            await queue.Writer.WriteAsync((due + oneWayMs, buffer[..read]), stop.Token);
                        }
                    }
                    catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
                    queue.Writer.TryComplete();
                    try { await writing; } catch { }
                    try { target.Socket.Shutdown(SocketShutdown.Send); } catch { }
                }
                try
                {
                    while (true)
                    {
                        var near = await front.AcceptTcpClientAsync(stop.Token);
                        var far = new TcpClient { NoDelay = true };
                        near.NoDelay = true;
                        await far.ConnectAsync("127.0.0.1", to, stop.Token);
                        _ = Pump(far.GetStream(), near.GetStream(), true);
                        _ = Pump(near.GetStream(), far.GetStream(), false);
                    }
                }
                catch (OperationCanceledException) { }
            }

            private async Task WatchAsync()
            {
                var buffer = new byte[4 << 20];
                int length = 0;
                bool live = false;
                Point? part = null;
                try
                {
                    while (true)
                    {
                        var got = await screen.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), stop.Token);
                        if (got.MessageType == WebSocketMessageType.Close) return;
                        length += got.Count;
                        if (!got.EndOfMessage) continue;
                        if (got.MessageType == WebSocketMessageType.Text)
                        {
                            var note = JsonDocument.Parse(buffer.AsMemory(0, length)).RootElement;
                            if (note.TryGetProperty("part", out var at)) part = new Point(at.GetProperty("x").GetInt32(), at.GetProperty("y").GetInt32());
                            else live = note.GetProperty("live").GetBoolean();
                        }
                        else if (live)
                        {
                            pictures.Add((clock.Elapsed.TotalMilliseconds, buffer[..length], part));
                            part = null;
                            await screen.SendAsync("1"u8.ToArray(), WebSocketMessageType.Text, true, stop.Token);
                        }
                        length = 0;
                    }
                }
                catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
                finally { pictures.CompleteAdding(); }
            }

            private void ReadPictures()
            {
                Bitmap? board = null;
                foreach (var (at, jpeg, part) in pictures.GetConsumingEnumerable())
                {
                    using var picture = new Bitmap(new MemoryStream(jpeg));
                    arrivals.Enqueue(at);
                    if (part is null) { board?.Dispose(); board = new Bitmap(picture); }
                    else using (var g = Graphics.FromImage(board!)) g.DrawImage(picture, new Rectangle(part.Value, picture.Size));
                    var bitmap = board!;
                    int cell = 0, row = 120 + Cell / 2;
                    int Take(int bits)
                    {
                        int value = 0;
                        while (bits-- > 0) value = value << 1 | (bitmap.GetPixel(Cell * cell++ + Cell / 2, row).G > 128 ? 1 : 0);
                        return value;
                    }
                    if (Take(3) != 5)
                    {
                        (cell, row) = (0, row + 56); // below the bar about --no-sandbox
                        if (Take(3) != 5) { Unreadable = jpeg; continue; }
                    }
                    var now = new Seen(at, Take(11), Take(8), Take(8), Take(8), jpeg.Length);
                    seen.Enqueue(now);
                    last = now;
                }
            }

            public async Task<Seen?> UntilAsync(Func<Seen, bool> shown, CancellationToken ct, int limitMs = 20_000)
            {
                for (double end = clock.Elapsed.TotalMilliseconds + limitMs; clock.Elapsed.TotalMilliseconds < end; await Task.Delay(4, ct))
                    if (seen.FirstOrDefault(shown) is { } found) return found;
                return null;
            }

            public Task SendAsync(object message) => input.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, stop.Token);

            private static string Words(List<double> ms)
            {
                ms.Sort();
                return ms.Count == 0 ? "nothing arrived" : $"median {ms[ms.Count / 2]:0} ms, 90% within {ms[(int)(ms.Count * 0.9)]:0} ms, worst {ms[^1]:0} ms";
            }

            public async Task ClicksAsync(string what, int count)
            {
                var took = new List<double>();
                int lost = 0;
                for (int i = 0; i < count; i++)
                {
                    await Task.Delay(150 + 37 * (i % 5));
                    int next = ((last?.Clicks ?? 0) + 1) & 255;
                    double sent = clock.Elapsed.TotalMilliseconds;
                    await SendAsync(new { t = "down", x = 0.6, y = 0.6, button = "left" });
                    await SendAsync(new { t = "up", x = 0.6, y = 0.6, button = "left" });
                    if (await UntilAsync(s => s.At >= sent && s.Clicks == next, stop.Token, 8_000) is { } shown)
                    {
                        took.Add(shown.At - sent);
                        if (shown.At - sent > 400) output.WriteLine($"   click {i} took {shown.At - sent:0} ms; pictures until then: {string.Join(", ", seen.Where(s => s.At >= sent && s.At <= shown.At).Select(s => $"{s.Bytes / 1024} KB at {s.At - sent:0}"))}");
                    }
                    else lost++;
                }
                output.WriteLine($"MEASURED {what}: click until it is seen, {Words(took)}{(lost > 0 ? $", {lost} not seen within 8 s" : "")}");
            }

            public async Task MovesAsync(string what, TimeSpan length)
            {
                var sentAt = new double[2048];
                double start = clock.Elapsed.TotalMilliseconds, total = length.TotalMilliseconds, at;
                while ((at = clock.Elapsed.TotalMilliseconds - start) < total)
                {
                    double x = 0.05 + 0.9 * at / total;
                    for (int px = (int)Math.Round(x * 1919), i = px; i >= 0 && sentAt[i] == 0; i--) sentAt[i] = start + at;
                    await SendAsync(new { t = "move", x, y = 0.5 });
                    await Task.Delay(22);
                }
                int final = (int)Math.Round((0.05 + 0.9) * 1919) - 25;
                await UntilAsync(s => s.At > start && s.X >= final, stop.Token);
                var pictures = seen.Where(s => s.At > start + 300 && s.X > 100 && sentAt[s.X] > 0 && s.X < final).ToList();
                output.WriteLine($"MEASURED {what}: pointer behind the mouse, {Words(pictures.Select(s => s.At - sentAt[s.X]).ToList())}; "
                    + $"{pictures.Count / length.TotalSeconds:0.0} pictures a second of {(pictures.Count == 0 ? 0 : pictures.Average(s => s.Bytes) / 1024):0} KB");
            }

            public async Task BurstAsync(string what, int count, int everyMs, object message, Func<Seen, int> counter)
            {
                await Task.Delay(500);
                double start = clock.Elapsed.TotalMilliseconds;
                for (int i = 0; i < count; i++) { await SendAsync(message); await Task.Delay(everyMs); }
                double end = clock.Elapsed.TotalMilliseconds;
                double lastChange = end;
                int value = -1;
                while (clock.Elapsed.TotalMilliseconds < Math.Max(end, lastChange) + 1000 && clock.Elapsed.TotalMilliseconds < end + 15_000)
                {
                    if (last is { } s && counter(s) != value) { value = counter(s); lastChange = s.At; }
                    await Task.Delay(5);
                }
                var pictures = arrivals.Where(at => at > start && at < end).ToList();
                double still = pictures.Prepend(start).Zip(pictures.Append(end), (a, b) => b - a).Max();
                output.WriteLine($"MEASURED {what}: {pictures.Count} pictures in {end - start:0} ms, {still:0} ms the longest without one; "
                    + $"the screen went on for {Math.Max(0, lastChange - end):0} ms after the last of {count} events");
            }

            public async ValueTask DisposeAsync()
            {
                try { await input.CloseAsync(WebSocketCloseStatus.NormalClosure, "", new CancellationTokenSource(2000).Token); } catch { }
                try { await screen.CloseAsync(WebSocketCloseStatus.NormalClosure, "", new CancellationTokenSource(2000).Token); } catch { }
                stop.Cancel();
                await Task.WhenAny(Task.WhenAll(running), Task.Delay(5000));
                listener.Close();
            }
        }
    }
}
