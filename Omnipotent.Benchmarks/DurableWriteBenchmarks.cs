using System.Text;

namespace Omnipotent.Benchmarks;

/// <summary>
/// The Steward state save, copied from StewardRuntimeStateStore.SaveLocked: a new temporary file, one write, a flush to
/// disk, then the rename. With write-through as the live code has it, and with the flush alone. Both leave the same file.
/// Time it with --work on the drive that holds SavedData: the answer belongs to the drive.
/// </summary>
public sealed class DurableStateSaveBenchmark(bool writeThrough) : IBenchmark
{
    private const int Bytes = 600 * 1024;
    private byte[] payload = [];
    private string path = "";

    public string Name => "resources/durable/state-save-600KB-" + (writeThrough ? "write-through-and-flush" : "flush-only");
    public string DataSize => "600 KB durable replace of one file";
    public int WarmIterations => 100;

    public Task SetupAsync(string workDirectory)
    {
        path = Path.Combine(workDirectory, "state.json");
        payload = new byte[Bytes];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)('a' + i % 26);
        return Task.CompletedTask;
    }

    public Task RunAsync(int iteration)
    {
        Encoding.ASCII.GetBytes(iteration.ToString("D8")).CopyTo(payload, 0);
        string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 4096, writeThrough ? FileOptions.WriteThrough : FileOptions.None))
            {
                fs.Write(payload, 0, payload.Length);
                fs.Flush(flushToDisk: true);
            }
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, path, overwrite: true); break; }
                catch (Exception ex) when (attempt < 5 && (ex is IOException || ex is UnauthorizedAccessException))
                {
                    Thread.Sleep(15 * (attempt + 1));
                }
            }
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(File.ReadAllBytes(path)));
    public Task CleanupAsync() => Task.CompletedTask;
}

/// <summary>
/// 500 events added to one Steward's log, one per call so the percentiles are per event, copied from
/// StewardEventLogStore.Append: open, check that the last line is whole, write one record, flush to disk, close.
/// With write-through as the live code has it, and with the flush alone.
/// </summary>
public sealed class DurableEventAppendBenchmark(bool writeThrough) : IBenchmark
{
    private const int Events = 500;
    private byte[][] records = [];
    private string path = "";

    public string Name => "resources/durable/event-append-500-" + (writeThrough ? "write-through-and-flush" : "flush-only");
    public string DataSize => "500 events of 0.3 to 8 KB, each added durably to one log";
    public int WarmIterations => Events - 1; // the cold call adds the first

    public Task SetupAsync(string workDirectory)
    {
        path = Path.Combine(workDirectory, "steward.log.jsonl");
        // Mostly small records; every tenth is a tool result larger than the stream's buffer.
        var random = new Random(7);
        records = Enumerable.Range(1, Events).Select(i =>
        {
            int text = i % 10 == 0 ? random.Next(5000, 8000) : random.Next(200, 1500);
            return Encoding.UTF8.GetBytes($"{{\"Sequence\":{i},\"Type\":\"tool_result\",\"PayloadJson\":\"{new string((char)('a' + i % 26), text)}\"}}\n");
        }).ToArray();
        return Task.CompletedTask;
    }

    public Task RunAsync(int iteration)
    {
        byte[] record = records[iteration];
        using (var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read,
                   bufferSize: 4096, writeThrough ? FileOptions.WriteThrough : FileOptions.None))
        {
            long end = fs.Seek(0, SeekOrigin.End);
            if (end > 0)
            {
                fs.Seek(-1, SeekOrigin.End);
                int last = fs.ReadByte();
                fs.Seek(0, SeekOrigin.End);
                if (last != '\n') fs.WriteByte((byte)'\n');
            }
            fs.Write(record, 0, record.Length);
            fs.Flush(flushToDisk: true);
        }
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(File.ReadAllBytes(path)));
    public Task CleanupAsync() => Task.CompletedTask;
}
