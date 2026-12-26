using System.Runtime.InteropServices;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>
    /// What a VNC server sends, read through a buffer: a picture arrives as thousands of small pieces, and asking the
    /// connection for each one took longer than the pieces themselves.
    /// </summary>
    internal sealed class RfbReader(Stream source)
    {
        private readonly byte[] buffer = new byte[256 * 1024];
        private int start, end;

        private ReadOnlySpan<byte> Ready => buffer.AsSpan(start, end - start);

        /// <summary>Adds at least one byte to what is ready.</summary>
        private async ValueTask FillAsync(CancellationToken ct)
        {
            if (start > 0 && buffer.Length - end < buffer.Length / 2)
            {
                Ready.CopyTo(buffer);
                (start, end) = (0, end - start);
            }
            int read = await source.ReadAsync(buffer.AsMemory(end), ct);
            if (read == 0) throw new IOException("VNC connection closed by server.");
            end += read;
        }

        public async ValueTask ReadAsync(Memory<byte> into, CancellationToken ct)
        {
            int ready = Math.Min(into.Length, end - start);
            Ready[..ready].CopyTo(into.Span);
            start += ready;
            for (int read; ready < into.Length; ready += read)
                if ((read = await source.ReadAsync(into[ready..], ct)) == 0) throw new IOException("VNC connection closed by server.");
        }

        public async ValueTask<byte[]> ReadAsync(int count, CancellationToken ct)
        {
            var bytes = new byte[count];
            await ReadAsync(bytes, ct);
            return bytes;
        }

        /// <summary>One rectangle in Hextile (RFC 6143, 7.7.4) as plain pixels: tiles of 16 by 16, each either plain pixels
        /// or a background with rectangles on it. Nothing is lost, and a page of text takes a quarter of the bytes.</summary>
        public async ValueTask ReadHextileAsync(Memory<byte> pixels, int width, int height, CancellationToken ct)
        {
            uint background = 0, foreground = 0;
            for (int y = 0; y < height; y += 16)
                for (int x = 0; x < width; x += 16)
                {
                    int used;
                    while (!TryTile(Ready, MemoryMarshal.Cast<byte, uint>(pixels.Span)[(y * width + x)..], width,
                        Math.Min(16, width - x), Math.Min(16, height - y), ref background, ref foreground, out used))
                        await FillAsync(ct);
                    start += used;
                }
        }

        /// <summary>False, and nothing changed that matters, when the tile has not arrived completely.</summary>
        private static bool TryTile(ReadOnlySpan<byte> from, Span<uint> to, int stride, int width, int height,
            ref uint background, ref uint foreground, out int used)
        {
            used = 0;
            if (from.IsEmpty) return false;
            int kind = from[0], at = 1;
            if ((kind & 1) != 0)
            {
                if (from.Length < at + width * height * 4) return false;
                var plain = MemoryMarshal.Cast<byte, uint>(from.Slice(at, width * height * 4));
                for (int row = 0; row < height; row++) plain.Slice(row * width, width).CopyTo(to[(row * stride)..]);
                used = at + width * height * 4;
                return true;
            }

            bool newBackground = (kind & 2) != 0, newForeground = (kind & 4) != 0, any = (kind & 8) != 0, coloured = (kind & 16) != 0;
            int fixedPart = 1 + (newBackground ? 4 : 0) + (newForeground ? 4 : 0) + (any ? 1 : 0);
            if (from.Length < fixedPart) return false;
            int count = any ? from[fixedPart - 1] : 0;
            int size = coloured ? 6 : 2;
            if (from.Length < fixedPart + count * size) return false;

            if (newBackground) { background = MemoryMarshal.Read<uint>(from[at..]); at += 4; }
            if (newForeground) foreground = MemoryMarshal.Read<uint>(from[at..]);
            for (int row = 0; row < height; row++) to.Slice(row * stride, width).Fill(background);
            at = fixedPart;
            for (int i = 0; i < count; i++, at += size)
            {
                uint colour = coloured ? MemoryMarshal.Read<uint>(from[at..]) : foreground;
                int place = from[at + size - 2], extent = from[at + size - 1];
                int left = place >> 4, top = place & 15, across = (extent >> 4) + 1, down = (extent & 15) + 1;
                if (left + across > width || top + down > height)
                    throw new InvalidDataException($"Hextile rectangle ({left},{top}) {across}x{down} is outside its {width}x{height} tile.");
                for (int row = top; row < top + down; row++) to.Slice(row * stride + left, across).Fill(colour);
            }
            used = at;
            return true;
        }
    }
}
