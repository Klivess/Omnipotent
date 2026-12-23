using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Knowledge;
using Omnipotent.Services.OmniscienceV3.Knowledge.Api;
using Omnipotent.Services.OmniscienceV3.Knowledge.Deduction;
using Omnipotent.Services.OmniscienceV3.Knowledge.Entities;
using Omnipotent.Services.OmniscienceV3.Knowledge.Store;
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

/// <summary>Five pages of open review items and five of account suggestions, where many share a priority, each with the
/// named contexts (people, places, quoted messages, accounts) that its route adds. Without <paramref name="contexts"/>
/// only the pages are read: the difference is what the contexts cost.</summary>
public sealed class V3ReviewPagesBenchmark(bool contexts = true) : V3PageBenchmark
{
    private readonly IdentityModule identity = new();
    private readonly List<object> seen = new();

    public override string Name => contexts ? "requests/v3-review/five-pages" : "requests/v3-review/five-pages-without-contexts";
    public override string DataSize => "60,000 review items on 60,000 names, 25,000 open, in five priorities; 40,000 account suggestions; 120,000 messages, 80,000 accounts";
    public override int WarmIterations => 20;
    protected override IReadOnlyList<IIntelModule> Modules => new IIntelModule[] { new DeductionModule(), identity };

    protected override async Task SeedRowsAsync()
    {
        await Engine.Stores.Corpus.WriteAsync((c, tx) => SeedCorpus(c, tx));
        await Engine.Stores.Intel.WriteAsync((c, tx) => SeedIntel(c, tx));
    }

    private static void SeedCorpus(SqliteConnection c, SqliteTransaction tx)
    {
        void Rows(int count, string insert) => c.Exec(tx, $"WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {count - 1}) {insert} FROM n");
        Rows(3_000, "INSERT INTO persons(person_id, created_at_ms, display_name) SELECT 'person-' || i, 1, 'Person ' || i");
        Rows(3_000, "INSERT INTO person_canonical(person_id, canonical_id) SELECT 'person-' || i, 'person-' || i");
        Rows(20, "INSERT INTO guilds(guild_id, platform, name, first_seen_ms, last_seen_ms) SELECT 'guild-' || i, 'discord', 'Server ' || i, 1, 1");
        Rows(500, "INSERT INTO conversations(conversation_id, platform, kind, guild_id, title, first_seen_ms) SELECT 'chat-' || i, 'discord', 'text', 'guild-' || (i % 20), 'chat ' || i, 1");
        // The two sides of each account suggestion: discord:0.. and discord:100000...
        const string account = "(i % 40000 + 100000 * (i / 40000))";
        Rows(80_000, $"INSERT INTO identities(identity_id, platform, platform_user_id, person_id, kind, first_seen_ms, last_seen_ms) SELECT 'discord:' || {account}, 'discord', {account}, 'person-' || (i % 3000), 'user', 1, 1");
        foreach (string kind in new[] { "username", "display" })
            Rows(80_000, $"INSERT INTO identity_names(identity_id, name_kind, value, valid_from_ms, source_kind) SELECT 'discord:' || {account}, '{kind}', '{kind}-' || i, 1, 'import'");
        Rows(120_000, $"""
            INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, guild_id, author_identity_id, sent_at_ms, time_quality, order_key, current_version, content,
                first_source_kind, best_source_id, best_source_rank, ingested_at_ms, ingest_seq)
            SELECT 'message-' || i, 'discord', i, 'chat-' || (i % 500), 'guild-' || (i % 20), 'discord:' || (i % 40000), {Now} - 86400000 + i, 0, i, 1,
                'message ' || i || ' says something of ordinary length to somebody', 'import', 'seed', 0, 1, i
            """);
    }

