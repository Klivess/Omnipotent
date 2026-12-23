using System.Collections.Concurrent;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Modules.Rollups;
using Omnipotent.Services.OmniscienceV3.Modules.Signalling;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Tests.OmniscienceV3.Storage
{
    /// <summary>Indexes built behind the start: they change what an answer costs, never what it is.</summary>
    [Collection(nameof(EngineKnobsCollection))]
    public class BackgroundIndexTests : IAsyncLifetime
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_indexes_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(1_760_000_000_000);
        private readonly ConcurrentQueue<string> logs = new(), errors = new();
        private OmniscienceStores stores = null!;

        public async Task InitializeAsync() => stores = await OmniscienceStores.OpenAsync(new StorePaths(root), clock);

        public async Task DisposeAsync()
        {
            await stores.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { /* lingering handle on Windows; unique temp dir */ }
        }

        private Task EnsureAsync() => BackgroundIndexes.EnsureAsync(stores, logs.Enqueue, (m, _) => errors.Enqueue(m));

        private static bool HasIndex(SqliteStore store, string name)
        {
            using var c = store.OpenRead();
            return c.Scalar<long>(null, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name=$n", ("$n", name)) == 1;
        }

        private static string Plan(SqliteStore store, string sql, params (string, object?)[] args)
        {
            using var c = store.OpenRead();
            return string.Join("; ", c.Query(null, "EXPLAIN QUERY PLAN " + sql, r => r.GetString(3), args));
        }

        [Fact]
        public async Task WhatAPersonAndEachPartnerExchanged_IsWhatTheFullReadSays_BeforeAndAfterTheIndex()
        {
            await stores.Intel.ApplyMigrationsAsync(new RollupModule().IntelMigrations);
            var random = new Random(7);
            await stores.Intel.WriteAsync((c, tx) =>
            {
                void Cell(string person, string partner, int day, int replies, int mentions, int dms, int reactions) => c.Exec(tx, """
                    INSERT OR IGNORE INTO rollup_pair_day(person_id, partner_id, day, replies, mentions, dm_msgs, reactions, latency_explicit, latency_implicit, labels, labelset, source_seq)
                    VALUES($p,$q,$d,$r,$m,$dm,$re,'[1,2]','[]','{"emotion":{"joy":2}}',1,1)
                    """, ("$p", person), ("$q", partner), ("$d", $"2025-0{1 + day / 28}-{1 + day % 28:00}"), ("$r", replies), ("$m", mentions), ("$dm", dms), ("$re", reactions));
                for (int i = 0; i < 600; i++)
                    Cell("p" + random.Next(6), "p" + random.Next(6), random.Next(200), random.Next(4), random.Next(4), random.Next(4), random.Next(4));
                Cell("p0", "silent", 199, 0, 0, 0, 0);       // counted, with nothing
                Cell("p0", "long-ago", 0, 5, 5, 5, 5);       // outside the range
                Cell("only-incoming", "p0", 199, 1, 2, 3, 4);
                Cell("p0", "p0", 198, 1, 1, 1, 1);           // himself, seen from both sides
            });

            void Same()
            {
                using var c = stores.Intel.OpenRead();
                foreach (string person in new[] { "p0", "p1", "p5", "silent", "nobody" })
                    foreach (string from in new[] { "2025-01-02", "2025-05-15", "2025-08-04", "2026-01-01" })
                        Assert.Equal(RollupReader.Pairs(c, person, from).ToDictionary(p => p.Partner, p => p.Interactions).OrderBy(p => p.Key, StringComparer.Ordinal),
                            RollupReader.Interactions(c, person, from).OrderBy(p => p.Key, StringComparer.Ordinal));
                Assert.Equal(0, RollupReader.Interactions(c, "p0", "2025-08-04")["silent"]);
                Assert.Equal(10, RollupReader.Interactions(c, "p0", "2025-08-04")["only-incoming"]);
            }

            Same();
            await EnsureAsync();
            Same();
            Assert.Empty(errors);
            Assert.Contains("COVERING INDEX ix_rollup_pair_partner_sums (partner_id=? AND day>?)",
                Plan(stores.Intel, RollupReader.InteractionsSql("partner_id", "person_id"), ("$p", "p0"), ("$a", "2025-05-15")));
            // His own direction is bounded by his history, not by the days asked for: one range of the table, never all of it.
            string own = Plan(stores.Intel, RollupReader.InteractionsSql("person_id", "partner_id"), ("$p", "p0"), ("$a", "2025-05-15"));
            Assert.Contains("person_id=?", own);
            Assert.DoesNotContain("SCAN rollup_pair_day", own);

            // A cell written afterwards is in the next answer.
            await stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "UPDATE rollup_pair_day SET replies = replies + 7 WHERE person_id='only-incoming'"));
            Same2(17);
            void Same2(int expected)
            {
                using var c = stores.Intel.OpenRead();
                Assert.Equal(expected, RollupReader.Interactions(c, "p0", "2025-08-04")["only-incoming"]);
            }
        }

        [Fact]
        public async Task AnIndexTakesThePlaceOfTheOneItReplaces_Once_AndAgainInARestoredOlderFile()
        {
            await stores.Intel.ApplyMigrationsAsync(new RollupModule().IntelMigrations);
            Assert.True(HasIndex(stores.Intel, "ix_rollup_pair_partner"));
            await EnsureAsync();
            foreach (var index in BackgroundIndexes.All.Where(i => i.Table is "persons" or "rollup_pair_day"))
            {
                var store = stores.All.First(s => s.Name == index.Store);
                Assert.True(HasIndex(store, index.Name));
                if (index.Replaces != null) Assert.False(HasIndex(store, index.Replaces));
            }
            Assert.Contains("ix_persons_self", Plan(stores.Corpus, SignalsModule.SelfSql));

            // Every later start only looks: each build leaves a line, and there is no new one.
            int said = logs.Count;
            Assert.True(said >= 2);
            await EnsureAsync();
            Assert.Equal(said, logs.Count);

            // The file as an older build left it.
            await stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DROP INDEX ix_rollup_pair_partner_sums; CREATE INDEX ix_rollup_pair_partner ON rollup_pair_day(partner_id, day);"));
            await EnsureAsync();
            Assert.True(HasIndex(stores.Intel, "ix_rollup_pair_partner_sums"));
            Assert.False(HasIndex(stores.Intel, "ix_rollup_pair_partner"));
            Assert.Empty(errors);
        }

        [Fact]
        public async Task AnIndexThatCannotBeBuilt_IsSaid_LeavesTheOldOne_AndIsBuiltTheNextTime()
        {
            await stores.Intel.ApplyMigrationsAsync(new RollupModule().IntelMigrations);
            await stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "CREATE TABLE ix_rollup_pair_partner_sums(x)")); // the name is taken
            await EnsureAsync();
            Assert.Contains("ix_rollup_pair_partner_sums", Assert.Single(errors));
            Assert.True(HasIndex(stores.Intel, "ix_rollup_pair_partner"));
            Assert.True(HasIndex(stores.Corpus, "ix_persons_self"));

            await stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DROP TABLE ix_rollup_pair_partner_sums"));
            await EnsureAsync();
            Assert.Single(errors);
            Assert.True(HasIndex(stores.Intel, "ix_rollup_pair_partner_sums"));
        }

        [Fact]
        public async Task TheRunningKernelBuildsThem_BehindItsStart()
        {
            var before = ModuleHost.IndexesAfter;
            ModuleHost.IndexesAfter = TimeSpan.Zero;
            try
            {
                await using var host = new ModuleHost(stores, clock, new KernelOptions { StartWorkers = false }, logs.Enqueue, (m, _) => errors.Enqueue(m));
                await host.StartAsync();
                for (int i = 0; i < 500 && !HasIndex(stores.Corpus, "ix_persons_self"); i++) await Task.Delay(20);
                Assert.True(HasIndex(stores.Corpus, "ix_persons_self"));
            }
            finally { ModuleHost.IndexesAfter = before; }
            Assert.Empty(errors);
        }
    }
}
