using System.Text;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.Omniscience;
using Omnipotent.Services.Omniscience.Analytics;
using Omnipotent.Services.Omniscience.Scheduling;

namespace Omnipotent.Benchmarks;

/// <summary>A migrated v2 omniscience.db in the work directory.</summary>
public abstract class OmniscienceDbBenchmark : IBenchmark
{
    protected const long Now = 1_794_600_000_000;
    protected OmniscienceDb Db = null!;
    protected string Output = "";

    public abstract string Name { get; }
    public abstract string DataSize { get; }
    public abstract int WarmIterations { get; }

    public async Task SetupAsync(string workDirectory)
    {
        Db = new OmniscienceDb(Path.Combine(workDirectory, "omniscience.db"));
        Db.Migrate();
        await SeedAsync();
    }

    protected abstract Task SeedAsync();
    public abstract Task RunAsync(int iteration);
    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(Output)));

    public Task CleanupAsync()
    {
        SqliteConnection.ClearAllPools();
        return Task.CompletedTask;
    }

    protected void Exec(string sql)
    {
        using var conn = Db.Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 0;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }
}

/// <summary>The profile-target list the cache warmer rebuilds all day.</summary>
public sealed class OmniscienceProfileTargetsBenchmark : OmniscienceDbBenchmark
{
    private const int People = 60, Targets = 40, Messages = 600_000;
    private OmniscienceScheduler scheduler = null!;
    public override string Name => "omniscience/v2/profile-targets-rebuild";
    public override string DataSize => $"{Targets} targets, {Messages:N0} messages by {People} people";
    public override int WarmIterations => 30;

    protected override async Task SeedAsync()
    {
        Exec($"""
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {People - 1})
            INSERT INTO persons(person_id, display_name, tier, created_at, updated_at) SELECT 'p' || i, 'Person ' || i, 'tracked', 0, 0 FROM n;
            INSERT INTO platform_identities(identity_id, person_id, platform, platform_user_id)
            SELECT 'i' || substr(person_id, 2), person_id, 'discord', 'u' || substr(person_id, 2) FROM persons;
            INSERT INTO person_profile_targets(person_id, enabled, added_at, updated_at)
            SELECT person_id, 1, 0, CAST(substr(person_id, 2) AS INTEGER) FROM persons WHERE CAST(substr(person_id, 2) AS INTEGER) < {Targets};
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {Messages - 1})
            INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, author_identity_id, sent_at, content, captured_at)
            SELECT 'discord:' || (1000000000000000000 + i), 'discord', CAST(1000000000000000000 + i AS TEXT), 'c' || (i % 50), 'i' || (i * 7 % {People}), {Now} + i, 'hello', {Now} + i FROM n;
            """);
        await new ActivitySummaryStore(Db).EnsureBackfilledAsync();
        var service = new Omnipotent.Services.Omniscience.Omniscience();
        typeof(Omnipotent.Services.Omniscience.Omniscience).GetProperty("Db")!.SetValue(service, Db);
        scheduler = new OmniscienceScheduler(service, null!, null!);
    }

    public override Task RunAsync(int iteration)
    {
        Output = scheduler.GetProfileTargetsJson().ToString(Newtonsoft.Json.Formatting.None);
        return Task.CompletedTask;
    }
}

/// <summary>The briefing preview, recomposed every two minutes.</summary>
public sealed class OmniscienceBriefingComposeBenchmark : OmniscienceDbBenchmark
{
    private const int Facts = 100_000, New = 200;
    public override string Name => "omniscience/v2/briefing-compose";
    public override string DataSize => $"{Facts:N0} facts, {New} of them from today";
    public override int WarmIterations => 30;

    protected override Task SeedAsync()
    {
        Exec($"""
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {Facts - 1})
            INSERT INTO person_facts(fact_id, person_id, category, fact_text, confidence, status, evidence_message_ids_json, extracted_by, created_at, updated_at)
            SELECT printf('%032d', i), 'p' || (i % 500), 'misc', 'has said that they like thing number ' || i, 0.5 + 0.1 * (i % 4), 'active',
                   '["' || printf('%0300d', i) || '"]', 'extraction',
                   CASE WHEN i >= {Facts - New} THEN {Now} - 3600000 ELSE {Now} - 2592000000 + i END, {Now} FROM n;
            """);
        return Task.CompletedTask;
    }

    public override Task RunAsync(int iteration)
    {
        Output = new DailyBriefing(null!, Db).Compose(Now);
        return Task.CompletedTask;
    }
}
