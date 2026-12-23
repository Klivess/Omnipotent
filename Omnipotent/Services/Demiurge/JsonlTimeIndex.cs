using System.Security.Cryptography;

namespace Omnipotent.Services.Demiurge;

/// <summary>
/// Where in an append-only JSONL journal the records of a time range lie, so that asking for the last
/// hour does not read the journal's whole life. It holds no records, only the earliest and latest time in
/// each stretch of the file (times are not assumed to be in order).
/// Source of truth: the journal. What changes it: an append, whose bytes are read before every answer. A
/// journal that was cut, replaced or edited at the last indexed record is indexed afresh, and so is every
/// journal once <see cref="MaxAge"/> has passed. That last one is also the check on the index: what it said
/// is compared with what the journal says now, and a difference is reported.
/// </summary>
internal sealed class JsonlTimeIndex
{
    internal const int BlockBytes = 256 * 1024;
    internal static readonly TimeSpan MaxAge = TimeSpan.FromHours(6);

    /// <summary>The time a record is found by; null for a line that no range returns.</summary>
    public delegate DateTime? TimeOf(ReadOnlySpan<byte> line);

    public readonly record struct Block(long Start, long End, DateTime MinUtc, DateTime MaxUtc);

    private readonly string path;
    private readonly TimeOf timeOf;
    private readonly Func<DateTime> utcNow;
    private readonly Action<string>? onMismatch;
    private readonly List<Block> blocks = new();
    private long end;
    private long lastLineStart;
    private byte[]? lastLineHash;
    private DateTime builtUtc;

    /// <summary>Bytes read to build and extend the index.</summary>
    internal long BytesRead { get; private set; }

    public JsonlTimeIndex(string path, TimeOf timeOf, Func<DateTime>? utcNow = null, Action<string>? onMismatch = null)
    {
        this.path = path;
        this.timeOf = timeOf;
        this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        this.onMismatch = onMismatch;
    }

    /// <summary>
    /// The stretches of the journal as it stands now that can hold a record of the range, in file order.
    /// A last line without its line break (an append cut short, or still being written) is always included.
    /// </summary>
    public List<(long Start, long End)> Find(DateTime? fromUtc, DateTime? toUtc)
    {
        lock (blocks)
        {
            long length = StewardEventLogStore.FileLength(path);
            try { BringUpToDate(length); }
            catch
            {
                // Stopped part-way, so the blocks and `end` no longer agree: start again on the next read.
                blocks.Clear();
                (end, lastLineStart, lastLineHash) = (0, 0, null);
                throw;
            }
            var found = blocks.Where(b => b.MinUtc <= b.MaxUtc && !(b.MaxUtc < fromUtc) && !(b.MinUtc > toUtc))
                .Select(b => (b.Start, b.End)).ToList();
            if (length > end) found.Add((end, length));
            return found;
        }
    }

    /// <summary>
    /// Whether a range starts by the journal's first record and runs up to now. An index saves such a read nothing, so
    /// it goes straight through the file. A wrong answer costs time only: both ways return the same records.
    /// </summary>
    internal static bool IsWhole(string path, DateTime? fromUtc, DateTime? toUtc, DateTime nowUtc, TimeOf timeOf)
    {
        if (toUtc < nowUtc.AddMinutes(-5)) return false;
        if (fromUtc is null) return true;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs);
        return reader.ReadLine() is { } line && timeOf(System.Text.Encoding.UTF8.GetBytes(line)) >= fromUtc;
    }

    /// <summary>
    /// The records in one line of the file, as StreamReader would give them: a carriage return also ends
    /// a line (an append cut off between the two leaves one on its own), and a byte order mark counts only
    /// at the very start of the file.
    /// </summary>
    internal static void EachRecord(ReadOnlySpan<byte> line, long offset, StewardEventLogStore.LineHandler onRecord)
    {
        if (offset == 0 && line.StartsWith("\uFEFF"u8)) line = line[3..];
        for (int cut; (cut = line.IndexOf((byte)'\r')) >= 0; line = line[(cut + 1)..])
            if (cut > 0) onRecord(line[..cut], offset);
        if (!line.IsEmpty) onRecord(line, offset);
    }

    private void BringUpToDate(long length)
    {
        DateTime now = utcNow();
        bool sameJournal = length >= end && LastLineIsUnchanged();
        if (!sameJournal || now - builtUtc >= MaxAge || now < builtUtc)
        {
            var before = blocks.ToArray();
            long checkedTo = end;
            blocks.Clear();
            (end, lastLineStart, lastLineHash, builtUtc) = (0, 0, null, now);
            if (sameJournal && checkedTo > 0)
            {
                // The same stretch again: whole records only, so it must give the same blocks.
                Extend(checkedTo);
                if (!blocks.SequenceEqual(before))
                    onMismatch?.Invoke($"the time index of {Path.GetFileName(path)} did not match the journal ({before.Length} blocks, {blocks.Count} when read again); it was rebuilt from the journal");
            }
        }
        if (length != end) Extend(length);
    }

    private void Extend(long length)
    {
        // The last block is continued until it is full.
        var open = blocks.Count > 0 && blocks[^1].End - blocks[^1].Start < BlockBytes
            ? blocks[^1] : new Block(end, end, DateTime.MaxValue, DateTime.MinValue);
        if (blocks.Count > 0 && blocks[^1].Start == open.Start) blocks.RemoveAt(blocks.Count - 1);
        long scanned = end;
        byte[]? hash = lastLineHash;
        long hashedLine = lastLineStart;
        StewardEventLogStore.ScanLines(path, end, length, (line, offset) =>
        {
            long after = offset + line.Length + 1;
            if (after > length) return; // no line break yet: left for the next time
            if (offset - open.Start >= BlockBytes)
            {
                blocks.Add(open);
                open = new Block(offset, offset, DateTime.MaxValue, DateTime.MinValue);
            }
            EachRecord(line, offset, (record, _) =>
            {
                if (timeOf(record) is { } time)
                    open = open with { MinUtc = time < open.MinUtc ? time : open.MinUtc, MaxUtc = time > open.MaxUtc ? time : open.MaxUtc };
            });
            open = open with { End = after };
            scanned = after;
            (hashedLine, hash) = (offset, null);
        });
        if (open.End > open.Start) blocks.Add(open);
        BytesRead += length - end;
        end = scanned;
        lastLineStart = hashedLine;
        lastLineHash = hash ?? HashLastLine();
    }

    private bool LastLineIsUnchanged()
        => end == 0 || (HashLastLine() is { } now && lastLineHash is { } then && now.AsSpan().SequenceEqual(then));

    private byte[]? HashLastLine()
    {
        if (end == 0) return null;
        byte[]? hash = null;
        StewardEventLogStore.ScanLines(path, lastLineStart, end, (line, offset) =>
        {
            // One line that still ends where it ended; anything else is a different file.
            hash = offset == lastLineStart && offset + line.Length + 1 == end ? SHA256.HashData(line) : null;
        });
        return hash;
    }
}
