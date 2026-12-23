using System.Text.Json;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceV3.Kernel.Tactics;
using Omnipotent.Services.OmniscienceV3.Replica;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Legacy;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;
using Omnipotent.Tests.OmniscienceV3.Replica;
using LegacyDb = Omnipotent.Services.OmniscienceCapture.OmniscienceDb;

namespace Omnipotent.Tests.AuditFixes.P054_OmniscienceV3
{
    /// <summary>The v2 shadow tail leaves v3's own decisions alone (merges, conversation names, replica chats). Synthetic data only.</summary>
    public class LegacyTailTests : IAsyncLifetime
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_p054_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(Instant.FromUtc(new DateTime(2024, 11, 5, 12, 0, 0, DateTimeKind.Utc)));
        private OmniscienceStores stores = null!;
        private string legacyPath = null!;
        private static readonly long T0 = Instant.FromUtc(new DateTime(2024, 1, 14, 12, 0, 0, DateTimeKind.Utc));

        public async Task InitializeAsync()
        {
            Directory.CreateDirectory(root);
            legacyPath = Path.Combine(root, "omniscience.db");
            new LegacyDb(legacyPath).Migrate();
            stores = await OmniscienceStores.OpenAsync(new StorePaths(Path.Combine(root, "v3")), clock);
        }

        public async Task DisposeAsync()
        {
            await stores.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { /* unique temp dir */ }
        }

        private void Legacy(Action<SqliteConnection, SqliteTransaction> write)
        {
            using var c = new SqliteConnection($"Data Source={legacyPath};Pooling=False");
            c.Open();
            using var tx = c.BeginTransaction();
            write(c, tx);
            tx.Commit();
        }

        private void Seed() => Legacy((c, tx) =>
        {
            foreach (var (id, merged) in new (string, string?)[] { ("p-a", null), ("p-b", null), ("p-c", "p-a"), ("p-d", null) })
                c.Exec(tx, "INSERT INTO persons(person_id, display_name, created_at, updated_at, merged_into_person_id, tier) VALUES($i,$i,$t,$t,$m,'archive')",
                    ("$i", id), ("$t", T0), ("$m", merged));
            c.Exec(tx, "INSERT INTO conversations(conversation_id, platform, kind, guild_id, guild_name, channel_id, title, first_seen, last_seen) VALUES('discord:500','discord','guild_channel','900','Guild','500',NULL,$t,$t)",
                ("$t", T0));
            c.Exec(tx, "INSERT INTO replica_chats(chat_id, person_id, title, created_at, updated_at, archived) VALUES(1,'p-a','Old title',$t,$t,0),(2,'p-a','Second',$t,$t,0)", ("$t", T0));
            c.Exec(tx, "INSERT INTO replica_chat_messages(chat_id, role, content, sent_at) VALUES(1,'user','hi',$t),(2,'user','yo',$t)", ("$t", T0));
        });

        private async Task Run(LegacyImportMode mode)
        {
            using var db = LegacyDatabase.OpenReadOnly(legacyPath);
            await new LegacyImporter(stores, clock, Zones.GetOrThrow("Europe/London"), _ => { }).RunAsync(db, mode, null, default);
        }

        private T Corpus<T>(string sql, params (string, object?)[] args)
        {
            using var c = stores.Corpus.OpenRead();
            return c.Scalar<T>(null, sql, args)!;
        }

        private T Operator<T>(string sql, params (string, object?)[] args)
        {
            using var c = stores.Operator.OpenRead();
            return c.Scalar<T>(null, sql, args)!;
        }

