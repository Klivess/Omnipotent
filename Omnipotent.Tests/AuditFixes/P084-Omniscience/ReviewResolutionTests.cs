using Omnipotent.Services.Omniscience.Analytics;
using Omnipotent.Services.Omniscience.Deduction;

namespace Omnipotent.Tests.AuditFixes.P084Omniscience;

public sealed class ReviewResolutionTests : OmniscienceFixture
{
    private void Entity(string id, int mentions) => Exec(
        "INSERT INTO entities(entity_id, owner_person_id, kind, canonical_name, descriptor, mention_count) VALUES($e,'o','person',$e,'about '||$e,$n)",
        ("$e", id), ("$n", mentions));

    private void Suggest(string id, string a, string b, string status = "pending") => Exec(
        "INSERT INTO entity_merge_suggestions(suggestion_id, owner_person_id, entity_id_a, entity_id_b, score, status, created_at) VALUES($i,'o',$a,$b,0.8,$s,0)",
        ("$i", id), ("$a", a), ("$b", b), ("$s", status));

    private string Status(string id) => (string)Scalar($"SELECT status FROM entity_merge_suggestions WHERE suggestion_id='{id}'")!;

    [Fact]
    public async Task ChainedMerges_KeepOneEntityWithEverything()
    {
        Entity("x", 1); Entity("y", 2); Entity("z", 4);
        Exec("INSERT INTO entity_relationships(owner_person_id, entity_id, rel_type, created_at, updated_at) VALUES('o','z','friend',0,0)");
        Suggest("xy", "x", "y"); Suggest("yz", "y", "z");

        Assert.True(await DeductionRoutes.ResolveMergeSuggestionAsync(Db, "xy", accept: true));
        Assert.Equal("x|z", Scalar("SELECT entity_id_a||'|'||entity_id_b FROM entity_merge_suggestions WHERE suggestion_id='yz' AND status='pending'"));
        Assert.True(await DeductionRoutes.ResolveMergeSuggestionAsync(Db, "yz", accept: true));

        Assert.Equal(new[] { "x" }, Column("SELECT entity_id FROM entities"));
        Assert.Equal(7, Number("SELECT mention_count FROM entities"));
        Assert.Equal("x", Scalar("SELECT entity_id FROM entity_relationships"));
    }

    [Fact]
    public async Task SuggestionsForAPairAlreadyKnown_AreClosed()
    {
        Entity("x", 1); Entity("y", 2); Entity("z", 4); Entity("w", 1);
        Suggest("xy", "x", "y"); Suggest("yz", "y", "z"); Suggest("xz", "x", "z"); Suggest("wx", "w", "x", "rejected"); Suggest("wy", "w", "y");
        Assert.True(await DeductionRoutes.ResolveMergeSuggestionAsync(Db, "xy", accept: true));
        Assert.Equal(("rejected", "pending", "rejected"), (Status("yz"), Status("xz"), Status("wy")));
    }

    [Theory]
    [InlineData("gone", "z")]
    [InlineData("z", "gone")]
    public async Task SuggestionWithAMissingEntity_IsRefused_AndDeletesNothing(string a, string b)
    {
        Entity("z", 4);
        Suggest("s", a, b); // left behind by a merge accepted before this check existed
        Assert.False(await DeductionRoutes.ResolveMergeSuggestionAsync(Db, "s", accept: true));
        Assert.Equal(4, Number("SELECT mention_count FROM entities WHERE entity_id='z'"));
        Assert.Equal("rejected", Status("s"));
        Assert.False(await DeductionRoutes.ResolveMergeSuggestionAsync(Db, "s", accept: true));
    }

    [Fact]
    public async Task OldOrphanSuggestions_AreClosed_AtStartUpAndWithEveryAnswer()
    {
        Entity("x", 1); Entity("y", 2); Entity("z", 4);
        Suggest("xy", "x", "y"); Suggest("xz", "x", "z"); Suggest("orphan-a", "gone", "x"); Suggest("orphan-b", "x", "gone");
        await DeductionRoutes.CloseOrphanedMergeSuggestionsAsync(Db);
        Assert.Equal(new[] { "xy", "xz" }, Column("SELECT suggestion_id FROM entity_merge_suggestions WHERE status='pending' ORDER BY suggestion_id"));

        foreach (var (id, accept) in new[] { ("xy", true), ("xz", false) })
        {
            Suggest("orphan-" + id, "gone", "z");
            Assert.True(await DeductionRoutes.ResolveMergeSuggestionAsync(Db, id, accept));
            Assert.Equal("rejected", Status("orphan-" + id));
        }
        Assert.Equal(("accepted", "rejected"), (Status("xy"), Status("xz")));
    }

    [Fact]
    public async Task AcceptedIdentityLink_MovesTheMessageCountsToo()
    {
        Person("keep"); Person("zdrop");
        Conversation("c");
        Message("m1", "c", "keep", 1_000);
        Message("m2", "c", "zdrop", 500);
        Message("m3", "c", "zdrop", 9_000);
        await new ActivitySummaryStore(Db).EnsureBackfilledAsync();
        Exec("INSERT INTO person_link_suggestions(suggestion_id, person_id_a, person_id_b, score, created_at) VALUES('l','keep','zdrop',0.9,0)");

        await DeductionRoutes.ResolveLinkSuggestionAsync(Db, "l", accept: true);

        Assert.Equal("3|500|9000", Scalar("SELECT message_count||'|'||first_message_at||'|'||last_message_at FROM person_message_counts WHERE person_id='keep'"));
        Assert.Equal(0, Number("SELECT COUNT(*) FROM person_message_counts WHERE person_id='zdrop'"));
    }
}
