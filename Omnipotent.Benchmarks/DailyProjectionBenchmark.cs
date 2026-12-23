using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Modules.Classification;
using Omnipotent.Services.OmniscienceV3.Modules.Projections;
using Omnipotent.Services.OmniscienceV3.Modules.Rollups;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Benchmarks;

/// <summary>The daily pass that projects every person again. Each call is the next day's pass.</summary>
public sealed class DailyProjectionBenchmark : IBenchmark
{
    private const int People = 2_000, Days = 20;
    private readonly FixedClock clock = new(1_760_000_000_000);
    private V3Runtime runtime = null!;

    public string Name => "data/v3-projections/daily-pass";
    public string DataSize => $"{People:N0} people with {Days} active days each";
    public int WarmIterations => 3;

    public async Task SetupAsync(string workDirectory)
    {
        runtime = await QuietRuntime.StartAsync(workDirectory, clock, new ClassificationModule(), new RollupModule(), new ProjectionModule());
        string people = $"WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {People - 1})";
        await runtime.Stores.Corpus.WriteAsync((c, tx) =>
        {
            c.Exec(tx, $"{people} INSERT INTO persons(person_id, display_name, created_at_ms) SELECT printf('p%05d', i), 'Person ' || i, 1 FROM n");
            c.Exec(tx, $"{people} INSERT INTO person_canonical(person_id, canonical_id) SELECT printf('p%05d', i), printf('p%05d', i) FROM n");
            c.Exec(tx, $"""
                {people} INSERT INTO identities(identity_id, platform, platform_user_id, person_id, kind, first_seen_ms, last_seen_ms)
                SELECT 'discord:u' || i, 'discord', 'u' || i, printf('p%05d', i), 'user', 1, 1 FROM n
                """);
        });
        await runtime.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, $$"""
            {{people}}, d(k) AS (SELECT 0 UNION ALL SELECT k + 1 FROM d WHERE k < {{Days - 1}})
            INSERT INTO rollup_person_day(person_id, day, zone, zone_known, msgs, authored, deleted, edited, replies, forwarded, non_authored, with_attachments, with_links, chars, words,
                dm_msgs, group_msgs, server_msgs, day_only, reactions_given, mentions_made, first_ms, last_ms, hours, labels, conversations, guilds, labelset, source_seq, computed_at_ms)
            SELECT printf('p%05d', i), date('2025-10-08', '-' || (k * 3) || ' days'), 'UTC', 0, 24, 24, 0, 1, 5, 0, 0, 1, 1, 900, 180, 4, 0, 20, 0, 2, 1, 1759000000000 - k, 1759000000000 + k,
                '[1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1,1]', '{}', '{"discord:c' || (i % 50) || '":24}', '{"discord:g' || (i % 5) || '":20}', NULL, 1, 1 FROM n, d
            """));
    }

    public async Task RunAsync(int iteration)
    {
        clock.Advance(TimeSpan.FromDays(1));
        await QuietRuntime.RunJobAsync(runtime, clock, ProjectionModule.ModuleId, "daily");
    }

    public Task<string> OutputDigestAsync()
    {
        using var c = runtime.Stores.Intel.OpenRead();
        var rows = c.Query(null, "SELECT key, version, as_of_ms, source_seq, body FROM read_models ORDER BY model_id, key",
            r => $"{r.GetString(0)}|{r.GetInt64(1)}|{r.GetInt64(2)}|{r.GetInt64(3)}|{r.GetString(4)}");
        rows.AddRange(c.Query(null, "SELECT person_id, sort_name, msgs_total, msgs_30d, msgs_90d, as_of_ms, source_seq, card_json FROM projection_people ORDER BY person_id",
            r => string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.GetValue(i)))));
        return Task.FromResult($"{rows.Count} rows {Harness.Digest(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", rows)))}");
    }

    public async Task CleanupAsync() => await runtime.DisposeAsync();
}
