using System.Reflection;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.Tripwires;

namespace Omnipotent.Benchmarks;

/// <summary>
/// The minute's refresh of every tripwire's summary, none of them tripped in the last month. The loop itself waits on a
/// timer, so its steps are done here: the quiet summaries are kept when the store can do that (found by name, so that
/// this also runs on the code before it), and the rest are refreshed.
/// </summary>
public sealed class TripwireMinutePassBenchmark : IBenchmark
{
    private const int Tripwires = 300, Events = 200_000;
    private static readonly MethodInfo? KeepQuiet = typeof(TripwireStore).GetMethod("KeepQuietSummariesAsync");
    private TripwireStore store = null!;

    public string Name => "data/tripwires/minute-pass-quiet";
    public string DataSize => $"{Tripwires} tripwires, {Events:N0} events, none in the last 31 days";
    public int WarmIterations => 5;

    public async Task SetupAsync(string workDirectory)
    {
        store = new TripwireStore(Path.Combine(workDirectory, "tripwires.db"));
        await store.InitialiseAsync();
        for (int i = 0; i < Tripwires; i++)
            await store.CreateAsync("Tripwire " + i, "bench", new TripwireSettings(), new[] { new TripwireTarget { Label = "Main", DestinationUrl = "https://example.com" } });
        using var c = Open();
        using var tx = c.BeginTransaction();
        c.Exec(tx, "CREATE TEMP TABLE w AS SELECT row_number() OVER (ORDER BY created_utc, id) - 1 AS n, id, (SELECT t.id FROM tripwire_targets t WHERE t.tripwire_id=tripwires.id) AS target FROM tripwires");
        c.Exec(tx, "CREATE UNIQUE INDEX temp.w_n ON w(n)");
        c.Exec(tx, $"""
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {Events - 1})
            INSERT INTO tripwire_events(id, tripwire_id, target_id, tripped_utc, ip_address, visitor_hash, country, user_agent, browser, operating_system, device_type, is_unique)
            SELECT printf('%032x', n.i), w.id, w.target, strftime('%Y-%m-%dT%H:%M:%S', 'now', '-' || (31 * 86400 + 3600 + n.i * 20) || ' seconds') || '.0000000+00:00',
                '203.0.113.' || (n.i % 250), printf('%064x', n.i % 9000), 'Country ' || (n.i % 30), printf('%.*c', 120, 'u'), 'Chrome', 'Windows', CASE n.i % 3 WHEN 0 THEN 'Mobile' ELSE 'Desktop' END, 1
            FROM n JOIN w ON w.n = n.i % {Tripwires}
            """);
        c.Exec(tx, """
            UPDATE tripwires SET total_trips=(SELECT COUNT(*) FROM tripwire_events e WHERE e.tripwire_id=tripwires.id),
                retained_event_count=(SELECT COUNT(*) FROM tripwire_events e WHERE e.tripwire_id=tripwires.id),
                last_tripped_utc=(SELECT MAX(tripped_utc) FROM tripwire_events e WHERE e.tripwire_id=tripwires.id)
            """);
        tx.Commit();
        // As after a start: every summary is worked out once.
        foreach (string id in await store.ListTripwireIdsAsync()) await store.RefreshSummarySnapshotAsync(id);
    }

    public async Task RunAsync(int iteration)
    {
        var ids = await store.ListTripwireIdsAsync();
        var kept = KeepQuiet == null ? new HashSet<string>() : await (Task<HashSet<string>>)KeepQuiet.Invoke(store, new object[] { ids, CancellationToken.None })!;
        foreach (string id in ids)
            if (!kept.Contains(id)) await store.RefreshSummarySnapshotAsync(id);
    }

    /// <summary>Without the ids and times, which differ from run to run.</summary>
    public async Task<string> OutputDigestAsync()
    {
        int fresh = 0;
        foreach (string id in await store.ListTripwireIdsAsync()) if (await store.GetSummarySnapshotJsonAsync(id) != null) fresh++;
        using var c = Open();
        var rows = c.Query(null, "SELECT json_remove(summary_json, '$.lastTrippedUtc') AS summary FROM tripwire_summary_snapshots ORDER BY summary", r => r.GetString(0));
        return $"{rows.Count} summaries, {fresh} fresh, {Harness.Digest(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", rows)))}";
    }

    public Task CleanupAsync()
    {
        store.Dispose();
        SqliteConnection.ClearAllPools();
        return Task.CompletedTask;
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection("Data Source=" + store.DbPath);
        c.Open();
        return c;
    }
}
