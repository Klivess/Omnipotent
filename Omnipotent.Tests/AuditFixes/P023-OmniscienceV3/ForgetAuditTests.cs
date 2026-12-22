using System.Text.Json;
using Omnipotent.Services.OmniscienceV3.Ml.Vectors;
using Omnipotent.Services.OmniscienceV3.Modules.DataControls;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Tests.OmniscienceV3.WsC;

namespace Omnipotent.Tests.AuditFixes.P023_OmniscienceV3
{
    /// <summary>Forgetting a person (N20): what an erase must also reach, and what a retried run must still know (audit package P023).</summary>
    public class ForgetAuditTests
    {
        private const string Self = SignalsHarness.Self, Ana = SignalsHarness.Ana, Ben = SignalsHarness.Ben;
        private const string General = SignalsHarness.General, Group = SignalsHarness.Group;
        private static readonly string ShaOwn = "ee55" + new string('7', 60), ShaShared = "ff66" + new string('8', 60);

        private static long Scalar(SqliteStore store, string sql, params (string, object?)[] args)
        {
            using var c = store.OpenRead();
            return c.Scalar<long>(null, sql, args);
        }

        private static string? Text(SqliteStore store, string sql, params (string, object?)[] args)
        {
            using var c = store.OpenRead();
            return c.Scalar<string>(null, sql, args);
        }

