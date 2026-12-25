using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>What a viewer of an agent computer gets, over a real WebSocket.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public class ScreenStreamTests
    {
        private static readonly byte[] Stored = { 1, 1, 1 }, Inside = { 2, 2, 2 };

        private sealed class Source : IScreenSource
        {
            public ScreenPicture? Last { get; set; }
            public ScreenState State { get; set; } = ScreenState.Awake;
            public bool VncConnected { get; set; }
            public Func<Task<(byte[], int, int, long)>> Vnc = () => new TaskCompletionSource<(byte[], int, int, long)>().Task;
            public Func<CancellationToken, Task<byte[]?>> FromInside = _ => Task.FromResult<byte[]?>(Inside);
            public int InsideAsked, VncAsked;
            public Task<(byte[] Bgra, int Width, int Height, long Version)> OverVncAsync() { Interlocked.Increment(ref VncAsked); return Vnc(); }
            public Task<byte[]?> FromInsideAsync(int quality, int maxWidth, CancellationToken ct) { Interlocked.Increment(ref InsideAsked); return FromInside(ct); }
            public void Keep(byte[] jpeg) => Last = new ScreenPicture(jpeg, DateTime.UtcNow);
        }

        /// <summary>One viewer of one stream, over HttpListener as in KliveAPI.</summary>
        internal sealed class Viewer : IAsyncDisposable
        {
            private readonly HttpListener listener = new();
            private readonly CancellationTokenSource limit = new(TimeSpan.FromSeconds(20));
            public readonly ClientWebSocket Socket = new();
            public Task Stream = Task.CompletedTask;
            public readonly Stopwatch Open = new();

            internal static async Task<Viewer> OpenAsync(IScreenSource source, int fps = 12, bool answers = false)
            {
                var viewer = new Viewer();
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                int port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                viewer.listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                viewer.listener.Start();
                var accepted = viewer.listener.GetContextAsync();
                var connected = viewer.Socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/"), viewer.limit.Token);
                var server = (await (await accepted).AcceptWebSocketAsync(null)).WebSocket;
                await connected;
                viewer.Open.Start();
                viewer.Stream = new ScreenStream(source, fps, 60, 1280, _ => { }) { Answers = answers }.RunAsync(server);
                return viewer;
            }

            /// <summary>The next message: a note, or a picture.</summary>
            public async Task<(JsonElement? Note, byte[]? Picture)> NextAsync()
            {
                var buffer = new byte[1 << 20];
                int length = 0;
                while (true)
                {
                    var got = await Socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), limit.Token);
                    if (got.MessageType == WebSocketMessageType.Close) throw new EndOfStreamException();
                    length += got.Count;
                    if (!got.EndOfMessage) continue;
                    return got.MessageType == WebSocketMessageType.Text
                        ? (JsonSerializer.Deserialize<JsonElement>(Encoding.UTF8.GetString(buffer, 0, length)), null)
                        : (null, buffer[..length]);
                }
            }

            public Task AnswerAsync() => Socket.SendAsync("1"u8.ToArray(), WebSocketMessageType.Text, true, limit.Token);

            public async Task<JsonElement> NoteAsync() => (await NextAsync()).Note ?? throw new InvalidOperationException("A picture came before its note.");
            public async Task<byte[]> PictureAsync() { while (true) if ((await NextAsync()).Picture is { } picture) return picture; }

            public async ValueTask DisposeAsync()
            {
                Socket.Abort();
                await Stream.WaitAsync(TimeSpan.FromSeconds(10));
                listener.Close();
                limit.Dispose();
            }
        }

        [Fact]
        public async Task TheLastPictureIsThereAtOnce_HoweverLongALiveOneTakes()
        {
            var taken = DateTime.UtcNow.AddMinutes(-3);
            var source = new Source { Last = new(Stored, taken), FromInside = async ct => { await Task.Delay(Timeout.Infinite, ct); return null; } };
            await using var viewer = await Viewer.OpenAsync(source);

            var note = await viewer.NoteAsync();
            Assert.False(note.GetProperty("live").GetBoolean());
            Assert.Equal(taken, note.GetProperty("takenAt").GetDateTime());
            Assert.Equal(Stored, (await viewer.NextAsync()).Picture);
            Assert.True(viewer.Open.ElapsedMilliseconds < 500, $"{viewer.Open.ElapsedMilliseconds} ms");
        }

        [Fact]
        public async Task ALivePictureComesFromInside_WhileVncDoesNotAnswer()
        {
            var source = new Source();
            await using var viewer = await Viewer.OpenAsync(source);

            Assert.False((await viewer.NoteAsync()).GetProperty("live").GetBoolean());
            Assert.True((await viewer.NoteAsync()).GetProperty("live").GetBoolean());
            Assert.Equal(Inside, (await viewer.NextAsync()).Picture);
            Assert.True(viewer.Open.ElapsedMilliseconds < 1000, $"{viewer.Open.ElapsedMilliseconds} ms");
            Assert.Equal(1, source.VncAsked);
            Assert.Equal(Inside, source.Last!.Jpeg);
        }

        [Fact]
        public async Task AnOpenVncConnectionIsUsed_WithoutAskingInside()
        {
            var source = new Source { VncConnected = true, Vnc = () => Task.FromResult((new byte[320 * 200 * 4], 320, 200, 7L)) };
            await using var viewer = await Viewer.OpenAsync(source);

            Assert.Equal(new byte[] { 0xFF, 0xD8 }, (await viewer.PictureAsync())[..2]);
            await Task.Delay(300);
            Assert.True(source.VncAsked > 1);
            Assert.Equal(0, source.InsideAsked);
        }

        /// <summary>A 640 by 480 screen whose picture a test changes.</summary>
        private static (Source Source, Action<int, int, int, int> Paint) Screen()
        {
            var bgra = new byte[640 * 480 * 4];
            long version = 1;
            var gate = new object();
            var source = new Source { VncConnected = true };
            source.Vnc = async () => { await Task.Delay(10); lock (gate) return (bgra, 640, 480, version); };
            return (source, (x, y, w, h) =>
            {
                lock (gate)
                {
                    bgra = (byte[])bgra.Clone(); // a picture that was handed out is never written to
                    for (int row = y; row < y + h; row++) bgra.AsSpan((row * 640 + x) * 4, w * 4).Fill(200);
                    version++;
                }
            });
        }

        private static System.Drawing.Size SizeOf(byte[] jpeg) { using var picture = new System.Drawing.Bitmap(new MemoryStream(jpeg)); return picture.Size; }

        [Fact]
        public async Task OnlyWhatChangedIsSent_ToAViewerThatAnswers()
        {
            var (source, paint) = Screen();
            await using var viewer = await Viewer.OpenAsync(source, answers: true);
            Assert.Equal(new System.Drawing.Size(640, 480), SizeOf(await viewer.PictureAsync()));
            await viewer.AnswerAsync();

            paint(100, 50, 20, 10);
            var note = await viewer.NoteAsync();
            Assert.Equal((96, 48), (note.GetProperty("part").GetProperty("x").GetInt32(), note.GetProperty("part").GetProperty("y").GetInt32()));
            Assert.Equal(new System.Drawing.Size(32, 16), SizeOf((await viewer.NextAsync()).Picture!));
            await viewer.AnswerAsync();

            paint(0, 0, 640, 400);
            var (whole, picture) = await viewer.NextAsync();
            Assert.Null(whole); // no part: this one is the whole screen
            Assert.Equal(new System.Drawing.Size(640, 480), SizeOf(picture!));
        }

        [Fact]
        public async Task AViewerThatIsBehind_GetsTheNewestPictureNext_NotEveryOneItMissed()
        {
            var (source, paint) = Screen();
            await using var viewer = await Viewer.OpenAsync(source, fps: 30, answers: true);
            await viewer.PictureAsync(); // not answered yet
            paint(0, 0, 16, 16);
            await viewer.PictureAsync(); // the second one under way

            for (int i = 1; i <= 8; i++) { paint(16 * i, 0, 16, 16); await Task.Delay(40); }
            await viewer.AnswerAsync();
            var note = await viewer.NoteAsync();
            Assert.Equal(16, note.GetProperty("part").GetProperty("x").GetInt32());
            Assert.Equal(new System.Drawing.Size(128, 16), SizeOf((await viewer.NextAsync()).Picture!)); // all eight at once
        }

        [Theory]
        [InlineData(0, 0, 1, 1, 0, 0, 16, 16)]
        [InlineData(639, 479, 1, 1, 624, 464, 16, 16)]
        [InlineData(17, 33, 100, 2, 16, 32, 112, 16)]
        [InlineData(0, 0, 640, 480, 0, 0, 640, 480)]
        public void WhatChanged_IsFoundWhereverItIs(int x, int y, int w, int h, int ax, int ay, int aw, int ah)
        {
            var before = new byte[640 * 480 * 4];
            var after = (byte[])before.Clone();
            for (int row = y; row < y + h; row++) after.AsSpan((row * 640 + x) * 4, w * 4).Fill(9);
            Assert.Equal(new[] { new System.Drawing.Rectangle(ax, ay, aw, ah) }, VncFrameEncoder.Changed(before, after, 640, 480));
            Assert.Empty(VncFrameEncoder.Changed(after, (byte[])after.Clone(), 640, 480));
        }

        [Fact]
        public void ChangesFarApart_AreSeparateParts_ButNeverMoreThanFour()
        {
            var before = new byte[640 * 480 * 4];
            var after = (byte[])before.Clone();
            void Dot(int x, int y) => after.AsSpan((y * 640 + x) * 4, 4).Fill(9);
            Dot(630, 5);
            Dot(20, 300);
            Assert.Equal(new[] { new System.Drawing.Rectangle(624, 0, 16, 16), new System.Drawing.Rectangle(16, 288, 16, 16) },
                VncFrameEncoder.Changed(before, after, 640, 480));
            for (int y = 60; y < 480; y += 70) Dot(100, y);
            var parts = VncFrameEncoder.Changed(before, after, 640, 480);
            Assert.InRange(parts.Count, 2, 4);
            for (int y = 60; y < 480; y += 70) Assert.Contains(parts, p => p.Contains(100, y));
            Assert.Contains(parts, p => p.Contains(630, 5));
            Assert.Contains(parts, p => p.Contains(20, 300));
        }

        [Fact]
        public async Task OnASlowLink_ALargePictureComesRoughly_AndIsThenSharpenedInStrips()
        {
            var noise = new Random(1);
            byte[] Picture() { var bgra = new byte[640 * 480 * 4]; noise.NextBytes(bgra); return bgra; }
            var bgra = Picture();
            long version = 1;
            var source = new Source { VncConnected = true };
            source.Vnc = async () => { await Task.Delay(10); return (Volatile.Read(ref bgra), 640, 480, Volatile.Read(ref version)); };
            await using var viewer = await Viewer.OpenAsync(source, fps: 30, answers: true);
            byte[] sharp = await viewer.PictureAsync();
            await Task.Delay(700); // that is how long it took
            await viewer.AnswerAsync();
            await Task.Delay(100);

            Volatile.Write(ref bgra, Picture());
            Volatile.Write(ref version, 2);
            byte[] rough = await viewer.PictureAsync();
            Assert.Equal(new System.Drawing.Size(640, 480), SizeOf(rough));
            Assert.True(rough.Length < sharp.Length * 3 / 4, $"{rough.Length} after {sharp.Length}");
            await viewer.AnswerAsync();

            for (int bottom = 0; bottom < 480;)
            {
                Assert.Equal(bottom, (await viewer.NoteAsync()).GetProperty("part").GetProperty("y").GetInt32());
                var strip = SizeOf((await viewer.NextAsync()).Picture!);
                Assert.Equal(640, strip.Width);
                Assert.InRange(strip.Height, 16, 64);
                bottom += strip.Height;
                await viewer.AnswerAsync();
            }
            for (int i = 0; i < 100 && source.Last!.Jpeg.Length <= rough.Length; i++) await Task.Delay(20);
            Assert.True(source.Last!.Jpeg.Length > rough.Length); // what is stored is the sharp one
        }

        [Fact]
        public async Task AVncConnectionThatStopsAnswering_DoesNotFreezeTheView()
        {
            int asked = 0;
            var source = new Source { VncConnected = true };
            source.Vnc = () => Interlocked.Increment(ref asked) == 1
                ? Task.FromResult((new byte[320 * 200 * 4], 320, 200, 7L)) : new TaskCompletionSource<(byte[], int, int, long)>().Task;
            await using var viewer = await Viewer.OpenAsync(source);

            await viewer.PictureAsync();
            Assert.Equal(Inside, await viewer.PictureAsync());
        }

        [Fact]
        public async Task AViewerThatLeavesWithoutAPicture_IsNoticedAtOnce()
        {
            var source = new Source { FromInside = _ => Task.FromResult<byte[]?>(null) };
            await using var viewer = await Viewer.OpenAsync(source);
            await viewer.NoteAsync();

            await viewer.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
            await viewer.Stream.WaitAsync(TimeSpan.FromSeconds(3));
        }

        [Fact]
        public async Task ASleepingComputerShowsItsLastPicture_AndGoesLiveWhenItWakes()
        {
            var source = new Source { Last = new(Stored, DateTime.UtcNow.AddHours(-7)), State = ScreenState.Asleep };
            await using var viewer = await Viewer.OpenAsync(source);

            Assert.True((await viewer.NoteAsync()).GetProperty("asleep").GetBoolean());
            Assert.Equal(Stored, (await viewer.NextAsync()).Picture);
            await Task.Delay(300);
            Assert.Equal(0, source.InsideAsked + source.VncAsked);

            source.State = ScreenState.Awake;
            Assert.False((await viewer.NoteAsync()).GetProperty("asleep").GetBoolean());
            Assert.Equal(Inside, await viewer.PictureAsync());
        }

        [Fact]
        public async Task AComputerThatIsRemoved_EndsTheStream()
        {
            var source = new Source();
            await using var viewer = await Viewer.OpenAsync(source);
            await viewer.PictureAsync();

            source.State = ScreenState.Gone;
            await Assert.ThrowsAsync<EndOfStreamException>(async () => { while (true) await viewer.PictureAsync(); });
        }

        [Fact]
        public void LastPictures_OutliveARestart_AndGoWithTheirComputer()
        {
            string dir = Path.Combine(Path.GetTempPath(), "last-pictures-" + Guid.NewGuid().ToString("N"));
            try
            {
                var pictures = new LastPictures(dir, _ => { });
                pictures.Keep("aaa111", Stored);
                pictures.Keep("bbb222", Inside);
                pictures.Keep("../escape", Stored);
                pictures.Save(new HashSet<string> { "aaa111", "bbb222", "../escape" });
                Assert.Equal(2, Directory.GetFileSystemEntries(dir).Length);
                Assert.False(File.Exists(Path.Combine(dir, "..", "escape.jpg")));

                var restarted = new LastPictures(dir, _ => { });
                Assert.Equal(Stored, restarted.Of("aaa111")!.Jpeg);
                Assert.Equal(pictures.Of("aaa111")!.TakenAt, restarted.Of("aaa111")!.TakenAt);
                Assert.Null(restarted.Of("ccc333"));

                restarted.Save(new HashSet<string> { "bbb222" });
                Assert.Null(restarted.Of("aaa111"));
                Assert.Equal(Inside, restarted.Of("bbb222")!.Jpeg);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task ViewersShareOneVncAttempt()
        {
            string dir = Path.Combine(Path.GetTempPath(), "shared-vnc-" + Guid.NewGuid().ToString("N"));
            using var silent = new TcpListener(IPAddress.Loopback, 0);
            silent.Start();
            var registry = new ContainerRegistry(_ => { }, Path.Combine(dir, "registry.json"));
            registry.Add(new DesktopContainerRecord { ContainerID = "abc", StewardID = "s", VncHostPort = ((IPEndPoint)silent.LocalEndpoint).Port });
            using var transport = new VncTransport("127.0.0.1", ((IPEndPoint)silent.LocalEndpoint).Port, _ => { });
            try
            {
                int opened = 0;
                var screen = new ComputerScreen("abc", registry, new LastPictures(null, _ => { }), _ => { opened++; return transport; }, _ => transport, _ => throw new InvalidOperationException());
                Assert.Same(screen.OverVncAsync(), screen.OverVncAsync());
                Assert.Equal(1, opened);
                Assert.Equal(ScreenState.Awake, screen.State);
                registry.Remove("abc");
                Assert.Equal(ScreenState.Gone, screen.State);
            }
            finally { await Task.Yield(); Directory.Delete(dir, true); }
        }
    }
}
