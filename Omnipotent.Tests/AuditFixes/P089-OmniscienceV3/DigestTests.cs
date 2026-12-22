using System.Text.Json;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Tactics;
using Omnipotent.Services.OmniscienceV3.Modules.Briefs;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Tests.OmniscienceV3.WsC;

namespace Omnipotent.Tests.AuditFixes.P089OmniscienceV3
{
    /// <summary>Digests: ones whose job ended without them, retries, and what they may still show about whom.</summary>
    public class DigestTests
    {
        private const string General = SignalsHarness.General, Offtopic = SignalsHarness.Offtopic, Ana = SignalsHarness.Ana, Ben = SignalsHarness.Ben, Cyd = SignalsHarness.Cyd;

        private static Task<DigestDto> AskAsync(SignalsHarness h, string kind = "all", string? id = null, long? from = null) =>
            h.Briefs!.RequestDigestAsync(kind, id, from, null, "tester", "on_demand", null, interactive: true, CancellationToken.None);

        private static async Task<DigestDto> RunAsync(SignalsHarness h, string kind = "all", string? id = null, long? from = null)
        {
            var queued = await AskAsync(h, kind, id, from);
            await h.Driver.RunUntilIdleAsync();
            h.Driver.AssertNoFailures();
            return h.Briefs!.Digest(queued.DigestId)!;
        }

