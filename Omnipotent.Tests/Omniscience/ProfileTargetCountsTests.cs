using Omnipotent.Services.Omniscience;
using Omnipotent.Services.Omniscience.Analytics;
using Omnipotent.Services.Omniscience.Domain;
using Omnipotent.Services.Omniscience.Ingest;
using Omnipotent.Services.Omniscience.Scheduling;
using Omnipotent.Tests.AuditFixes.P085Omniscience;

namespace Omnipotent.Tests.Omniscience;

/// <summary>The profile-target list takes its message totals from person_message_counts once those are known to be right.</summary>
public sealed class ProfileTargetCountsTests : OmniscienceDbTest
{
    private readonly OmniscienceScheduler scheduler;
    private readonly HttpClient http = new();
    private readonly IngestPipeline pipeline;

    public ProfileTargetCountsTests()
    {
        var service = new Omnipotent.Services.Omniscience.Omniscience();
        typeof(Omnipotent.Services.Omniscience.Omniscience).GetProperty("Db")!.SetValue(service, Db);
        scheduler = new OmniscienceScheduler(service, null!, null!);
        pipeline = new IngestPipeline(service, Db, http);
    }

    private void Target(string person, long updatedAt, int enabled = 1) => Exec(
        "INSERT INTO person_profile_targets(person_id,enabled,added_at,updated_at) VALUES($p,$e,0,$u)", ("$p", person), ("$e", enabled), ("$u", updatedAt));

    private string[] Listed() => scheduler.GetProfileTargetsJson().Select(t => t["person_id"] + "=" + t["message_count"]).ToArray();

