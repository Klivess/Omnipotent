namespace Omnipotent.Services.Demiurge;

/// <summary>Reads a picture an agent wants to show, by its content rather than its name.</summary>
public static class StewardShowcase
{
    public const int MaxBytes = 8 * 1024 * 1024;

    /// <summary>The image, or null when the file is some other kind. Throws when an image is too large.</summary>
    public static byte[]? ReadImage(StewardFileStore files, string stewardID, StewardFileEntry entry, out string contentType)
    {
        contentType = "";
        using var stream = files.OpenRead(stewardID, entry.Path);
        byte[] head = new byte[12];
        int read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        string? type = TypeOf(head.AsSpan(0, read));
        if (type == null) return null;
        if (stream.Length > MaxBytes) throw new ArgumentException("That picture is over 8 MB. Save a smaller copy and pass that.");
        contentType = type;
        stream.Position = 0;
        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    // No SVG: it can carry script, and these are served to Klives' browser.
    public static string? TypeOf(ReadOnlySpan<byte> head) =>
        head.Length > 3 && head[0] == 0x89 && head[1..4].SequenceEqual("PNG"u8) ? "image/png"
        : head.Length > 2 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF ? "image/jpeg"
        : head.StartsWith("GIF8"u8) ? "image/gif"
        : head.Length > 11 && head.StartsWith("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8) ? "image/webp" : null;
}
