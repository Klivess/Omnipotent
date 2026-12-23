using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Modules.Links;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Benchmarks;

/// <summary>The link scan after 200 messages were edited without a change to their links, each link shared 1,000 times.
/// Each call includes writing the 200 edits, which costs the same before and after.</summary>
public sealed class LinksScanBenchmark : IBenchmark
{
    private const int Urls = 200, SharesEach = 1_000, Edits = 200;
    private readonly FixedClock clock = new(1_760_000_000_000);
    private V3Runtime runtime = null!;

    public string Name => "data/v3-links/scan-edits-that-keep-their-links";
    public string DataSize => $"{Urls * SharesEach:N0} shares of {Urls} links, {Edits} edits a call";
    public int WarmIterations => 20;

    public async Task SetupAsync(string workDirectory)
    {
        runtime = await QuietRuntime.StartAsync(workDirectory, clock, new LinksModule());
        var links = Enumerable.Range(0, Urls).Select(j => LinkParser.Parse("https://example.com/page" + j)!).ToList();
        string numbers = $"WITH RECURSIVE n(k) AS (SELECT 0 UNION ALL SELECT k + 1 FROM n WHERE k < {SharesEach - 1})";
        await runtime.Stores.Corpus.WriteAsync((c, tx) =>
        {
            for (int p = 0; p < 300; p++)
            {
                c.Exec(tx, "INSERT INTO persons(person_id, created_at_ms) VALUES($p,1)", ("$p", "p" + p));
                c.Exec(tx, "INSERT INTO person_canonical(person_id, canonical_id) VALUES($p,$p)", ("$p", "p" + p));
                c.Exec(tx, "INSERT INTO identities(identity_id, platform, platform_user_id, person_id, kind, first_seen_ms, last_seen_ms) VALUES($i,'discord',$u,$p,'user',1,1)",
                    ("$i", "discord:u" + p), ("$u", "u" + p), ("$p", "p" + p));
            }
            for (int j = 0; j < Urls; j++)
                c.Exec(tx, $"""
                    {numbers}
                    INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, author_identity_id, sent_at_ms, time_quality, order_key, current_version, content,
                        first_source_kind, best_source_id, best_source_rank, ingested_at_ms, ingest_seq)
                    SELECT 'discord:m' || (k * {Urls} + $j), 'discord', 'm' || (k * {Urls} + $j), 'discord:c1', 'discord:u' || (k % 300), k * {Urls} + $j, 0, k, 1, 'see ' || $url, 'live', 'bench', 0, 1, 1 FROM n
                    """, ("$j", j), ("$url", links[j].Url));
        });
        await runtime.Stores.Intel.WriteAsync((c, tx) =>
        {
            for (int j = 0; j < Urls; j++)
            {
                var l = links[j];
                c.Exec(tx, """
                    INSERT INTO link_urls(url_id, url, host, site, provider, kind, sensitive, unfurl_state, shares, sharers, first_shared_ms, last_shared_ms)
                    VALUES($i,$u,$h,$s,$p,$k,0,'none',$n,300,$f,$t)
                    """, ("$i", l.UrlId), ("$u", l.Url), ("$h", l.Host), ("$s", l.Site), ("$p", l.Provider), ("$k", l.Kind), ("$n", SharesEach), ("$f", j), ("$t", (SharesEach - 1) * Urls + j));
                c.Exec(tx, $"""
                    {numbers}
                    INSERT INTO link_shares(message_id, url_id, person_id, conversation_id, guild_id, at_ms, idx)
                    SELECT 'discord:m' || (k * {Urls} + $j), $u, 'p' || (k % 300), 'discord:c1', NULL, k * {Urls} + $j, 0 FROM n
                    """, ("$j", j), ("$u", l.UrlId));
            }
        });
    }

    public async Task RunAsync(int iteration)
    {
        await runtime.Stores.Corpus.WriteAsync((c, tx) =>
        {
            for (int e = 0; e < Edits; e++)
            {
                string id = "discord:m" + (iteration * Edits + e);
                c.Exec(tx, "UPDATE messages SET content=content || ' (edited)', current_version=current_version+1 WHERE message_id=$m", ("$m", id));
                ChangeLog.Append(c, tx, clock.NowMs, ChangeKinds.MessageVersion, id, null, null, SourceKinds.Live);
            }
        });
        await QuietRuntime.RunJobAsync(runtime, clock, LinksModule.ModuleId, LinksModule.ScanKind);
    }

    public Task<string> OutputDigestAsync()
    {
        using var c = runtime.Stores.Intel.OpenRead();
        return Task.FromResult(c.Scalar<string>(null, """
            SELECT (SELECT COUNT(*) || ' shares, last ' || MAX(at_ms) || ', ' || COUNT(DISTINCT person_id) || ' people' FROM link_shares)
                || '; ' || (SELECT COUNT(*) || ' links, ' || SUM(shares) || ' shares, ' || SUM(sharers) || ' sharers, ' || SUM(first_shared_ms) || '-' || SUM(last_shared_ms) FROM link_urls)
                || '; at ' || (SELECT value FROM link_state WHERE name='changes')
            """)!);
    }

    public async Task CleanupAsync() => await runtime.DisposeAsync();
}