    private static void SeedIntel(SqliteConnection c, SqliteTransaction tx)
    {
        c.Exec(tx, """
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 59999)
            INSERT INTO kn_review_items(item_id, kind, subject_id, natural_key, title, detail_json, priority, state, created_at_ms, updated_at_ms, source_seq)
            SELECT printf('rv_%08x', i * 2654435761 % 4294967296), 'alias', 'person-' || (i % 3000), 'key-' || i, 'Review item ' || i, '{"aliasId":"alias-' || i || '","text":"' || hex(zeroblob(200)) || '"}',
                   CASE i % 5 WHEN 0 THEN 0.8 WHEN 1 THEN 0.7 WHEN 2 THEN 0.5 WHEN 3 THEN 0.4 ELSE 0.3 END, CASE WHEN i % 12 < 5 THEN 'open' ELSE 'resolved' END, i, i, i FROM n
            """);
        // Each name with where it is used and the three messages it was learned from.
        c.Exec(tx, """
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 59999)
            INSERT INTO kn_aliases(alias_id, person_id, alias, alias_norm, name_kind, scope_kind, scope_id, valid_from_ms, first_seen_ms, last_seen_ms, usages, speakers, self_claims,
                probability, status, evidence_json, updated_at_ms, source_seq)
            SELECT 'alias-' || i, 'person-' || (i % 3000), 'Name ' || i, 'name ' || i, 'nickname', CASE i % 2 WHEN 0 THEN 'guild' ELSE 'conversation' END,
                CASE i % 2 WHEN 0 THEN 'guild-' || (i % 20) ELSE 'chat-' || (i % 500) END, 1, 1, 1, 3, 2, 0, 0.8, 'candidate',
                '[{"messageId":"message-' || (i * 2) || '","version":1},{"messageId":"message-' || (i * 2 + 1) || '","version":1},{"messageId":"message-' || (i * 7919 % 120000) || '","version":1}]', 1, i FROM n
            """);
        c.Exec(tx, """
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < 39999)
            INSERT INTO kn_identity_links(link_id, identity_a, identity_b, person_a, person_b, signals_json, independent_signals, probability, verdict, created_at_ms, updated_at_ms, source_seq)
            SELECT printf('ln_%08x', i * 2654435761 % 4294967296), 'discord:' || i, 'discord:' || (i + 100000), 'person-' || (i % 3000), 'person-' || (i % 2900 + 50), '[]', 2,
                   round(0.5 + (i * 7919 % 500) / 1000.0, 3), CASE i % 4 WHEN 0 THEN 'rejected' ELSE 'suggested' END, i, i, i FROM n
            """);
    }

    public override Task RunAsync(int iteration)
    {
        seen.Clear();
        var queue = new ReviewQueue(Engine.Stores, Clock);
        string? items = null, links = null;
        for (int page = 0; page < 5; page++)
        {
            (var reviews, items) = queue.Page("open", null, null, byAge: false, items, 50);
            (var suggestions, links) = identity.Page("suggested", null, links, 50);
            seen.AddRange(new object[] { reviews, items ?? "", suggestions, links ?? "" });
            if (!contexts) continue;
            var named = new ReviewContexts(KnowledgeKit.For(Engine.Host.Context), Engine.Stores);
            seen.Add(named.Dtos(reviews));
            seen.Add(named.Accounts(suggestions.SelectMany(l => new[] { l.IdentityA, l.IdentityB }).ToList()));
        }
        return Task.CompletedTask;
    }

    public override Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(JsonSerializer.SerializeToUtf8Bytes(seen)));
}

/// <summary>The first and last event number, as asked for by every status answer, stream connection and playbook tick.</summary>
public sealed class V3EventBoundsBenchmark : V3EngineBenchmark
{
    private const int Events = 327_000;
    private string bounds = "";

    public override string Name => "requests/v3-status/event-bounds";
    public override string DataSize => $"{Events:N0} events of the last week";
    public override int WarmIterations => 50;
    protected override IReadOnlyList<IIntelModule> Modules => Array.Empty<IIntelModule>();

    protected override Task SeedAsync() => Engine.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, $"""
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {Events})
        INSERT INTO stream_events(event_id, at_ms, topic, payload_json) SELECT 1440635 + i, {Now} - 600000000 + i * 1800, 'job.progress', '"' || hex(zeroblob(100)) || '"' FROM n
        """));

    public override Task RunAsync(int iteration) { bounds = Engine.Host.Events.Bounds().ToString(); return Task.CompletedTask; }

    public override Task<string> OutputDigestAsync() => Task.FromResult(bounds);
}
