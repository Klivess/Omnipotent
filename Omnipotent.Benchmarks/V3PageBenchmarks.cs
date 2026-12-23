using System.Text;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Modules.Classification;
using Omnipotent.Services.OmniscienceV3.Modules.Rollups;
using Omnipotent.Services.OmniscienceV3.Modules.Signalling;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;

namespace Omnipotent.Benchmarks;

/// <summary>A v3 page read on a seeded engine whose background indexes are there, as they are minutes after a start.</summary>
public abstract class V3PageBenchmark : V3EngineBenchmark
{
    protected abstract Task SeedRowsAsync();

    protected override async Task SeedAsync()
    {
        await SeedRowsAsync();
        // By name: the engine from before these indexes has no such method, and is measured without them.
        if (typeof(ModuleHost).GetMethod("EnsureIndexesAsync")?.Invoke(Engine.Host, new object[] { CancellationToken.None }) is Task built) await built;
    }
}

/// <summary>The reply inbox, asked for less often than its five-minute memory of who Klives talks with.</summary>
public sealed class V3InboxBenchmark : V3PageBenchmark
{
    private readonly SignalsModule signals = new();
    private InboxPageDto? page;

    public override string Name => "requests/v3-inbox/open";
    public override string DataSize => "600,000 pair days, 120,000 of them Klives's over 1,000 days; 60,000 people; 400 open items";
    public override int WarmIterations => 20;
    protected override IReadOnlyList<IIntelModule> Modules => new IIntelModule[] { new ClassificationModule(), new RollupModule(), signals };

    protected override async Task SeedRowsAsync()
    {
        const string latency = "[0,3,1,0,2,0,0,1,0,0,0,0,0,0,0,0]";
        const string labels = """{"emotion":{"joy":3,"neutral":9,"anger":1},"act":{"statement":8,"question":4,"request":1},"sentiment":{"positive":4,"neutral":7,"negative":2}}""";
        await Engine.Stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, """
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 59999)
            INSERT INTO persons(person_id, created_at_ms, display_name, is_self) SELECT printf('person-%05d', i), 1, 'Person ' || i, i = 30000 FROM n
            """));
        await Engine.Stores.Intel.WriteAsync((c, tx) =>
        {
            void Pairs(int rows, string person, string partner, string day) => c.Exec(tx, $"""
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {rows - 1})
                INSERT OR IGNORE INTO rollup_pair_day(person_id, partner_id, day, replies, mentions, dm_msgs, reactions, latency_explicit, latency_implicit, labels, labelset, source_seq)
                SELECT printf('person-%05d', {person}), printf('person-%05d', {partner}), date('2025-10-09', '-' || ({day}) || ' days'), i % 5, i % 3, i % 7, i % 2, $l, $l, $j, 1, 1 FROM n
                """, ("$l", latency), ("$j", labels));
            Pairs(480_000, "i / 160", "(i * 7919) % 3000", "(i % 160) * 6");
            Pairs(60_000, "30000", "29941 + i / 1000", "i % 1000"); // the last partner is Klives himself
            Pairs(60_000, "29941 + i / 1000", "30000", "i % 1000");
            c.Exec(tx, $"""
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 399)
                INSERT INTO sig_inbox(item_id, kind, message_id, conversation_id, platform, person_id, sent_at_ms, state, reason, source_seq, created_at_ms, updated_at_ms, change_seq)
                SELECT printf('in-%04d', i), CASE i % 3 WHEN 0 THEN 'unanswered' ELSE 'question' END, 'm-' || i, 'c-' || (i % 50), 'discord', printf('person-%05d', 29900 + i % 150),
                       {Now} - 3600000 * (1 + i * 37 % 300), 'open', 'dm', i, 1, 1, i FROM n
                """);
        });
    }

    public override Task RunAsync(int iteration)
    {
        Clock.Advance(TimeSpan.FromMinutes(6));
        page = signals.Inbox("open", 20);
        return Task.CompletedTask;
    }

    public override Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(page!.Open + "|" + string.Join("|",
        page.Items.Select(i => FormattableString.Invariant($"{i.ItemId} {i.Strength:R} {i.Rank:R}"))))));
}
