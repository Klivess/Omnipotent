using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.AuditFixes.P060_Demiurge
{
    public class VncInputAndCaptureTests
    {
        [Fact]
        public void FromRune_MapsAnEmojiToOneUnicodeKeysym()
        {
            var rune = "😀".EnumerateRunes().Single();
            Assert.Equal(0x0101F600u, VncKeysyms.FromRune(rune));
            Assert.Equal(VncKeysyms.FromChar('a'), VncKeysyms.FromRune(new Rune('a')));
            Assert.Equal(VncKeysyms.Return, VncKeysyms.FromRune(new Rune('\n')));
        }

        [Fact]
        public async Task StaticCapture_SharesOneSnapshot_UntilTheScreenChanges()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var sendChange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var server = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                await using var stream = client.GetStream();
                await CompleteHandshakeAsync(stream, timeout.Token);
                await ReadExactAsync(stream, 10, timeout.Token);          // full request
                await SendFrameAsync(stream, 33, timeout.Token);
                await ReadExactAsync(stream, 10, timeout.Token);          // incremental request, held
                await sendChange.Task.WaitAsync(timeout.Token);
                await SendFrameAsync(stream, 77, timeout.Token);
                // Later incremental requests stay unanswered: the screen is static again.
                var sink = new byte[64];
                try { while (await stream.ReadAsync(sink, timeout.Token) > 0) { } } catch { }
            }, timeout.Token);

            using var transport = new VncTransport("127.0.0.1", port, _ => { });
            var first = await transport.CaptureFrameWithVersionAsync(timeout.Token);
            var second = await transport.CaptureFrameWithVersionAsync(timeout.Token);
            Assert.Equal(first.version, second.version);
            Assert.Same(first.bgra, second.bgra);

            sendChange.SetResult();
            (byte[] bgra, int width, int height, long version) changed = second;
            for (int i = 0; i < 50 && changed.version == first.version; i++)
            {
                await Task.Delay(20, timeout.Token);
                changed = await transport.CaptureFrameWithVersionAsync(timeout.Token);
            }
            Assert.NotEqual(first.version, changed.version);
            Assert.NotSame(first.bgra, changed.bgra);
            Assert.Equal((byte)77, changed.bgra[0]);
            Assert.Equal((byte)33, first.bgra[0]); // an earlier caller's frame is never rewritten
            transport.Dispose();
            await server;
        }

        [Fact]
        public async Task ReleaseAll_ReleasesAHeldNonModifierKey()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var server = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                await using var stream = client.GetStream();
                await CompleteHandshakeAsync(stream, timeout.Token);
                var keyUps = new List<uint>();
                byte[] down = await ReadExactAsync(stream, 8, timeout.Token);
                Assert.Equal(4, down[0]);
                Assert.Equal(1, down[1]);
                Assert.Equal(VncKeysyms.Down, BinaryPrimitives.ReadUInt32BigEndian(down.AsSpan(4)));
                Assert.Equal(5, (await ReadExactAsync(stream, 6, timeout.Token))[0]); // pointer, mask 0
                for (int i = 0; i < 5; i++)
                {
                    byte[] up = await ReadExactAsync(stream, 8, timeout.Token);
                    Assert.Equal(4, up[0]);
                    Assert.Equal(0, up[1]);
                    keyUps.Add(BinaryPrimitives.ReadUInt32BigEndian(up.AsSpan(4)));
                }
                return keyUps;
            }, timeout.Token);

            using var transport = new VncTransport("127.0.0.1", port, _ => { });
            await transport.KeyDownAsync("down", timeout.Token);
            await transport.ReleaseAllAsync(timeout.Token);

            var released = await server;
            Assert.Contains(VncKeysyms.Down, released);
            Assert.Contains(VncKeysyms.ShiftL, released);
        }

        [Fact]
        public async Task TypeText_SendsAnEmojiAsOneKeystroke()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var server = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                await using var stream = client.GetStream();
                await CompleteHandshakeAsync(stream, timeout.Token);
                var events = new List<(bool down, uint keysym)>();
                for (int i = 0; i < 4; i++)
                {
                    byte[] key = await ReadExactAsync(stream, 8, timeout.Token);
                    Assert.Equal(4, key[0]);
                    events.Add((key[1] == 1, BinaryPrimitives.ReadUInt32BigEndian(key.AsSpan(4))));
                }
                return events;
            }, timeout.Token);

            using var transport = new VncTransport("127.0.0.1", port, _ => { });
            await transport.TypeTextAsync("😀a", 0, timeout.Token);

            var events = await server;
            Assert.Equal(new[] { (true, 0x0101F600u), (false, 0x0101F600u), (true, 0x61u), (false, 0x61u) }, events);
        }

        [Fact]
        public async Task HumanizedTyping_DeliversASurrogatePairWhole()
        {
            var input = new RecordingInput();
            var human = new HumanizedInput(input, HumanInputProfile.Test(seed: 3, intensity: 0.05));
            await human.TypeTextAsync("a😀b", CancellationToken.None);

            Assert.DoesNotContain(input.Chars, c => char.IsSurrogate(c));
            Assert.Equal(new[] { "😀" }, input.Texts);
            Assert.Contains('a', input.Chars);
            Assert.Contains('b', input.Chars);
        }

        private sealed class RecordingInput : IDesktopInput
        {
            public readonly List<char> Chars = new();
            public readonly List<string> Texts = new();
            public int Width => 100;
            public int Height => 100;
            public int PointerX => 0;
            public int PointerY => 0;
            public string Route => "test";
            public Task MoveMouseAsync(int x, int y, CancellationToken ct = default) => Task.CompletedTask;
            public Task MovePathAsync(IReadOnlyList<MotionStep> path, CancellationToken ct = default) => Task.CompletedTask;
            public Task MoveMouseRelativeAsync(int dx, int dy, int steps = 1, CancellationToken ct = default) => Task.CompletedTask;
            public Task MouseDownAsync(int x, int y, int button = 1, CancellationToken ct = default) => Task.CompletedTask;
            public Task MouseUpAsync(int x, int y, int button = 1, CancellationToken ct = default) => Task.CompletedTask;
            public Task ClickAsync(int x, int y, int button = 1, int clicks = 1, CancellationToken ct = default) => Task.CompletedTask;
            public Task DragAsync(int fromX, int fromY, int toX, int toY, int button = 1, CancellationToken ct = default) => Task.CompletedTask;
            public Task ScrollAsync(int x, int y, int dy, int dx, CancellationToken ct = default, int notchDelayMs = 25) => Task.CompletedTask;
            public Task TypeTextAsync(string text, int charDelayMs = 18, CancellationToken ct = default) { Texts.Add(text); return Task.CompletedTask; }
            public Task TypeCharAsync(char c, int holdMs = 45, CancellationToken ct = default) { Chars.Add(c); return Task.CompletedTask; }
            public Task KeyChordAsync(string chord, int holdMs = 55, int repeats = 1, CancellationToken ct = default) => Task.CompletedTask;
            public Task KeyDownAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
            public Task KeyUpAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
            public Task ReleaseAllAsync(CancellationToken ct = default) => Task.CompletedTask;
        }

        // ── minimal RFB 3.8 server side (2x1 framebuffer) ──

        private static async Task CompleteHandshakeAsync(NetworkStream stream, CancellationToken ct)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes("RFB 003.008\n"), ct);
            await ReadExactAsync(stream, 12, ct);
            await stream.WriteAsync(new byte[] { 1, 1 }, ct); // one security type: None
            await ReadExactAsync(stream, 1, ct);
            await stream.WriteAsync(new byte[4], ct);         // SecurityResult: OK
            await ReadExactAsync(stream, 1, ct);              // shared ClientInit

            byte[] init = new byte[24];
            BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(0), 2);
            BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2), 1);
            init[4] = 32; init[5] = 24; init[7] = 1;
            BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(8), 255);
            BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(10), 255);
            BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(12), 255);
            init[14] = 16; init[15] = 8;
            byte[] name = Encoding.UTF8.GetBytes("test");
            BinaryPrimitives.WriteUInt32BigEndian(init.AsSpan(20), (uint)name.Length);
            await stream.WriteAsync(init, ct);
            await stream.WriteAsync(name, ct);

            await ReadExactAsync(stream, 20, ct); // SetPixelFormat
            await ReadExactAsync(stream, 8, ct);  // SetEncodings
        }

        private static async Task SendFrameAsync(NetworkStream stream, byte value, CancellationToken ct)
        {
            byte[] update = new byte[4 + 12 + 8];
            BinaryPrimitives.WriteUInt16BigEndian(update.AsSpan(2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(update.AsSpan(8), 2);
            BinaryPrimitives.WriteUInt16BigEndian(update.AsSpan(10), 1);
            update.AsSpan(16).Fill(value);
            await stream.WriteAsync(update, ct);
        }

        private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int count, CancellationToken ct)
        {
            byte[] result = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n = await stream.ReadAsync(result.AsMemory(read, count - read), ct);
                if (n == 0) throw new IOException("Test RFB client disconnected.");
                read += n;
            }
            return result;
        }
    }
}
