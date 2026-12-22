using Newtonsoft.Json.Linq;
using Omnipotent.Services.Omniscience;

namespace Omnipotent.Tests.AuditFixes.P085Omniscience;

/// <summary>Person merge (I0705), dossier message total (I0719), person search and its cache (I0730).</summary>
public sealed class PersonRouteTests : OmniscienceDbTest
{
    private string? Merge(string keep, string drop)
    {
        using var conn = Db.Open();
        using var tx = conn.BeginTransaction();
        string? refused = OmniscienceRoutes.MergePersons(conn, tx, keep, drop, 1);
        if (refused == null) tx.Commit();
        return refused;
    }

    private long Live() => Convert.ToInt64(Scalar("SELECT COUNT(*) FROM persons WHERE merged_into_person_id IS NULL"));

    [Fact]
    public void AReverseMerge_IsRefused_AndNobodyDisappears()
    {
        Person("a", "ia");
        Person("b", "ib");
        Assert.Null(Merge(keep: "b", drop: "a"));
        Assert.NotNull(Merge(keep: "a", drop: "b")); // the stale tab
        Assert.Equal(1, Live());
        Assert.Equal("b", Scalar("SELECT person_id FROM persons WHERE merged_into_person_id IS NULL"));
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM platform_identities WHERE person_id='b'"));
    }

    [Fact]
    public void UnknownOrAlreadyMergedPeople_AreRefused()
    {
        Person("a", "ia");
        Person("b", "ib");
        Person("c", "ic");
        Assert.NotNull(Merge("nobody", "a"));
        Assert.NotNull(Merge("a", "nobody"));
        Assert.NotNull(Merge("a", "a"));
        Assert.Null(Merge("a", "b"));
        Assert.NotNull(Merge("c", "b"));
        Assert.Equal(2, Live());
    }

    [Fact]
    public void PeopleMergedEarlier_FollowThePersonTheyWereMergedInto()
    {
        Person("a", "ia");
        Person("b", "ib");
        Person("c", "ic");
        Assert.Null(Merge(keep: "b", drop: "a"));
        Assert.Null(Merge(keep: "c", drop: "b"));
        Assert.Equal("c", Scalar("SELECT merged_into_person_id FROM persons WHERE person_id='a'"));
        Assert.Equal("c", Scalar("SELECT merged_into_person_id FROM persons WHERE person_id='b'"));
    }

    [Fact]
    public void TheMessageTotal_ComesFromTheSummaries_OnceTheyAreReady()
    {
        Person("a", "ia");
        Message("m1", "ia", 1);
        Message("m2", "ia", 2);
        using var conn = Db.Open();
        Assert.Equal(2, OmniscienceRoutes.CountMessages(conn, "a")); // no backfill yet: counted

        Exec(@"INSERT INTO person_message_counts(person_id,message_count,first_message_at,last_message_at,updated_at) VALUES('a',41,1,2,0),('old',1,1,2,0);
               INSERT INTO persons(person_id,display_name,created_at,updated_at,merged_into_person_id) VALUES('old','old',0,0,'a');
               INSERT OR REPLACE INTO omniscience_meta(key,value) VALUES('activity_counts_v1_backfilled_at','1');");
        Assert.Equal(42, OmniscienceRoutes.CountMessages(conn, "a"));
        Assert.Equal(0, OmniscienceRoutes.CountMessages(conn, "unknown"));
    }

    [Fact]
    public void RelatedTo_FindsThePeopleInTheirGraph_AndSearchMatchesNamesOnly()
    {
        Person("a", "ia", "Alice");
        Person("b", "ib", "Bob");
        Person("c", "ic", "Carol");
        Exec(@"INSERT INTO person_statistics(person_id,module_name,module_version,computed_at,payload_json) VALUES
               ('a','social_graph',1,0,'{""relationships"":[{""person_id"":""b"",""display_name"":""Bob""}]}'),
               ('a','mention_affinity',1,0,'not json')");
        using var conn = Db.Open();
        string[] Names(string? search, string? relatedTo) => JArray.Parse(OmniscienceRoutes.BuildPersonsPayload(conn, search, null, relatedTo, 100, 0))
            .Select(p => (string)p["display_name"]!).OrderBy(n => n).ToArray();

        Assert.Equal(new[] { "Bob" }, Names(null, "a"));
        Assert.Empty(Names(null, "b"));
        Assert.Equal(new[] { "Bob" }, Names("bob", null)); // not Alice, whose graph names Bob
        Assert.Equal(3, Names(null, null).Length);
    }

    /// <summary>Both directory queries named a column the summary tables do not have, so the routes answered 500.</summary>
    [Fact]
    public void Directories_ShowTheKeptMessageCounts()
    {
        Person("a", "ia", "Alice");
        Exec(@"INSERT INTO conversations(conversation_id,platform,kind,channel_id) VALUES('c1','test','dm','c1');
               INSERT INTO person_message_counts(person_id,message_count,updated_at) VALUES('a',7,0);
               INSERT INTO conversation_message_counts(conversation_id,message_count,updated_at) VALUES('c1',9,0);");
        using var conn = Db.Open();
        Assert.Equal(7, JArray.Parse(OmniscienceRoutes.BuildPersonsPayload(conn, null, null, null, 10, 0))[0].Value<long>("message_count"));
        Assert.Equal(9, JArray.Parse(OmniscienceRoutes.BuildConversationsPayload(conn, null, null, 10))[0].Value<long>("message_count"));
    }

    [Fact]
    public async Task DistinctSearches_DoNotGrowTheCacheWithoutLimit()
    {
        string prefix = "p085-" + Guid.NewGuid().ToString("N") + "|";
        for (int i = 0; i < OmniscienceRoutes.MaxCachedResponses * 2; i++)
            Assert.Equal("x", await OmniscienceRoutes.GetOrComputeAsync(prefix + i, TimeSpan.FromMinutes(5), () => "x"));
        Assert.InRange(OmniscienceRoutes.CachedResponseCount, 1, OmniscienceRoutes.MaxCachedResponses + 5);

        // The newest is still served from the cache.
        string last = await OmniscienceRoutes.GetOrComputeAsync(prefix + (OmniscienceRoutes.MaxCachedResponses * 2 - 1), TimeSpan.FromMinutes(5), () => "rebuilt");
        Assert.Equal("x", last);
        OmniscienceRoutes.InvalidateCachePrefix(prefix);
    }
}
