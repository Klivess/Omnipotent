using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Modules.Classification;
using Omnipotent.Services.OmniscienceV3.Modules.Rollups;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Benchmarks;

/// <summary>The daily time zone pass when every person's months read the same as the day before.</summary>
public sealed class ZonesUnchangedBenchmark : IBenchmark
{
    private const int People = 5_000, Months = 6;
    private readonly FixedClock clock = new(1_760_000_000_000);
    private V3Runtime runtime = null!;

    public string Name => "data/v3-rollups/zones-unchanged";
    public string DataSize => $"{People:N0} people with {Months} months each, nothing changed";
    public int WarmIterations => 3;

    public async Task SetupAsync(string workDirectory)
    {
        runtime = await QuietRuntime.StartAsync(workDirectory, clock, new ClassificationModule(), new RollupModule());
        // A tenth of the people write enough for a zone, at one of 24 offsets; the rest stay unknown, as most do.
        string Slots(int shift, int scale) => "[" + string.Join(",", Enumerable.Range(0, 96).Select(q => (int)(ZoneInference.DiurnalTemplate[(q / 4 + shift) % 24] * scale))) + "]";
        await runtime.Stores.Intel.WriteAsync((c, tx) =>
        {
            using var put = new PreparedStatement(c, tx, "INSERT INTO rollup_slots(person_id, month, msgs, days, slots, week_hours, source_seq) VALUES($p,$m,$n,$d,$s,'[]',1)", "$p", "$m", "$n", "$d", "$s");
            for (int p = 0; p < People; p++)
            {
                bool busy = p % 10 == 0;
                string slots = Slots(p / 10 % 24, busy ? 10 : 2);
                for (int m = 1; m <= Months; m++) put.Run($"p{p:00000}", $"2025-{m:00}", busy ? 550 : 60, busy ? 25 : 5, slots);
            }
        });
        await RunAsync(-1); // the first pass writes them all
    }

    public async Task RunAsync(int iteration)
    {
        clock.Advance(TimeSpan.FromDays(1));
        await QuietRuntime.RunJobAsync(runtime, clock, RollupModule.ModuleId, "zones");
    }

    public Task<string> OutputDigestAsync()
    {
        using var c = runtime.Stores.Intel.OpenRead();
        var rows = c.Query(null, "SELECT person_id, month, quote(zone), quote(offset_minutes), quote(confidence), method, quote(alternatives), computed_at_ms FROM rollup_zones ORDER BY person_id, month",
            r => string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.GetValue(i))));
        return Task.FromResult($"{rows.Count} months {Harness.Digest(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", rows)))}");
    }

    public async Task CleanupAsync() => await runtime.DisposeAsync();
}