        [Fact]
        public async Task AMergeMadeInV3_SurvivesTheTail()
        {
            Seed();
            await Run(LegacyImportMode.Snapshot);
            // What PersonMerges.MergeAsync writes when Klives merges B into D in v3.
            await stores.Corpus.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "INSERT INTO person_merges(from_person_id, into_person_id, merged_at_ms, actor, reason) VALUES('p-b','p-d',$t,'klives','same person')", ("$t", clock.NowMs));
                c.Exec(tx, "UPDATE person_canonical SET canonical_id='p-d' WHERE person_id='p-b'");
            });

            await Run(LegacyImportMode.Tail);
            await Run(LegacyImportMode.Tail);

            Assert.Null(Corpus<long?>("SELECT undone_at_ms FROM person_merges WHERE from_person_id='p-b' AND actor='klives'"));
            Assert.Equal("p-d", Corpus<string>("SELECT canonical_id FROM person_canonical WHERE person_id='p-b'"));
        }

        [Fact]
        public async Task AV2MergeUndoneInV3_IsNotRedone_ButAV2UnmergeStillArrives()
        {
            Seed();
            await Run(LegacyImportMode.Snapshot);
            Assert.Equal("p-a", Corpus<string>("SELECT canonical_id FROM person_canonical WHERE person_id='p-c'"));
            // What PersonMerges.UnmergeAsync writes when Klives unmerges C in v3.
            await stores.Corpus.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "UPDATE person_merges SET undone_at_ms=$t WHERE from_person_id='p-c'", ("$t", clock.NowMs));
                c.Exec(tx, "UPDATE person_canonical SET canonical_id='p-c' WHERE person_id='p-c'");
            });

            await Run(LegacyImportMode.Tail);
            Assert.Equal(0, Corpus<long>("SELECT COUNT(*) FROM person_merges WHERE from_person_id='p-c' AND undone_at_ms IS NULL"));
            Assert.Equal("p-c", Corpus<string>("SELECT canonical_id FROM person_canonical WHERE person_id='p-c'"));

            // v2 itself merges D into A afterwards: that new decision is applied.
            Legacy((c, tx) => c.Exec(tx, "UPDATE persons SET merged_into_person_id='p-a' WHERE person_id='p-d'"));
            await Run(LegacyImportMode.Tail);
            Assert.Equal("p-a", Corpus<string>("SELECT canonical_id FROM person_canonical WHERE person_id='p-d'"));

            // And v2 unmerging it again closes it, marked as v2's unmerge, without being redone by the next tail.
            Legacy((c, tx) => c.Exec(tx, "UPDATE persons SET merged_into_person_id=NULL WHERE person_id='p-d'"));
            await Run(LegacyImportMode.Tail);
            await Run(LegacyImportMode.Tail);
            Assert.Equal("p-d", Corpus<string>("SELECT canonical_id FROM person_canonical WHERE person_id='p-d'"));
            Assert.Equal(LegacyImporter.UnmergedInV2Reason, Corpus<string>("SELECT reason FROM person_merges WHERE from_person_id='p-d'"));
            Assert.Equal(1, Corpus<long>("SELECT COUNT(*) FROM person_merges WHERE from_person_id='p-d'"));
        }

        [Fact]
        public async Task TheTail_OnlyFillsConversationGaps_AndDoesNotGrowItsNames()
        {
            Seed();
            await Run(LegacyImportMode.Snapshot);
            // Live ingest named the channel and learned its kind.
            await stores.Corpus.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "UPDATE conversations SET title='general', kind='text' WHERE conversation_id='discord:500'");
                c.Exec(tx, "INSERT INTO conversation_names(conversation_id, name, valid_from_ms) VALUES('discord:500','general',$t)", ("$t", T0));
                // And the server was renamed.
                c.Exec(tx, "UPDATE guilds SET name='New guild' WHERE guild_id='discord:900'");
                c.Exec(tx, "UPDATE guild_names SET valid_to_ms=$t WHERE guild_id='discord:900'", ("$t", T0 + 1000));
                c.Exec(tx, "INSERT INTO guild_names(guild_id, name, valid_from_ms) VALUES('discord:900','New guild',$t)", ("$t", T0 + 1000));
            });
            long names = Corpus<long>("SELECT COUNT(*) FROM conversation_names");

            await Run(LegacyImportMode.Tail);
            await Run(LegacyImportMode.Tail);

            Assert.Equal("general", Corpus<string>("SELECT title FROM conversations WHERE conversation_id='discord:500'"));
            Assert.Equal("text", Corpus<string>("SELECT kind FROM conversations WHERE conversation_id='discord:500'"));
            Assert.Equal(names, Corpus<long>("SELECT COUNT(*) FROM conversation_names"));
            Assert.Equal("New guild", Corpus<string>("SELECT name FROM guilds WHERE guild_id='discord:900'"));
            Assert.Equal("New guild", Corpus<string>("SELECT group_concat(name) FROM guild_names WHERE valid_to_ms IS NULL"));
        }

        [Fact]
        public async Task ImportedChats_KeepV3Edits_AndStayDeleted()
        {
            Seed();
            await Run(LegacyImportMode.Snapshot);
            var chats = new ChatStore(stores.Operator);
            await chats.UpdateAsync("v2-chat:1", "Renamed in v3", true, clock.NowMs + 1000, default);
            Assert.True(await chats.DeleteAsync("v2-chat:2", clock.NowMs, default));

            await Run(LegacyImportMode.Tail);

            Assert.Equal("Renamed in v3", Operator<string>("SELECT title FROM replica_chats WHERE chat_id='v2-chat:1'"));
            Assert.Equal(1, Operator<long>("SELECT archived FROM replica_chats WHERE chat_id='v2-chat:1'"));
            Assert.Equal(0, Operator<long>("SELECT COUNT(*) FROM replica_chats WHERE chat_id='v2-chat:2'"));
            Assert.Equal(0, Operator<long>("SELECT COUNT(*) FROM replica_chat_messages WHERE chat_id='v2-chat:2'"));
        }

        [Fact]
        public async Task AChatContinuedInV3_IsNotMixedWithLaterV2Lines()
        {
            Seed();
            await Run(LegacyImportMode.Snapshot);
            await stores.Operator.WriteAsync((c, tx) => c.Exec(tx,
                "INSERT INTO replica_chat_messages(chat_id, seq, role, content, meta_json, at_ms) VALUES('v2-chat:1',2,'user','from v3','{}',$t)", ("$t", clock.NowMs)));
            Legacy((c, tx) => c.Exec(tx, "INSERT INTO replica_chat_messages(chat_id, role, content, sent_at) VALUES(1,'user','a',$t),(1,'user','b',$t),(2,'user','more',$t)", ("$t", T0)));

            await Run(LegacyImportMode.Tail);

            Assert.Equal("hi|from v3", Operator<string>("SELECT group_concat(content,'|') FROM (SELECT content FROM replica_chat_messages WHERE chat_id='v2-chat:1' ORDER BY seq)"));
            Assert.Equal("yo|more", Operator<string>("SELECT group_concat(content,'|') FROM (SELECT content FROM replica_chat_messages WHERE chat_id='v2-chat:2' ORDER BY seq)"));
        }

        [Fact]
        public async Task TheTail_StillBringsNewNamesAndParticipants_AndRewritesNothingElse()
        {
            Seed();
            Legacy((c, tx) => c.Exec(tx, "INSERT INTO platform_identities(identity_id, person_id, platform, platform_user_id, platform_username, first_seen, last_seen) VALUES('i-a','p-a','discord','700','ada',$t,$t)", ("$t", T0)));
            await Run(LegacyImportMode.Snapshot);
            string id = CorpusIds.Identity("discord", "700");
            // Live ingest has seen them since, so v3's last sighting is ahead of v2's.
            await stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "UPDATE identities SET last_seen_ms=$t WHERE identity_id=$i", ("$t", clock.NowMs), ("$i", id)));
            Legacy((c, tx) =>
            {
                c.Exec(tx, "UPDATE platform_identities SET bio='likes maps' WHERE identity_id='i-a'"); // a first value: v2 logs no history for it
                c.Exec(tx, "INSERT INTO identity_alt_names(identity_id, alt_name, source, first_seen, last_seen) VALUES('i-a','Ace','guild',$t,$t)", ("$t", T0));
                c.Exec(tx, "INSERT INTO conversation_participants(conversation_id, identity_id) VALUES('discord:500','i-a')");
            });

            await Run(LegacyImportMode.Tail);

            Assert.Equal("likes maps", Corpus<string>("SELECT value FROM identity_names WHERE identity_id=$i AND name_kind='bio'", ("$i", id)));
            Assert.Equal("Ace", Corpus<string>("SELECT value FROM identity_names WHERE identity_id=$i AND name_kind='alt:guild'", ("$i", id)));
            Assert.Equal(1, Corpus<long>("SELECT COUNT(*) FROM conversation_members WHERE identity_id=$i", ("$i", id)));

            long changes = Corpus<long>("SELECT COUNT(*) FROM change_log"), batches = stores.Corpus.GetHealth().CommittedBatches;
            await Run(LegacyImportMode.Tail);
            Assert.Equal(changes, Corpus<long>("SELECT COUNT(*) FROM change_log"));
            // With nothing new in v2, only the handful of sources go to the one corpus writer.
            Assert.InRange(stores.Corpus.GetHealth().CommittedBatches - batches, 0, 1);
        }

        [Fact]
        public async Task ACancelledSnapshot_LeavesNoHalfCopy()
        {
            Seed();
            string dir = Path.Combine(root, "snaps");
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LegacyDatabase.SnapshotAsync(legacyPath, dir, clock, cts.Token));
            Assert.Empty(Directory.EnumerateFiles(dir));

            var seen = new List<LegacyProgress>();
            string snap = await LegacyDatabase.SnapshotAsync(legacyPath, dir, clock, default, p => { seen.Add(p); return Task.CompletedTask; });
            using var db = LegacyDatabase.OpenReadOnly(snap);
            Assert.Equal(4, db.Count("persons"));
            Assert.All(seen, p => Assert.Equal("snapshot", p.Table));
        }
    }

    /// <summary>OmniscienceV3_StoresFolder: opening the stores moves the databases there, and follows them afterwards.</summary>
    public class StoreFolderTests : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_p054_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(Instant.FromUtc(new DateTime(2024, 11, 5, 12, 0, 0, DateTimeKind.Utc)));

        public void Dispose()
        {
            try { Directory.Delete(root, true); }
            catch (IOException) { /* unique temp dir */ }
        }

        private async Task<string?> OpenAndRead(string? folder)
        {
            await using var s = await OmniscienceStores.OpenAsync(new StorePaths(Path.Combine(root, "v3")), clock, storesFolder: folder);
            using var c = s.Corpus.OpenRead();
            return c.Scalar<string>(null, "SELECT display_name FROM persons WHERE person_id='p-1'");
        }

        [Fact]
        public async Task TheDatabasesMove_TheNextStartFollows_AndAMissingFolderIsNeverReplacedByAnEmptyEngine()
        {
            string home = Path.Combine(root, "v3"), fast = Path.Combine(root, "fast");
            await using (var s = await OmniscienceStores.OpenAsync(new StorePaths(home), clock))
            {
                Assert.Equal(home, s.Paths.Databases);
                await s.Corpus.WriteAsync((c, tx) => c.Exec(tx, "INSERT INTO persons(person_id, created_at_ms, display_name, is_self) VALUES('p-1',1,'Ada',0)"));
            }

            Assert.Equal("Ada", await OpenAndRead(fast));
            Assert.True(File.Exists(Path.Combine(fast, "corpus.db")));
            Assert.False(File.Exists(Path.Combine(home, "corpus.db")));
            Assert.Equal("Ada", await OpenAndRead(null)); // the setting emptied: they stay where they are

            Directory.Move(fast, fast + "-gone");
            await Assert.ThrowsAsync<StoresMissingException>(() => OpenAndRead(null));
            Assert.False(File.Exists(Path.Combine(home, "corpus.db")));
            Assert.Equal("Ada", await OpenAndRead(fast + "-gone")); // and the home's lock was let go
        }
    }

    public class TemporalFixTests
    {
        private static long Utc(int y, int m, int d) => Instant.FromUtc(new DateTime(y, m, d, 0, 0, 0, DateTimeKind.Utc));

        [Fact]
        public void NorthernIrelandYear14_IsSeventeenToEighteen()
        {
            // Year 1 is P1, the first school year: Year 14 in 2026/27 was born 2 Jul 2008 – 1 Jul 2009.
            var birth = LifeMath.BirthFromSchoolLevel(14, EducationSystem.NorthernIreland, Utc(2026, 9, 15));
            Assert.Equal(Utc(2008, 7, 2), birth.EarliestMs);
            Assert.Equal(Utc(2009, 7, 2) - 1, birth.LatestMs);
            Assert.True(LifeMath.PossiblyUnder(birth, 18, Utc(2026, 9, 15)));
        }

        [Fact]
        public void ScotlandP1_IsFourAndAHalfToFiveAndAHalfAtEntry()
        {
            // P1 in the session starting August 2026: born 1 Mar 2021 – end Feb 2022 (before the 6-month widening).
            var birth = LifeMath.BirthFromSchoolLevel(1, EducationSystem.Scotland, Utc(2026, 9, 1));
            Assert.True(birth.Contains(Utc(2021, 6, 1)));
            Assert.True(birth.Contains(Utc(2022, 2, 1)));
            Assert.False(birth.Contains(Utc(2020, 6, 1)));
        }

        [Fact]
        public void ZoneLookups_RefuseOverlongIds_AndStillResolveRealOnes()
        {
            Assert.False(Zones.TryGet(new string('x', Zones.MaxIdLength + 1), out _));
            for (int i = 0; i < 2_000; i++) Assert.False(Zones.TryGet("Nowhere/" + i, out _));
            Assert.True(Zones.TryGet("Europe/London", out var london));
            Assert.Equal(TimeSpan.Zero, london.GetUtcOffset(new DateTime(2024, 1, 1, 12, 0, 0, DateTimeKind.Utc)));
        }
    }

    public class SocialAndReplicaFixTests
    {
        private static TacticInput With(object? parameters, params Selection[] selections) =>
            new(selections, parameters == null ? null : JsonSerializer.SerializeToElement(parameters));

        [Fact]
        public async Task PeopleLists_LeaveOutAnalysisOffPeople()
        {
            await using var h = await ReplicaHarness.StartAsync();
            async Task<List<string>> PromptsOf(string key, object parameters, string purpose)
            {
                int before = h.Llm.Prompts(purpose).Count();
                string runId = await h.Runtime.Tactics.StartAsync(key, With(parameters), "tester");
                await h.DrainAsync();
                var run = h.Runtime.Tactics.Get(runId)!;
                Assert.True(run.State == TacticRunStates.Succeeded, $"{key}: {run.State} {run.Error}");
                Assert.DoesNotContain("\"" + Off + "\"", before == 0 ? "" : run.OutputsJson);
                return h.Llm.Prompts(purpose).Skip(before).ToList();
            }
            // Whoever each list names first is switched off, and must be gone from the next run's prompt and output.
            foreach (var (key, parameters, purpose) in new (string, object, string)[]
                     {
                         ("x64.who_can_help", new { need = "someone who knows about games", count = 3 }, "replica.x64.rank"),
                         ("x60.reconnect", new { count = 25, minPastMessages = 5 }, "replica.x60"),
                     })
            {
                Off = "-";
                if (key == "x60.reconnect") h.Clock.Set(h.Clock.NowMs + 100L * 86_400_000L); // everyone has gone quiet
                var first = await PromptsOf(key, parameters, purpose);
                var named = System.Text.RegularExpressions.Regex.Match(string.Join("\n", first), @"^(p-[a-z]+): ", System.Text.RegularExpressions.RegexOptions.Multiline);
                Assert.True(named.Success, key);
                Off = named.Groups[1].Value;
                await h.Runtime.Stores.Operator.WriteAsync((c, tx) => AnalysisOff.Set(c, tx, new[] { Off }, h.Clock.NowMs));
                AnalysisOff.Changed();
                Assert.DoesNotContain(await PromptsOf(key, parameters, purpose), p => p.Contains(Off + ": ", StringComparison.Ordinal));
            }
        }

        private string Off = "-";

        [Fact]
        public async Task Mediation_LeavesOutAnalysisOffPeople_AndNeedsTheMessagesPermission()
        {
            await using var h = await ReplicaHarness.StartAsync();
            var x65 = h.Runtime.Tactics.Catalog().Single(d => d.Key == "x65.mediation");
            var x62 = h.Runtime.Tactics.Catalog().Single(d => d.Key == "x62.follow_through");
            Assert.Equal("omniscience.messages.read", x65.RequiredPermission);
            Assert.Equal("omniscience.messages.read", x62.RequiredPermission);

            await h.Runtime.Stores.Operator.WriteAsync((c, tx) => AnalysisOff.Set(c, tx, new[] { Personas.Lena }, h.Clock.NowMs));
            AnalysisOff.Changed();
            string runId = await h.Runtime.Tactics.StartAsync("x65.mediation", With(new { fromMs = 0L, toMs = h.Clock.NowMs }, Selection.Of(SelectionKind.Conversation, new[] { Personas.Group })), "tester");
            await h.DrainAsync();
            var prompts = h.Llm.Prompts("replica.x65").ToList();
            Assert.NotEmpty(prompts);
            using var corpus = h.Runtime.Stores.Corpus.OpenRead();
            var lenaNames = corpus.Query(null, "SELECT DISTINCT n.value FROM identity_names n JOIN identities i ON i.identity_id=n.identity_id WHERE i.person_id=$p",
                r => r.GetString(0), ("$p", Personas.Lena));
            Assert.NotEmpty(lenaNames);
            foreach (var name in lenaNames)
                Assert.DoesNotContain(prompts, p => p.Contains(" " + name + ": ", StringComparison.Ordinal));
        }

        [Fact]
        public async Task RekeyingTwoPeopleWithReplicas_RenumbersInsteadOfFailing()
        {
            await using var h = await ReplicaHarness.StartAsync(seed: false);
            var versions = h.R.Services.Versions;
            await versions.CreateAsync("p-one", "One", "test", "tester", 1, default);
            await versions.CreateAsync("p-two", "Two", "test", "tester", 1, default);

            await versions.RekeyAsync("p-one", "p-two", default);

            using var c = h.Runtime.Stores.Intel.OpenRead();
            Assert.Equal(new long[] { 1, 2 }, c.Query(null, "SELECT number FROM replica_versions WHERE person_id='p-two' ORDER BY number", r => r.GetInt64(0)));
            Assert.Equal(0, c.Scalar<long>(null, "SELECT COUNT(*) FROM replica_versions WHERE person_id='p-one'"));
        }
    }
}
