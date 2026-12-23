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
        private readonly (TimeSpan Hold, int Rows, TimeSpan After) before = (BackgroundIndexes.LongestHold, BackgroundIndexes.MaxRows, ModuleHost.IndexesAfter);
        private OmniscienceStores stores = null!;

        public async Task InitializeAsync() => stores = await OmniscienceStores.OpenAsync(new StorePaths(root), clock);

        public async Task DisposeAsync()
        {
            (BackgroundIndexes.LongestHold, BackgroundIndexes.MaxRows, ModuleHost.IndexesAfter) = before;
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
            ModuleHost.IndexesAfter = TimeSpan.Zero;
            await using (var host = new ModuleHost(stores, clock, new KernelOptions { StartWorkers = false }, logs.Enqueue, (m, _) => errors.Enqueue(m)))
            {
                await host.StartAsync();
                for (int i = 0; i < 500 && !HasIndex(stores.Corpus, "ix_persons_self"); i++) await Task.Delay(20);
                Assert.True(HasIndex(stores.Corpus, "ix_persons_self"));
            }
            Assert.Empty(errors);
        }

        // ── a build is bounded, stoppable, and alone ─────────────────────────────

        private const string New = "ix_rollup_pair_partner_sums", Old = "ix_rollup_pair_partner";

        private async Task SeedPairsAsync(int rows)
        {
            await stores.Intel.ApplyMigrationsAsync(new RollupModule().IntelMigrations);
            await stores.Intel.WriteAsync((c, tx) => c.Exec(tx, $"""
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {rows - 1})
                INSERT INTO rollup_pair_day(person_id, partner_id, day, replies, mentions, dm_msgs, reactions, latency_explicit, latency_implicit, labels, labelset, source_seq)
                SELECT 'p' || (i % 300), 'p' || (i * 7919 % 3001), printf('d%07d', i), 1, 1, 1, 1, '[1,2]', '[]', '[]', 1, 1 FROM n
                """));
        }

        private static Task NoteAsync(SqliteStore store, string id) => store.WriteAsync((c, tx) =>
            c.Exec(tx, "INSERT INTO module_state(module_id, version, updated_at_ms) VALUES($i,1,1)", ("$i", id)));

        private long Notes()
        {
            using var c = stores.Intel.OpenRead();
            return c.Scalar<long>(null, "SELECT COUNT(*) FROM module_state WHERE module_id LIKE 'note%'");
        }

        private static async Task UntilAsync(Func<bool> reached)
        {
            for (int i = 0; i < 1000 && !reached(); i++) await Task.Delay(10);
            Assert.True(reached());
        }

        [Fact]
        public async Task ABuildThatTakesTooLong_IsUndone_AndEveryWriteAroundItSucceeds()
        {
            await SeedPairsAsync(20_000);
            BackgroundIndexes.LongestHold = TimeSpan.Zero;

            // The writer is held, so that the build stands in the queue between two ordinary writes.
            using var go = new ManualResetEventSlim();
            var held = stores.Intel.WriteAsync((c, tx) => { go.Wait(TimeSpan.FromSeconds(30)); });
            var ahead = NoteAsync(stores.Intel, "note-ahead");
            var build = EnsureAsync();
            await UntilAsync(() => stores.Intel.GetHealth().PendingWrites == 3);
            var behind = NoteAsync(stores.Intel, "note-behind");
            go.Set();
            await Task.WhenAll(held, ahead, build, behind);

            Assert.Contains(New, Assert.Single(errors));
            Assert.Equal((false, true), (HasIndex(stores.Intel, New), HasIndex(stores.Intel, Old)));
            Assert.Equal(2, Notes());

            // The writer's connection is as it was: a long write is not stopped by what was set for the build.
            await stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "UPDATE rollup_pair_day SET replies = replies + 1"));
            using (var c = stores.Intel.OpenRead())
                Assert.Equal(40_000, c.Scalar<long>(null, "SELECT SUM(replies) FROM rollup_pair_day"));

            BackgroundIndexes.LongestHold = before.Hold;
            await EnsureAsync();
            Assert.Single(errors);
            Assert.Equal((true, false), (HasIndex(stores.Intel, New), HasIndex(stores.Intel, Old)));
        }

        [Fact]
        public async Task ABuildThatNeverFits_IsTriedAtAFewStarts_ThenLeftWithOneLineAStart()
        {
            await SeedPairsAsync(20_000);
            BackgroundIndexes.LongestHold = TimeSpan.Zero;
            for (int i = 0; i < BackgroundIndexes.MaxTries; i++) await EnsureAsync();
            Assert.Equal(BackgroundIndexes.MaxTries, errors.Count);

            BackgroundIndexes.LongestHold = before.Hold; // it would fit now, and is still left alone
            logs.Clear();
            await EnsureAsync();
            Assert.Equal(BackgroundIndexes.MaxTries, errors.Count);
            Assert.Contains(New, Assert.Single(logs));
            Assert.False(HasIndex(stores.Intel, New));

            File.Delete(Path.Combine(root, BackgroundIndexes.TriesFile));
            await EnsureAsync();
            Assert.True(HasIndex(stores.Intel, New));
        }

        [Fact]
        public async Task ATableOverTheRowLimit_KeepsItsOldIndex_AndIsNotCountedAsAFailure()
        {
            await SeedPairsAsync(500);
            BackgroundIndexes.MaxRows = 499;
            await EnsureAsync();
            Assert.Contains(logs, l => l.Contains(New) && l.Contains("more than 499 rows"));
            Assert.Equal((false, true), (HasIndex(stores.Intel, New), HasIndex(stores.Intel, Old)));
            BackgroundIndexes.MaxRows = 500;
            await EnsureAsync();
            Assert.Equal((true, false), (HasIndex(stores.Intel, New), HasIndex(stores.Intel, Old)));
            Assert.Empty(errors);
        }

        [Fact]
        public async Task AStatementStoppedByAShutdown_IsACancellation_AndIsUndone()
        {
            await SeedPairsAsync(20_000);
            using var stop = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stores.Intel.WriteAloneAsync((c, tx) =>
            {
                stop.Cancel(); // the write has begun: only the statement itself can stop now
                BackgroundIndexes.ExecWithin(c, tx, "CREATE INDEX ix_stopped ON rollup_pair_day(day)", TimeSpan.FromMinutes(1), stop.Token);
                return true;
            }));
            Assert.False(HasIndex(stores.Intel, "ix_stopped"));
            await NoteAsync(stores.Intel, "note-after");
            Assert.Equal(1, Notes());
        }

        [Fact]
        public async Task StoppingTheKernelDuringABuild_EndsSoon_LetsGoOfTheFiles_AndTheNextStartBuildsIt()
        {
            await SeedPairsAsync(200_000);
            ModuleHost.IndexesAfter = TimeSpan.Zero;
            var host = new ModuleHost(stores, clock, new KernelOptions { StartWorkers = false }, logs.Enqueue, (m, _) => errors.Enqueue(m));
            await host.StartAsync();
            await UntilAsync(() => HasIndex(stores.Corpus, "ix_persons_self")); // the pairs are next
            await UntilAsync(() => stores.Intel.HasPendingWrites || HasIndex(stores.Intel, New));
            await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            await stores.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));

            stores = await OmniscienceStores.OpenAsync(new StorePaths(root), clock, lockWait: TimeSpan.FromSeconds(5));
            Assert.True(HasIndex(stores.Intel, New) || HasIndex(stores.Intel, Old));
            await EnsureAsync();
            Assert.Equal((true, false), (HasIndex(stores.Intel, New), HasIndex(stores.Intel, Old)));
            Assert.Empty(errors);
        }

        [Fact]
        public async Task AWriteThatIsAlone_FailsWithItsOwnError_AndTakesNoOtherWithIt()
        {
            using var go = new ManualResetEventSlim();
            var held = stores.Intel.WriteAsync((c, tx) => { go.Wait(TimeSpan.FromSeconds(30)); });
            var ahead = NoteAsync(stores.Intel, "note-1");
            var alone = stores.Intel.WriteAloneAsync<int>((c, tx) =>
            {
                c.Exec(tx, "INSERT INTO module_state(module_id, version, updated_at_ms) VALUES('note-lost',1,1)");
                throw new InvalidDataException("no");
            });
            var behind = NoteAsync(stores.Intel, "note-2");
            go.Set();
            await Assert.ThrowsAsync<InvalidDataException>(() => alone);
            await Task.WhenAll(held, ahead, behind);
            Assert.Equal(2, Notes());
        }

        [Fact]
        public async Task TheReadBeforeABuild_WalksTheTableItself_InTheOrderItIsStored()
        {
            await SeedPairsAsync(10);
            foreach (var index in BackgroundIndexes.All.Where(i => i.Table is "persons" or "rollup_pair_day"))
            {
                var store = stores.All.First(s => s.Name == index.Store);
                string next = Plan(store, BackgroundIndexes.ReadSql(index, first: false), ("$k0", index.Key == "rowid" ? 0L : "p1"), ("$k1", "p1"), ("$k2", "d"));
                Assert.Contains("PRIMARY KEY", next);
                foreach (string plan in new[] { next, Plan(store, BackgroundIndexes.ReadSql(index, first: true)) })
                {
                    Assert.DoesNotContain("TEMP B-TREE", plan);
                    Assert.DoesNotContain("INDEX", plan);
                }
            }
        }
    }
}
