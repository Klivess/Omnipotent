using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Ingest.Media;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Benchmarks;

/// <summary>The media store's sweep while nothing waits and nothing has been probed: it queues its full 2,000 jobs.</summary>
public sealed class MediaSweepEnqueueBenchmark : IBenchmark
{
    private const int Rows = 40_000; // more than all the sweeps of a run take, so none wraps around
    private readonly FixedClock clock = new(1_760_000_000_000);
    private readonly List<string> results = new();
    private V3Runtime runtime = null!;

    public string Name => "data/v3-media/sweep-queues-2000";
    public string DataSize => $"{Rows:N0} stored files never probed, 2,000 queued per sweep";
    public int WarmIterations => 10;

    public async Task SetupAsync(string workDirectory)
    {
        runtime = await QuietRuntime.StartAsync(workDirectory, clock, new MediaModule());
        await runtime.Host.Settings.SetAsync(MediaModule.SweepBatchSetting, 2000, "bench");
        string numbers = $"WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {Rows - 1})";
        await runtime.Stores.Corpus.WriteAsync((c, tx) =>
        {
            c.Exec(tx, $"""
                {numbers}
                INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, author_identity_id, sent_at_ms, time_quality, order_key, current_version, content,
                    first_source_kind, best_source_id, best_source_rank, ingested_at_ms, ingest_seq)
                SELECT 'discord:m' || i, 'discord', 'm' || i, 'discord:c' || (i % 200), 'discord:u' || (i % 500), i, 0, i, 1, 'x', 'live', 'bench', 0, i, i FROM n
                """);
            c.Exec(tx, $"""
                {numbers}
                INSERT INTO attachments(attachment_id, message_id, idx, filename, mime, media_kind, size_bytes, source_url, cas_sha256, download_state, created_at_ms)
                SELECT printf('discord:%019d#0', 1000000000000000000 + (i * 7919 % {Rows}) * 4096), 'discord:m' || i, 0, 'picture.png', 'image/png', 'image', 1000, 'u', printf('%064d', i), 'done', i FROM n
                """);
        });
    }

    public async Task RunAsync(int iteration)
    {
        string? result = await QuietRuntime.RunJobAsync(runtime, clock, MediaModule.ModuleId, MediaModule.SweepKind);
        // Emptied again, or the next sweep finds enough waiting. This one delete is part of the time measured.
        results.Add(await runtime.Stores.Intel.WriteAsync((c, tx) =>
        {
            string queued = c.Scalar<string>(tx, "SELECT COUNT(*) || ' ' || MIN(subject_id) || ' ' || MAX(subject_id) || ' ' || SUM(priority) FROM jobs WHERE module_id=$m", ("$m", MediaModule.ModuleId)) ?? "";
            c.Exec(tx, "DELETE FROM jobs WHERE module_id=$m", ("$m", MediaModule.ModuleId));
            return result + " " + queued;
        }));
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(string.Join(";", results));

    public async Task CleanupAsync() => await runtime.DisposeAsync();
}