    /// <summary>What the list said when it counted the messages.</summary>
    private string[] Counted() => Rows(@"SELECT t.person_id||'='||(SELECT COUNT(*) FROM messages m JOIN platform_identities pi ON pi.identity_id=m.author_identity_id WHERE pi.person_id=t.person_id)
        FROM person_profile_targets t LEFT JOIN persons p ON p.person_id=t.person_id
        WHERE t.enabled=1 AND (p.merged_into_person_id IS NULL OR p.person_id IS NULL) ORDER BY t.updated_at DESC").ToArray();

    /// <summary>A message by the account <paramref name="identity"/>, stored by the real pipeline.</summary>
    private Task Ingest(string id, string identity) => pipeline.IngestAsync(new HarvestedMessage
    {
        Platform = "test", PlatformMessageId = id, SentAt = DateTime.UtcNow, Content = "hello", ConversationKind = "dm", ChannelId = "c1",
        Author = new HarvestedIdentity { Platform = "test", PlatformUserId = identity },
    }, CancellationToken.None);

    private long Messages() => Convert.ToInt64(Scalar("SELECT COUNT(*) FROM messages"));

    /// <summary>
    /// A database as a build before 22 Dec 2026 could leave it: the first backfill done, then b's account moved
    /// to a by an accepted link suggestion, with both totals left as they were.
    /// </summary>
    private async Task SeedDriftAsync()
    {
        Person("a", "ia"); Person("b", "ib"); Person("silent", "is");
        Target("a", 3); Target("b", 2); Target("silent", 1);
        Message("m1", "ia", 1); Message("m2", "ib", 2); Message("m3", "ib", 3);
        await new ActivitySummaryStore(Db).EnsureBackfilledAsync();
        Exec("DELETE FROM omniscience_meta WHERE key=$k", ("$k", ActivitySummaryStore.PersonCountsMetaKey)); // that build knew no such key
        Exec(@"UPDATE platform_identities SET person_id='a' WHERE person_id='b';
               UPDATE persons SET merged_into_person_id='a' WHERE person_id='b';
               INSERT INTO person_message_counts(person_id,message_count,first_message_at,last_message_at,updated_at) VALUES('nobody',5,0,0,0);");
    }

    private string Totals() => string.Join(" ", Rows("SELECT person_id||'='||message_count||'/'||first_message_at||'/'||last_message_at FROM person_message_counts ORDER BY person_id"));

    private List<string> Rows(string sql)
    {
        using var conn = Db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var rows = new List<string>();
        while (r.Read()) rows.Add(r.GetString(0));
        return rows;
    }

    private void Merge(string keep, string drop)
    {
        using var conn = Db.Open();
        using var tx = conn.BeginTransaction();
        Assert.Null(OmniscienceRoutes.MergePersons(conn, tx, keep, drop, 1));
        tx.Commit();
    }

    [Fact]
    public async Task TheTotals_AreWhatCountingTheMessagesGives_ThroughBackfillIngestAndMerge()
    {
        Person("a", "ia"); Person("b", "ib"); Person("silent", "is"); Person("off", "io");
        Target("a", 4); Target("b", 3); Target("silent", 2); Target("off", 1, enabled: 0); Target("gone", 0); // no such person
        Message("m1", "ia", 1); Message("m2", "ia", 2); Message("m3", "ib", 3);
        await Ingest("m4", "ib"); // counted, but m3 is not: the summaries are not to be used yet

        Assert.Equal(new[] { "a=2", "b=2", "silent=0", "gone=0" }, Listed());
        Assert.Equal(Counted(), Listed());

        await new ActivitySummaryStore(Db).EnsureBackfilledAsync();
        Assert.Equal(new[] { "a=2", "b=2", "silent=0", "gone=0" }, Listed());

        await Ingest("m5", "ia"); await Ingest("m6", "is");
        Assert.Equal(new[] { "a=3", "b=2", "silent=1", "gone=0" }, Listed());
        Assert.Equal(Counted(), Listed());

        Merge(keep: "a", drop: "b");
        await Ingest("m7", "ib"); // the merged person's account now counts for a
        Assert.Equal(new[] { "a=6", "silent=1", "gone=0" }, Listed());
        Assert.Equal(Counted(), Listed());

        Exec("UPDATE persons SET tier='archive' WHERE person_id='a'");
        Assert.Equal(Counted(), Listed());
    }

    [Fact]
    public async Task ThePipeline_AddsOneForANewMessage_AndNothingForADuplicate()
    {
        Person("a", "ia"); Target("a", 1);
        await new ActivitySummaryStore(Db).EnsureBackfilledAsync();
        for (int i = 1; i <= 3; i++)
        {
            await Ingest("m" + i, "ia");
            Assert.Equal(new[] { "a=" + i }, Listed());
            await Ingest("m" + i, "ia");
            Assert.Equal(new[] { "a=" + i }, Listed());
            Assert.Equal(i, Messages());
        }
    }

    [Fact]
    public async Task TotalsAnOlderBuildLeftWrong_AreCountedUntilTheCheck_WhichCorrectsThem()
    {
        await SeedDriftAsync();
        Assert.Equal("a=1/1/1 b=2/2/3 nobody=5/0/0", Totals());
        Assert.Equal(new[] { "a=3", "silent=0" }, Listed()); // counted: the kept total is not trusted yet
        using (var conn = Db.Open()) Assert.Equal(3, OmniscienceRoutes.CountMessages(conn, "a"));

        var store = new ActivitySummaryStore(Db);
        await store.EnsureBackfilledAsync(); // what start-up waits for: done already, so it rebuilds nothing
        Assert.Equal(new[] { "a=3", "silent=0" }, Listed());

        Assert.Equal(3, await store.EnsurePersonCountsCheckedAsync()); // a, b and nobody
        Assert.Equal("a=3/1/3", Totals()); // replaced, not added to, and the totals of nobody are gone
        Assert.Equal(new[] { "a=3", "silent=0" }, Listed());
        using (var conn = Db.Open()) Assert.Equal(3, OmniscienceRoutes.CountMessages(conn, "a"));
        Assert.Null(await new ActivitySummaryStore(Db).EnsurePersonCountsCheckedAsync()); // once per database
    }

    [Fact]
    public async Task MessagesStoredDuringTheCheck_AreCountedOnce()
    {
        const int people = 40, each = 5;
        for (int p = 0; p < people; p++) { Person("p" + p, "i" + p); Target("p" + p, p); Message("old" + p, "i" + p, 1); }
        await new ActivitySummaryStore(Db).EnsureBackfilledAsync();
        Exec("DELETE FROM omniscience_meta WHERE key=$k; UPDATE person_message_counts SET message_count=99;", ("$k", ActivitySummaryStore.PersonCountsMetaKey));

        var ingest = Task.Run(async () =>
        {
            for (int n = 0; n < each; n++)
                for (int p = 0; p < people; p++) await Ingest($"new{n}-{p}", "i" + p);
        });
        Assert.Equal(people, await Task.Run(() => new ActivitySummaryStore(Db).EnsurePersonCountsCheckedAsync()));
        await ingest;

        Assert.All(Listed(), row => Assert.EndsWith("=" + (1 + each), row));
        Assert.Equal(Counted(), Listed());
    }

    [Fact]
    public async Task TheDailyCheck_CorrectsTargets_AndPeopleItSamples()
    {
        Person("a", "ia"); Person("b", "ib"); Person("c", "ic");
        Target("a", 1);
        Message("m1", "ia", 1); Message("m2", "ib", 2); Message("m3", "ic", 3);
        await new ActivitySummaryStore(Db).EnsureBackfilledAsync();
        Assert.Equal((3, 0, 0, (Exception?)null), await MaintenanceJobs.CheckMessageCountsAsync(Db, 200, CancellationToken.None));

        Exec("UPDATE person_message_counts SET message_count=7 WHERE person_id='a'; DELETE FROM person_message_counts WHERE person_id='b';");
        Assert.Equal((1, 1, 0, (Exception?)null), await MaintenanceJobs.CheckMessageCountsAsync(Db, 0, CancellationToken.None)); // no sample: the target alone
        Assert.Equal("a=1/1/1 c=1/3/3", Totals());
        Assert.Equal((3, 1, 0, (Exception?)null), await MaintenanceJobs.CheckMessageCountsAsync(Db, 200, CancellationToken.None));
        Assert.Equal("a=1/1/1 b=1/2/2 c=1/3/3", Totals());
    }

    [Fact]
    public async Task APersonWhoCannotBeRecounted_StopsNobodyElse_AndLeavesTheTotalsUnready()
    {
        foreach (string p in new[] { "a", "bad", "z" }) { Person(p, "i" + p); Message("m" + p, "i" + p, 1); }
        await new ActivitySummaryStore(Db).EnsureBackfilledAsync();
        Exec("DELETE FROM omniscience_meta WHERE key=$k", ("$k", ActivitySummaryStore.PersonCountsMetaKey));
        Exec(@"UPDATE person_message_counts SET message_count=7;
               CREATE TRIGGER refuse BEFORE INSERT ON person_message_counts WHEN NEW.person_id='bad' BEGIN SELECT RAISE(ABORT,'refused'); END;");
        var store = new ActivitySummaryStore(Db);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.EnsurePersonCountsCheckedAsync());
        Assert.Contains("1 of 3", error.Message);
        Assert.Contains("person bad", error.Message);
        Assert.Equal("a=1/1/1 bad=7/1/1 z=1/1/1", Totals());
        using (var conn = Db.Open()) Assert.False(ActivitySummaryStore.PersonCountsReady(conn));

        Exec("UPDATE person_message_counts SET message_count=7");
        var (compared, wrong, failed, _) = await MaintenanceJobs.CheckMessageCountsAsync(Db, 200, CancellationToken.None);
        Assert.Equal((3, 2, 1), (compared, wrong, failed));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ActivitySummaryStore.RecountDifferingAsync(Db, new[] { "bad", "a" }, cancelled.Token));

        Exec("DROP TRIGGER refuse");
        Assert.Equal(1, await store.EnsurePersonCountsCheckedAsync());
        using (var conn = Db.Open()) Assert.True(ActivitySummaryStore.PersonCountsReady(conn));
    }

    [Fact]
    public async Task TheDailySample_RunsWhenTheOneOffCheckFails()
    {
        Person("a", "ia"); Target("a", 1); Message("m1", "ia", 1);
        await new ActivitySummaryStore(Db).EnsureBackfilledAsync();
        Exec("UPDATE person_message_counts SET message_count=7");
        // A service that was never started has no summary store, so the one-off check throws.
        await new MaintenanceJobs(new Omnipotent.Services.Omniscience.Omniscience(), Db, null!).CheckMessageCountsAsync(CancellationToken.None);
        Assert.Equal("a=1/1/1", Totals());
    }

    [Fact]
    public async Task TheDailySample_IsSkipped_WhileTheFirstBackfillHasNotFinished()
    {
        Person("a", "ia"); Target("a", 1); Message("m1", "ia", 1);
        await Ingest("m2", "ia"); // counted alone: m1 waits for the backfill
        string before = Totals();
        Assert.StartsWith("a=1/", before);
        Assert.Equal((0, 0, 0, (Exception?)null), await MaintenanceJobs.CheckMessageCountsAsync(Db, 200, CancellationToken.None));
        Assert.Equal(before, Totals());
    }
}