        private static Task FactAsync(SignalsHarness h, string id, string person, string value) => h.Runtime.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, """
            INSERT INTO assertions(assertion_id, natural_key, subject_kind, subject_id, attribute, attr_class, value_json, value_text, recorded_at_ms, status, modality, source_kind, probability,
                module_id, module_version, source_seq)
            VALUES($i,$i,'person',$p,'city','attribute','{}',$v,$n,'accepted','literal','self_disclosure',0.9,'test',1,1)
            """, ("$i", id), ("$p", person), ("$v", value), ("$n", h.Clock.NowMs)));

        private static Task SwitchOffAsync(SignalsHarness h, string person) =>
            h.Runtime.Stores.Operator.WriteAsync((c, tx) => AnalysisOff.Set(c, tx, new[] { person }, h.Clock.NowMs));

        private static Task ErasedAsync(SignalsHarness h, string person) =>
            h.Runtime.Stores.Corpus.WriteAsync((c, tx) => ChangeLog.Append(c, tx, h.Clock.NowMs, ChangeKinds.PersonErase, person, null, null, SourceKinds.Live));

        private static JobRecord DigestJob(SignalsHarness h, string digestId)
        {
            using var c = h.Runtime.Stores.Intel.OpenRead();
            return h.Runtime.Host.Jobs.Get(c.Scalar<long>(null, "SELECT MAX(job_id) FROM jobs WHERE module_id='briefs' AND subject_id=$d", ("$d", digestId)))!;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ADigestWhoseJobWasCancelled_IsNotHandedBackToWhoeverAsksAgain(bool started)
        {
            await using var h = await SignalsHarness.StartAsync(briefs: true);
            await h.PostAsync(General, Ana, "pizza on friday?");
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            var stuck = await AskAsync(h);
            Assert.Equal(stuck.DigestId, (await AskAsync(h, from: stuck.FromMs)).DigestId); // still being written: the same one
            if (started) await h.Runtime.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "UPDATE brief_digests SET state='running'"));
            Assert.True(await h.Runtime.Host.Jobs.CancelAsync(DigestJob(h, stuck.DigestId).JobId));

            var again = await AskAsync(h, from: stuck.FromMs);
            Assert.NotEqual(stuck.DigestId, again.DigestId);
            var closed = h.Briefs!.Digest(stuck.DigestId)!;
            Assert.Equal("failed", closed.State);
            Assert.Contains("stopped", closed.Error);
            Assert.NotNull(closed.FinishedAtMs);
            await h.Driver.RunUntilIdleAsync();
            Assert.Equal("done", h.Briefs.Digest(again.DigestId)!.State);
        }

        [Fact]
        public async Task ADigestWhoseWorkerDied_IsClosedByTheTick_AndWrittenAfterAllWhenItsJobIsPutBack()
        {
            await using var h = await SignalsHarness.StartAsync(briefs: true);
            await h.PostAsync(General, Ana, "pizza on friday?");
            await h.Driver.RunUntilIdleAsync(); // the five-minute schedule starts counting
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            var stuck = await AskAsync(h);
            await h.Runtime.Stores.Intel.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "UPDATE brief_digests SET state='running'");
                c.Exec(tx, "UPDATE jobs SET state='dead' WHERE subject_id=$d", ("$d", stuck.DigestId));
            });
            h.Clock.Advance(TimeSpan.FromMinutes(6));
            await h.Driver.RunUntilIdleAsync();
            h.Driver.AssertNoFailures();
            Assert.Equal("failed", h.Briefs!.Digest(stuck.DigestId)!.State);

            await h.Runtime.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "UPDATE jobs SET state='queued', attempts=0, not_before_ms=0 WHERE subject_id=$d", ("$d", stuck.DigestId)));
            await h.Driver.RunUntilIdleAsync();
            var written = h.Briefs.Digest(stuck.DigestId)!;
            Assert.Equal(("done", (string?)null), (written.State, written.Error));
        }

        [Fact]
        public async Task AnExceptionThatMayPass_IsRetried_AndTheDigestIsWritten()
        {
            await using var h = await SignalsHarness.StartAsync(briefs: true);
            await h.PostAsync(General, Ana, "pizza on friday?");
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            // Any exception that is no JobFailureException: here the store refuses the write of the finished digest once.
            await h.Runtime.Stores.Intel.WriteAsync((c, tx) =>
                c.Exec(tx, "CREATE TRIGGER once BEFORE UPDATE OF state ON brief_digests WHEN NEW.state='done' BEGIN SELECT RAISE(ABORT, 'busy'); END"));
            var queued = await AskAsync(h);
            await h.Driver.RunUntilIdleAsync();
            Assert.Contains(h.Driver.Ran, r => r.Kind == BriefsModule.DigestKind && r.State == "failed" && r.Error!.Contains("SqliteException"));
            Assert.Equal("running", h.Briefs!.Digest(queued.DigestId)!.State);

            await h.Runtime.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "DROP TRIGGER once"));
            h.Clock.Advance(TimeSpan.FromMinutes(20));
            await h.Driver.RunUntilIdleAsync();
            Assert.Equal("done", h.Briefs.Digest(queued.DigestId)!.State);
        }

        [Fact]
        public async Task AnExceptionThatStays_FailsTheDigestOnTheLastAttempt()
        {
            await using var h = await SignalsHarness.StartAsync(briefs: true);
            await h.PostAsync(General, Ana, "pizza on friday?");
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            await h.Runtime.Stores.Intel.WriteAsync((c, tx) =>
                c.Exec(tx, "CREATE TRIGGER always BEFORE UPDATE OF state ON brief_digests WHEN NEW.state='done' BEGIN SELECT RAISE(ABORT, 'busy'); END"));
            var queued = await AskAsync(h);
            for (int i = 0; i < 4; i++)
            {
                await h.Driver.RunUntilIdleAsync();
                h.Clock.Advance(TimeSpan.FromMinutes(20));
            }
            var failed = h.Briefs!.Digest(queued.DigestId)!;
            Assert.Equal("failed", failed.State);
            Assert.Contains("SqliteException", failed.Error);
            Assert.Equal(3, h.Driver.Ran.Count(r => r.Kind == BriefsModule.DigestKind && r.State == "failed"));
        }

        [Fact]
        public async Task ADigestAboutSomeoneWhoIsOffNow_IsNotServedAnyMore()
        {
            await using var h = await SignalsHarness.StartAsync(briefs: true);
            await h.PostAsync(General, Ana, "moving to Leeds");
            await h.PostAsync(General, Ben, "good luck");
            await FactAsync(h, "f-ana", "p-ana", "Leeds");
            await FactAsync(h, "f-ben", "p-ben", "York");
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            var hers = await RunAsync(h, "person", "p-ana");
            var all = await RunAsync(h);
            Assert.Equal("Leeds", Assert.Single(hers.NewFacts).Value);
            Assert.Equal(2, all.NewFacts.Count);

            // Off, and nothing has been cleaned up yet: what is stored is judged when it is read.
            await SwitchOffAsync(h, "p-ana");
            Assert.Contains("switched off", Assert.Throws<TacticRefusedException>(() => h.Briefs!.Digest(hers.DigestId)).Message);
            Assert.Empty(h.Briefs!.Digests("person", "p-ana", null, 10).Items);
            Assert.Equal(all.DigestId, Assert.Single(h.Briefs.Digests(null, null, null, 10).Items).DigestId);
            Assert.Equal("p-ben", Assert.Single(h.Briefs.Digest(all.DigestId)!.NewFacts).PersonId);
            var row = h.Runtime.Host.ReadModels.Get(BriefsModule.DigestModel, "person:p-ana")!;
            string served = h.Briefs.Filter(row, h.Runtime.Host.Policy, h.Clock.NowMs);
            using var doc = JsonDocument.Parse(served);
            Assert.Equal(0, doc.RootElement.GetProperty("overall").GetArrayLength() + doc.RootElement.GetProperty("sections").GetArrayLength());
            Assert.Contains("switched off", doc.RootElement.GetProperty("error").GetString());
        }

        [Fact]
        public async Task FactsAboutPeople_AreOnlyForThoseWhoMayReadPeople()
        {
            await using var h = await SignalsHarness.StartAsync(briefs: true);
            await h.PostAsync(General, Ana, "moving to Leeds");
            await FactAsync(h, "f-ana", "p-ana", "Leeds");
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            var digest = await RunAsync(h);
            Assert.Single(digest.NewFacts);
            var without = h.Briefs!.Digest(digest.DigestId, withFacts: false)!;
            Assert.Empty(without.NewFacts);
            Assert.Equal(digest.Overall.Select(p => p.Text), without.Overall.Select(p => p.Text));
            Assert.Empty(Assert.Single(h.Briefs.Digests(null, null, null, 10, withFacts: false).Items).NewFacts);
            // The read model needs messages.read alone: it never holds them, and one stored before this loses them when served.
            var row = h.Runtime.Host.ReadModels.Get(BriefsModule.DigestModel, "all")!;
            Assert.DoesNotContain("f-ana", row.BodyJson);
            Assert.True(h.Briefs.Handles(BriefsModule.DigestModel));
            string old = JsonSerializer.Serialize(digest, KernelJson.Options);
            Assert.Contains("f-ana", old);
            Assert.DoesNotContain("f-ana", h.Briefs.Filter(row with { BodyJson = old }, h.Runtime.Host.Policy, h.Clock.NowMs));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ForgettingSomeone_TakesTheirFactsAndPointsOutOfEveryDigest_AndOpensOnlyTheOnesTheyAreIn(bool writtenBeforeSourcesWereListed)
        {
            await using var h = await SignalsHarness.StartAsync(briefs: true);
            string a = await h.PostAsync(General, Ana, "moving to Leeds");
            await h.PostAsync(Offtopic, Ben, "a quiet day");
            await FactAsync(h, "f-ana", "p-ana", "Leeds");
            await FactAsync(h, "f-ben", "p-ben", "York");
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            var all = await RunAsync(h);
            var general = await RunAsync(h, "conversation", General);
            var offtopic = await RunAsync(h, "conversation", Offtopic);
            Assert.Contains(general.Overall.Concat(general.Sections.SelectMany(s => s.Points)), p => p.Refs.Contains(a));
            Assert.Equal(3, h.Intel("SELECT COUNT(*) FROM brief_digests WHERE sources_known=1"));
            Assert.Equal(2, h.Intel("SELECT COUNT(DISTINCT digest_id) FROM brief_digest_sources WHERE source_ref='discord:201' OR source_ref='p-ana'"));
            if (writtenBeforeSourcesWereListed)
                await h.Runtime.Stores.Intel.WriteAsync((c, tx) =>
                {
                    c.Exec(tx, "DELETE FROM brief_digest_sources");
                    c.Exec(tx, "UPDATE brief_digests SET sources_known=0");
                });
            else // A digest she is not in is not opened: this one could not even be parsed.
                await h.Runtime.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "UPDATE brief_digests SET body_json='{' WHERE digest_id=$d", ("$d", offtopic.DigestId)));

            await SwitchOffAsync(h, "p-ana");
            await ErasedAsync(h, "p-ana");
            await h.Driver.RunUntilIdleAsync();
            h.Driver.AssertNoFailures();
            Assert.Contains("\"rewritten\":2", h.Driver.Ran.Last(r => r.Module == BriefsModule.ModuleId && r.Kind == BriefsModule.ForgetKind).Result);
            Assert.Equal(0, h.Intel("SELECT COUNT(*) FROM brief_digests WHERE body_json LIKE '%p-ana%' OR body_json LIKE '%Leeds%' OR body_json LIKE $m", ("$m", "%\"" + a + "\"%")));
            Assert.Equal(1, h.Intel("SELECT COUNT(*) FROM brief_digests WHERE body_json LIKE '%York%'"));
            Assert.Equal(0, h.Intel("SELECT COUNT(*) FROM brief_digest_sources WHERE source_ref='discord:201' OR source_ref='p-ana'"));
            Assert.Equal(3, h.Intel("SELECT COUNT(*) FROM brief_digests WHERE sources_known=1"));
            Assert.Null(h.Runtime.Host.ReadModels.Get(BriefsModule.DigestModel, "all"));
            Assert.Equal("York", Assert.Single(h.Briefs!.Digest(all.DigestId)!.NewFacts).Value);

            // The next one opens none of them.
            await ErasedAsync(h, "p-cyd");
            await h.Driver.RunUntilIdleAsync();
            h.Driver.AssertNoFailures();
            Assert.Contains("\"rewritten\":0", h.Driver.Ran.Last(r => r.Module == BriefsModule.ModuleId && r.Kind == BriefsModule.ForgetKind).Result);
        }
    }
}
