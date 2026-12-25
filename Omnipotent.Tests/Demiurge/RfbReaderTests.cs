using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.Demiurge;

/// <summary>Reading what a VNC server sends: compressed rectangles come out as exactly the pixels that went in.</summary>
public class RfbReaderTests
{
    private const uint Paper = 0x00FFFFFF, Ink = 0x00112233;

    /// <summary>Hands out a few bytes at a time, as a busy connection does.</summary>
    private sealed class Trickle(byte[] bytes, int most) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, most)], ct);
    }

    /// <summary>What the picture looks like, and the same picture as a server would send it. Which kind a tile is
    /// goes round: plain pixels, one colour, background with ink, the same colours again, many colours.</summary>
    private static (uint[] Pixels, byte[] Sent) Picture(int width, int height)
    {
        var random = new Random(7);
        var pixels = new uint[width * height];
        var sent = new MemoryStream();
        void Colour(uint value) { Span<byte> four = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(four, value); sent.Write(four); }
        int kind = 0;
        for (int y = 0; y < height; y += 16)
            for (int x = 0; x < width; x += 16, kind = (kind + 1) % 5)
            {
                int w = Math.Min(16, width - x), h = Math.Min(16, height - y);
                void Fill(int left, int top, int across, int down, uint colour)
                {
                    for (int row = top; row < top + down; row++) Array.Fill(pixels, colour, (y + row) * width + x + left, across);
                }
                void Place(int left, int top, int across, int down)
                {
                    sent.WriteByte((byte)(left << 4 | top));
                    sent.WriteByte((byte)((across - 1) << 4 | (down - 1)));
                }
                switch (kind)
                {
                    case 0:
                        sent.WriteByte(1);
                        for (int row = 0; row < h; row++)
                            for (int column = 0; column < w; column++)
                                Colour(pixels[(y + row) * width + x + column] = (uint)random.Next(0x1000000));
                        break;
                    case 1:
                        sent.WriteByte(2); Colour(Paper);
                        Fill(0, 0, w, h, Paper);
                        break;
                    case 2:
                        sent.WriteByte(2 | 4 | 8); Colour(Paper); Colour(Ink); sent.WriteByte(2);
                        Fill(0, 0, w, h, Paper);
                        Fill(0, 0, w, 1, Ink); Place(0, 0, w, 1);
                        Fill(w - 1, h - 1, 1, 1, Ink); Place(w - 1, h - 1, 1, 1);
                        break;
                    case 3: // neither colour is sent again
                        sent.WriteByte(8); sent.WriteByte(1);
                        Fill(0, 0, w, h, Paper);
                        Fill(w / 2, 0, 1, h, Ink); Place(w / 2, 0, 1, h);
                        break;
                    default:
                        sent.WriteByte(8 | 16); sent.WriteByte((byte)h);
                        Fill(0, 0, w, h, Paper);
                        for (int row = 0; row < h; row++)
                        {
                            uint colour = (uint)random.Next(0x1000000);
                            Fill(0, row, w, 1, colour); Colour(colour); Place(0, row, w, 1);
                        }
                        break;
                }
            }
        return (pixels, sent.ToArray());
    }

    [Theory]
    [InlineData(1920, 1080, 70_000)]
    [InlineData(200, 90, 1)]    // the edges are not whole tiles, and every byte comes alone
    [InlineData(37, 19, 5)]
    [InlineData(3, 2, 1000)]
    public async Task EveryTile_ComesOutAsItWas(int width, int height, int atATime)
    {
        var (pixels, sent) = Picture(width, height);
        var reader = new RfbReader(new Trickle([.. sent, 42], atATime));
        var into = new byte[width * height * 4];

        await reader.ReadHextileAsync(into, width, height, CancellationToken.None);

        Assert.True(MemoryMarshal.Cast<byte, uint>(into).SequenceEqual(pixels));
        Assert.Equal(42, (await reader.ReadAsync(1, CancellationToken.None))[0]); // not a byte too many was taken
    }

    [Fact]
    public async Task ARectangleOutsideItsTile_IsRefused_AndAnEndMidwayIsNotAPicture()
    {
        byte[] outside = [2 | 4 | 8, 0, 0, 0, 0, 1, 1, 1, 0, 1, 0x10, 0x10]; // two wide from the second of two columns
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await new RfbReader(new MemoryStream(outside)).ReadHextileAsync(new byte[2 * 2 * 4], 2, 2, CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(async () =>
            await new RfbReader(new MemoryStream(outside[..5])).ReadHextileAsync(new byte[2 * 2 * 4], 2, 2, CancellationToken.None));
    }

    [Fact]
    public async Task TheScreen_IsAskedForCompressed_AndReadInEitherForm()
    {
        const int width = 100, height = 40;
        var (pixels, sent) = Picture(width, height);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(timeout.Token);
            await using var stream = client.GetStream();
            async Task<byte[]> Read(int count) { var bytes = new byte[count]; await stream.ReadExactlyAsync(bytes, timeout.Token); return bytes; }
            await stream.WriteAsync("RFB 003.008\n"u8.ToArray(), timeout.Token); await Read(12);
            await stream.WriteAsync(new byte[] { 1, 1 }, timeout.Token); await Read(1);
            await stream.WriteAsync(new byte[4], timeout.Token); await Read(1);
            var init = new byte[24];
            BinaryPrimitives.WriteUInt16BigEndian(init, width);
            BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2), height);
            init[4] = 32; init[5] = 24; init[7] = 1; init[9] = init[11] = init[13] = 255; init[14] = 16; init[15] = 8;
            await stream.WriteAsync(init, timeout.Token);
            await Read(20);
            byte[] encodings = await Read(8);
            await Read(10); // the request for a whole picture

            // the picture compressed, and over its corner one plain pixel
            var update = new byte[4 + 12];
            update[3] = 2;
            BinaryPrimitives.WriteUInt16BigEndian(update.AsSpan(8), width);
            BinaryPrimitives.WriteUInt16BigEndian(update.AsSpan(10), height);
            update[15] = 5;
            await stream.WriteAsync(update.Concat(sent).Concat(new byte[] { 0, 0, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0, 9, 8, 7, 0 }).ToArray(), timeout.Token);
            await Task.Delay(300, timeout.Token);
            return encodings;
        }, timeout.Token);

        using var transport = new VncTransport("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, _ => { });
        var frame = await transport.CaptureFrameWithVersionAsync(timeout.Token);

        pixels[0] = 0x00070809;
        Assert.True(MemoryMarshal.Cast<byte, uint>(frame.bgra).SequenceEqual(pixels));
        Assert.Equal(new byte[] { 2, 0, 0, 1, 0, 0, 0, 5 }, await server); // one encoding, Hextile
    }
}