        [Fact]
        public async Task Erase_TakesTheTextOfTheirMedia_TheirImageVectors_AndThemOutOfOtherPeoplesPayloads()
        {
            await using var h = await SignalsHarness.StartAsync(datacontrols: true);
            var stores = h.Runtime.Stores;
            long t0 = h.Clock.NowMs;
            string a1 = await h.PostAsync(General, Ana, "look at this");
            string b1 = await h.PostAsync(General, Ben, "nice", replyTo: a1);
            string b2 = await h.PostAsync(Group, Ben, "ask her", mention: Ana);
            string b3 = await h.PostAsync(General, Ben, "same picture");
            string payloadB1 = JsonSerializer.Serialize(new
            {
                id = b1[8..], content = "nice", author = new { id = Ben[8..], username = "ben" },
                mentions = new[] { new { id = Ana[8..], username = "ana_the_user" } },
                message_reference = new { message_id = a1[8..] },
                referenced_message = new { id = a1[8..], content = "look at this", author = new { id = Ana[8..], username = "ana_the_user" } },
            });
            string payloadB2 = JsonSerializer.Serialize(new
            {
                id = b2[8..], content = "ask her", author = new { id = Ben[8..], username = "ben" },
                mentions = new object[] { new { id = Ana[8..], username = "ana_the_user" }, new { id = Self[8..], username = "klives" } },
            });
            await stores.Corpus.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "UPDATE messages SET raw_json=$j WHERE message_id=$m", ("$j", payloadB1), ("$m", b1));
                c.Exec(tx, "UPDATE messages SET raw_json=$j WHERE message_id=$m", ("$j", payloadB2), ("$m", b2));
                void Attach(string message, string sha) => c.Exec(tx, """
                    INSERT INTO attachments(attachment_id, message_id, idx, filename, mime, media_kind, size_bytes, source_url, cas_sha256, download_state, created_at_ms)
                    VALUES($id,$m,0,'picture.png','image/png','image',10,'https://cdn.example.test/picture.png',$s,'pending',$t)
                    """, ("$id", message + "#0"), ("$m", message), ("$s", sha), ("$t", t0));
                Attach(a1, ShaOwn);
                // Ben posted the same file as her other one: its cached text belongs to his copy as well.
                string a2 = "discord:m-a2";
                c.Exec(tx, """
                    INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, guild_id, author_identity_id, sent_at_ms, time_quality, order_key, is_bot,
                        current_version, content, first_source_kind, best_source_id, best_source_rank, ingested_at_ms, ingest_seq)
                    VALUES($id,'discord','m-a2',$c,'discord:g1',$a,$t,0,$t,0,1,'meme',$src,'test',0,$t,0)
                    """, ("$id", a2), ("$c", General), ("$a", Ana), ("$t", t0), ("$src", SourceKinds.Live));
                Attach(a2, ShaShared);
                Attach(b3, ShaShared);
                // The picture she posted is also the picture of her account.
                c.Exec(tx, "INSERT INTO identity_avatars(identity_id, avatar_hash, cas_sha256, valid_from_ms) VALUES($i,'h1',$s,$t)", ("$i", Ana), ("$s", ShaOwn), ("$t", t0));
            });
            await stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "CREATE TABLE IF NOT EXISTS media_text(sha256 TEXT NOT NULL, task TEXT NOT NULL, text TEXT NOT NULL)");
                c.Exec(tx, "CREATE TABLE IF NOT EXISTS media_caption(sha256 TEXT NOT NULL, caption TEXT NOT NULL)");
                // The media module's search index follows the labels; here one word only she wrote stands in for it.
                c.Exec(tx, "CREATE VIRTUAL TABLE media_words USING fts5(item_id UNINDEXED, body)");
                c.Exec(tx, "INSERT INTO media_words(rowid, item_id, body) VALUES(1,'discord:m1#0','zanzibar'), (2,'discord:m4#0','kitchen')");
                c.Exec(tx, "CREATE TRIGGER p023_words AFTER DELETE ON labels WHEN OLD.item_kind='attachment' BEGIN DELETE FROM media_words WHERE item_id = OLD.item_id; END");
                foreach (string sha in new[] { ShaOwn, ShaShared })
                {
                    c.Exec(tx, "INSERT INTO media_text(sha256, task, text) VALUES($s,'ocr','handwritten secret')", ("$s", sha));
                    c.Exec(tx, "INSERT INTO media_caption(sha256, caption) VALUES($s,'a photo of a kitchen')", ("$s", sha));
                }
                foreach (var (item, task) in new[] { ("discord:m1#0", "ocr"), ("discord:m1#0", "caption"), ("discord:m-a2#0", "transcript"), ("discord:m4#0", "ocr") })
                    c.Exec(tx, """
                        INSERT INTO labels(item_kind, item_id, item_version, task, label, probability, abstained, signals_json, model, model_version, as_of_ms, source_seq)
                        VALUES('attachment',$i,1,$t,'text',NULL,0,'{"text":"handwritten secret"}','test','v1',$n,1)
                        """, ("$i", item), ("$t", task), ("$n", t0));
            });
            Assert.Equal(a1 + "#0", "discord:m1#0");
            Assert.Equal(b3 + "#0", "discord:m4#0");
            await h.Runtime.Vectors.UpsertAsync(VectorSpaces.Image, "img-test", new[] { new VectorItem(a1 + "#0", h.Encoder.Embed("x"), 1), new VectorItem(b3 + "#0", h.Encoder.Embed("y"), 1) });

            const string IndexedWord = "SELECT COUNT(*) FROM media_words_data WHERE instr(block, CAST('zanzibar' AS BLOB)) > 0";
            Assert.True(Scalar(stores.Intel, IndexedWord) > 0);

            var preview = h.Data!.PreviewForget("p-ana");
            await h.Data.StartForgetAsync("p-ana", preview.ConfirmToken, "tester", default);
            await h.Driver.RunUntilIdleAsync(3_000);
            h.Driver.AssertNoFailures();

            // The word is out of the index's own storage too, not only out of its answers.
            Assert.Equal(0, Scalar(stores.Intel, IndexedWord));
            Assert.Equal(1, Scalar(stores.Intel, "SELECT COUNT(*) FROM media_words WHERE media_words MATCH 'kitchen'"));

            // What was read from her media is gone; Ben's copy of the shared file keeps its own.
            Assert.Equal(0, Scalar(stores.Intel, "SELECT COUNT(*) FROM labels WHERE item_kind='attachment' AND item_id IN ('discord:m1#0','discord:m-a2#0')"));
            Assert.Equal(1, Scalar(stores.Intel, "SELECT COUNT(*) FROM labels WHERE item_kind='attachment' AND item_id='discord:m4#0'"));
            Assert.Equal(0, Scalar(stores.Intel, "SELECT COUNT(*) FROM media_text WHERE sha256=$s", ("$s", ShaOwn)) + Scalar(stores.Intel, "SELECT COUNT(*) FROM media_caption WHERE sha256=$s", ("$s", ShaOwn)));
            Assert.Equal(2, Scalar(stores.Intel, "SELECT COUNT(*) FROM media_text WHERE sha256=$s", ("$s", ShaShared)) + Scalar(stores.Intel, "SELECT COUNT(*) FROM media_caption WHERE sha256=$s", ("$s", ShaShared)));
            Assert.Equal(new[] { b3 + "#0" }, h.Runtime.Vectors.Get(VectorSpaces.Image, "img-test", new[] { a1 + "#0", b3 + "#0" }).Keys);

            // Ben's messages stay, without her user object or the copy of what she wrote.
            string after1 = Text(stores.Corpus, "SELECT raw_json FROM messages WHERE message_id=$m", ("$m", b1))!;
            string after2 = Text(stores.Corpus, "SELECT raw_json FROM messages WHERE message_id=$m", ("$m", b2))!;
            foreach (string raw in new[] { after1, after2 })
            {
                Assert.DoesNotContain("ana_the_user", raw);
                Assert.DoesNotContain(Ana[8..], raw);
            }
            Assert.DoesNotContain("look at this", after1);
            using (var doc = JsonDocument.Parse(after1))
            {
                Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("referenced_message").ValueKind);
                Assert.Equal(0, doc.RootElement.GetProperty("mentions").GetArrayLength());
                Assert.Equal("nice", doc.RootElement.GetProperty("content").GetString());
            }
            using (var doc = JsonDocument.Parse(after2))
                Assert.Equal("klives", doc.RootElement.GetProperty("mentions")[0].GetProperty("username").GetString());
        }

        [Fact]
        public async Task ARetriedRun_StillTellsThePeopleWhoseClaimsLostTheirEvidence()
        {
            await using var h = await SignalsHarness.StartAsync(datacontrols: true);
            var stores = h.Runtime.Stores;
            string a1 = await h.PostAsync(General, Ana, "ben is moving to lisbon");
            await stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "CREATE TABLE IF NOT EXISTS kn_claims(claim_id TEXT PRIMARY KEY, person_id TEXT NOT NULL, text TEXT)");
                c.Exec(tx, "CREATE TABLE IF NOT EXISTS kn_claim_messages(claim_id TEXT NOT NULL, message_id TEXT NOT NULL)");
                c.Exec(tx, "INSERT INTO kn_claims(claim_id, person_id, text) VALUES('cl1','p-ben','moves to Lisbon')");
                c.Exec(tx, "INSERT INTO kn_claim_messages(claim_id, message_id) VALUES('cl1',$m)", ("$m", a1));
            });
            // The first attempt stops after her messages (and the claim resting on them) are gone.
            await stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "CREATE TRIGGER p023_stop BEFORE DELETE ON persons BEGIN SELECT RAISE(ABORT, 'stopped for the test'); END"));

            var preview = h.Data!.PreviewForget("p-ana");
            var run = await h.Data.StartForgetAsync("p-ana", preview.ConfirmToken, "tester", default);
            await h.Driver.RunUntilIdleAsync(3_000);
            Assert.Contains(h.Driver.Ran, r => r.Module == DataControlsModule.ModuleId && r.State == "failed");
            Assert.Equal(0, Scalar(stores.Intel, "SELECT COUNT(*) FROM kn_claims"));
            Assert.Contains("p-ben", Text(stores.Intel, "SELECT target_json FROM dc_forget WHERE run_id=$r", ("$r", run.RunId))!);

            await stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "DROP TRIGGER p023_stop"));
            for (int i = 0; i < 10 && h.Data.ForgetRun(run.RunId)!.State != "done"; i++)
            {
                h.Clock.Advance(TimeSpan.FromMinutes(30));
                await h.Driver.RunUntilIdleAsync(3_000);
            }
            Assert.Equal("done", h.Data.ForgetRun(run.RunId)!.State);
            Assert.Equal(1, Scalar(stores.Corpus, "SELECT COUNT(*) FROM change_log WHERE kind=$k AND entity_id='p-ben'", ("$k", ChangeKinds.EvidenceRemoved)));
        }

        /// <summary>Retries (their back-off waited out) until the run has the state.</summary>
        private static async Task RunUntilStateAsync(SignalsHarness h, string runId, string state)
        {
            for (int i = 0; i < 20 && h.Data!.ForgetRun(runId)!.State != state; i++)
            {
                h.Clock.Advance(TimeSpan.FromHours(2));
                await h.Driver.RunUntilIdleAsync(3_000);
            }
            Assert.Equal(state, h.Data!.ForgetRun(runId)!.State);
        }

        [Fact]
        public async Task ARunThatStopsAfterTheFactsWentStillTellsThePeopleTheyNamed()
        {
            await using var h = await SignalsHarness.StartAsync(datacontrols: true);
            var stores = h.Runtime.Stores;
            await h.PostAsync(General, Ana, "hello");
            await stores.Intel.WriteAsync((c, tx) => c.Exec(tx, """
                INSERT INTO assertions(assertion_id, natural_key, subject_kind, subject_id, attribute, attr_class, object_kind, object_id, value_json, value_text, recorded_at_ms, status, modality, source_kind, module_id, module_version, source_seq)
                VALUES('as1','as1','person','p-ben','sibling_of','stable','person','p-ana','"Ana"','Ana',$t,'current','stated','message','test',1,1)
                """, ("$t", h.Clock.NowMs)));
            // The first attempt stops where it would tell the modules: the facts naming her are already gone.
            await stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, $"CREATE TRIGGER p023_stop BEFORE INSERT ON change_log WHEN NEW.kind='{ChangeKinds.PersonErase}' BEGIN SELECT RAISE(ABORT, 'stopped for the test'); END"));

            var preview = h.Data!.PreviewForget("p-ana");
            var run = await h.Data.StartForgetAsync("p-ana", preview.ConfirmToken, "tester", default);
            await h.Driver.RunUntilIdleAsync(3_000);
            Assert.Contains(h.Driver.Ran, r => r.Module == DataControlsModule.ModuleId && r.State == "failed");
            Assert.Equal(0, Scalar(stores.Intel, "SELECT COUNT(*) FROM assertions"));
            Assert.Equal(0, Scalar(stores.Corpus, "SELECT COUNT(*) FROM change_log WHERE kind=$k", ("$k", ChangeKinds.EvidenceRemoved)));

            await stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "DROP TRIGGER p023_stop"));
            await RunUntilStateAsync(h, run.RunId, "done");
            Assert.Equal(1, Scalar(stores.Corpus, "SELECT COUNT(*) FROM change_log WHERE kind=$k AND entity_id='p-ben'", ("$k", ChangeKinds.EvidenceRemoved)));
        }

        [Theory]
        [InlineData(false)] // the same run is tried again
        [InlineData(true)]  // the run failed for good and a new one is started
        public async Task KnowledgeQuotingAMessageAnEarlierAttemptRemoved_IsStillFound(bool newRun)
        {
            await using var h = await SignalsHarness.StartAsync(datacontrols: true);
            var stores = h.Runtime.Stores;
            string a1 = await h.PostAsync(General, Ana, "ben is moving to lisbon");
            string b1 = await h.PostAsync(General, Ben, "I am");
            await stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "CREATE TABLE IF NOT EXISTS kn_life_events(event_id TEXT PRIMARY KEY, person_id TEXT NOT NULL, evidence_json TEXT)");
                c.Exec(tx, "CREATE TABLE IF NOT EXISTS kn_claims(claim_id TEXT PRIMARY KEY, person_id TEXT NOT NULL, text TEXT)");
                c.Exec(tx, "CREATE TABLE IF NOT EXISTS kn_claim_messages(claim_id TEXT NOT NULL, message_id TEXT NOT NULL)");
                c.Exec(tx, "INSERT INTO kn_claims(claim_id, person_id, text) VALUES('cl1','p-ben','moves to Lisbon')");
                c.Exec(tx, "INSERT INTO kn_claim_messages(claim_id, message_id) VALUES('cl1',$m)", ("$m", a1));
            });
            await stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "CREATE TRIGGER p023_stop BEFORE DELETE ON persons BEGIN SELECT RAISE(ABORT, 'stopped for the test'); END"));

            var preview = h.Data!.PreviewForget("p-ana");
            var run = await h.Data.StartForgetAsync("p-ana", preview.ConfirmToken, "tester", default);
            await h.Driver.RunUntilIdleAsync(3_000);
            if (newRun) await RunUntilStateAsync(h, run.RunId, "failed");
            Assert.Equal(0, Scalar(stores.Corpus, "SELECT COUNT(*) FROM messages WHERE message_id=$m", ("$m", a1)));
            Assert.Equal(1, Scalar(stores.Intel, "SELECT COUNT(*) FROM dc_forget_messages WHERE message_id=$m", ("$m", a1)));

            // Read from her message before it went, written after: nothing in the corpus says any more whose message it was.
            await stores.Intel.WriteAsync((c, tx) =>
            {
                foreach (var (id, message) in new[] { ("hers", a1), ("his", b1) })
                    c.Exec(tx, "INSERT INTO kn_life_events(event_id, person_id, evidence_json) VALUES($i,'p-ben',$j)", ("$i", id),
                        ("$j", JsonSerializer.Serialize(new[] { new { messageId = message, quote = "moving to lisbon" } })));
            });
            await stores.Corpus.WriteAsync((c, tx) => c.Exec(tx, "DROP TRIGGER p023_stop"));
            if (newRun) run = await h.Data.StartForgetAsync("p-ana", h.Data.PreviewForget("p-ana").ConfirmToken, "tester", default);
            await RunUntilStateAsync(h, run.RunId, "done");
            Assert.Equal("his", Text(stores.Intel, "SELECT group_concat(event_id) FROM kn_life_events"));
            Assert.Equal(1, Scalar(stores.Corpus, "SELECT COUNT(*) FROM change_log WHERE kind=$k AND entity_id='p-ben'", ("$k", ChangeKinds.EvidenceRemoved)));
            // The list of removed messages is not kept once it is no longer needed.
            Assert.Equal(0, Scalar(stores.Intel, "SELECT COUNT(*) FROM dc_forget_messages"));
        }

        [Fact]
        public void Scrub_LeavesAPayloadThatDoesNotNameThemAlone()
        {
            var users = new HashSet<string>(StringComparer.Ordinal) { "201" };
            Assert.Null(RawPayloadScrub.Scrub("{\"id\":\"5\",\"content\":\"hi\",\"mentions\":[{\"id\":\"202\"}]}", users));
            Assert.Null(RawPayloadScrub.Scrub("not json 201", users));
            Assert.Null(RawPayloadScrub.Scrub(null, users));
            Assert.Equal("{\"id\":\"5\",\"mentions\":[]}", RawPayloadScrub.Scrub("{\"id\":\"5\",\"mentions\":[{\"id\":201}]}", users));
        }
    }
}
