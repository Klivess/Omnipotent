using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Omniscience.Analytics;
using Omnipotent.Services.Omniscience.Analytics.Modules;

namespace Omnipotent.Tests.AuditFixes.P084Omniscience;

public sealed class AnalyticModuleTests : OmniscienceFixture
{
    private JObject Compute(IPersonAnalyticModule module, string person = "me")
        => module.ComputeAsync(person, Db, CancellationToken.None).GetAwaiter().GetResult();

    // ── the neighbour read ──

    [Fact]
    public void Turns_MatchAFullReadOfEveryConversation()
    {
        Person("me"); Person("you"); Person("them");
        Conversation("a"); Conversation("b", "channel", "Guild"); Conversation("empty");
        var random = new Random(7);
        string[] people = { "me", "you", "them" };
        var expected = new List<PersonTurn>();
        foreach (var (conversation, facet) in new[] { ("a", "dm"), ("b", "server:Guild") })
        {
            long at = 0;
            var all = new List<(string Person, long At)>();
            for (int i = 0; i < 300; i++)
            {
                at += random.Next(4) == 0 ? 0 : random.Next(1, 200_000); // equal times happen
                string who = people[random.Next(3)];
                all.Add((who, at));
                Message($"{conversation}{i}", conversation, who, at);
            }
            for (int i = 0; i < all.Count; i++)
                if (all[i].Person == "me")
                    expected.Add(new PersonTurn(conversation, facet, all[i].At,
                        i == 0 ? null : all[i - 1].At, i > 0 && all[i - 1].Person == "me",
                        i == all.Count - 1 ? null : all[i + 1].At, i < all.Count - 1 && all[i + 1].Person == "me"));
        }
        using var conn = Db.Open();
        Assert.Equal(expected, AnalyticHelpers.LoadTurns(conn, "me"));
    }

    [Fact]
    public void ReplyKillerAndBurst_ReadTheSameConversationAsBefore()
    {
        Person("me"); Person("you");
        Conversation("c");
        const long minute = 60_000;
        // you, me (10 s later), me (20 s later), you (3 h later), me (1 min later, nothing after)
        Message("1", "c", "you", 0);
        Message("2", "c", "me", 10_000);
        Message("3", "c", "me", 30_000);
        Message("4", "c", "you", 30_000 + 180 * minute);
        Message("5", "c", "me", 30_000 + 181 * minute);

        var reply = Compute(new ResponseBehaviourModule());
        Assert.Equal((2, 3, 1), (reply.Value<int>("samples"), reply.Value<int>("total_person_messages"), reply.Value<int>("conversations_participated")));
        Assert.Equal(35, reply.Value<double>("avg_response_seconds"));
        Assert.Equal(0, reply.Value<double>("initiation_rate"));

        var killer = Compute(new ConversationKillerModule());
        Assert.Equal((2, 1.0), (killer.Value<int>("messages_analysed"), killer.Value<double>("killer_score")));

        var burst = Compute(new MessageBurstModule());
        Assert.Equal((2, 2), (burst.Value<int>("bursts"), burst.Value<int>("max_burst_length")));
    }

    [Fact]
    public void ARun_ReadsTheHistoryOnce_AndOnlyForItsOwnPerson()
    {
        Person("me"); Person("you");
        Conversation("c");
        Message("1", "c", "me", 1);
        using var conn = Db.Open();
        List<AnalyticMessage> first;
        using (AnalyticRunScope.Begin("me"))
        {
            first = AnalyticHelpers.LoadMessages(conn, "me");
            Assert.Same(first, AnalyticHelpers.LoadMessages(conn, "me"));
            Assert.Same(AnalyticHelpers.LoadTurns(conn, "me"), AnalyticHelpers.LoadTurns(conn, "me"));
            Assert.Empty(AnalyticHelpers.LoadMessages(conn, "you"));
            Assert.Single(AnalyticHelpers.LoadMessages(conn, "me"));
        }
        Message("2", "c", "me", 2);
        Assert.Equal(2, AnalyticHelpers.LoadMessages(conn, "me").Count); // the next run sees new messages
    }

    // ── mentions ──

    [Fact]
    public void NameMatcher_FindsWhatTheWholeWordRegexFound()
    {
        string[] names = { "Sam", "max", "o'brien", "jake smith", "smith", "x_x", "zoë", "->", "héllo", "abc-def", "...", "Name That Is Far Too Long To Be Matched" };
        var matcher = new MentionAffinityModule.NameMatcher(names.Select(n => (n, n, n)));
        string[] pieces = { "sam", "same", "max", "o'brien", "jake", "smith", "x_x", "zoë", "héllo", "abc-def", "abc", "...", "1", "_", " ", " ", ", ", "!", "-", "\n" };
        var random = new Random(3);
        for (int i = 0; i < 3000; i++)
        {
            string text = string.Concat(Enumerable.Range(0, random.Next(1, 12)).Select(_ => pieces[random.Next(pieces.Length)]));
            var hits = new SortedSet<int>();
            matcher.Find(text, hits);
            var expected = names.Where(n => n.Length is >= 3 and <= 32)
                .Where(n => Regex.IsMatch(text, "(^|[^a-z0-9_])" + Regex.Escape(n.ToLowerInvariant()) + "($|[^a-z0-9_])"));
            Assert.Equal(expected.OrderBy(n => n, StringComparer.Ordinal), hits.Select(h => matcher.Owner(h).PersonId).OrderBy(n => n, StringComparer.Ordinal));
        }
    }

    [Fact]
    public void MentionAffinity_RanksPeopleByWhatIsSaidAboutThem()
    {
        Person("me"); Person("p1", displayName: "Sam"); Person("p2", displayName: "Maxine");
        Conversation("c");
        Message("1", "c", "me", 1, "i love Sam");
        Message("2", "c", "me", 2, "sam is great");
        Message("3", "c", "me", 3, "the same samples"); // not Sam
        Message("4", "c", "me", 4, "i hate maxine");
        Message("5", "c", "me", 5, "maxine is awful");
        var ranked = (JArray)Compute(new MentionAffinityModule())["liked_people"]!;
        Assert.Equal(new[] { ("p1", 2), ("p2", 2) }, ranked.Select(r => (r.Value<string>("person_id")!, r.Value<int>("mentions"))));
        Assert.Equal(2, ranked[1].Value<int>("negative_mentions"));
    }

    // ── timezone ──

    /// <summary>300 messages through a UK day, 08:00 to midnight UTC.</summary>
    private void UkHours()
    {
        Person("me");
        Conversation("c");
        using var conn = Db.Open();
        using var tx = conn.BeginTransaction();
        for (int i = 0; i < 300; i++)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, author_identity_id, sent_at, captured_at, content)
                VALUES('h'||$i,'discord','h'||$i,'c','id-me',$t,0,'hello')";
            cmd.Parameters.AddWithValue("$i", i);
            cmd.Parameters.AddWithValue("$t", new DateTimeOffset(2026, 1, 1 + i / 20, 9 + i % 15, i % 60, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private void Say(params string[] texts)
    {
        foreach (var t in texts) Message(Guid.NewGuid().ToString("N"), "c", "me", new DateTimeOffset(2026, 2, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(), t);
    }

    [Theory]
    [InlineData("la la la", "la")]
    [InlineData("japan has the best anime", "watching a video about japan", "japan japan")]
    [InlineData("i'm in bed watching japan videos", "i'm in class reading about china")]
    public void PassingPlaceMentions_DoNotMoveTheOffset(params string[] texts)
    {
        UkHours();
        int before = Compute(new TimezoneInferenceModule()).Value<int>("inferred_utc_offset_minutes");
        Say(texts);
        var after = Compute(new TimezoneInferenceModule());
        Assert.Equal(before, after.Value<int>("inferred_utc_offset_minutes"));
        Assert.Null(after.Value<string>("inferred_region"));
    }

    [Theory]
    [InlineData("i live in japan", 540)]
    [InlineData("I’m originally from the north of nowhere but i'm currently based in Tokyo", 540)]
    [InlineData("im from south london", 0)]
    [InlineData("i am in Los Angeles", -480)]
    public void SayingWhereTheyAre_SetsTheOffset(string text, int offset)
    {
        UkHours();
        Say(text);
        Assert.Equal(offset, Compute(new TimezoneInferenceModule()).Value<int>("inferred_utc_offset_minutes"));
    }

    [Fact]
    public void RepeatedMentionsThatFitTheirHours_SetTheOffset()
    {
        UkHours();
        Say("the uk is cold", "typical uk weather", "japan is far", "japan again", "japan once more");
        var result = Compute(new TimezoneInferenceModule());
        Assert.Equal((0, "United Kingdom"), (result.Value<int>("inferred_utc_offset_minutes"), result.Value<string>("inferred_region")!));
    }

    // ── mood ──

    [Fact]
    public void MoodScan_GivesTheSameAnomaliesAsTheFullScan()
    {
        Person("me");
        Conversation("c");
        var random = new Random(11);
        string[] happy = { "love", "good", "nice", "bad" }, unhappy = { "sad", "hate" };
        var days = new SortedDictionary<DateTime, double>();
        var day = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 250; i++)
        {
            day = day.AddDays(random.Next(10) == 0 ? random.Next(2, 9) : 1);
            string word = i > 40 && i % 50 < 8 ? unhappy[random.Next(2)] : happy[random.Next(4)]; // a bad week now and then
            days[day.Date] = SentimentModule.Lex[word];
            Message("m" + i, "c", "me", new DateTimeOffset(day).ToUnixTimeMilliseconds(), word);
        }

        var expected = new List<(string, double)>();
        DateTime? last = null;
        double current = 0;
        foreach (var d in days.Keys)
        {
            var win = days.Where(x => x.Key <= d && (d - x.Key).TotalDays < 7).Select(x => x.Value).ToList();
            var bas = days.Where(x => (d - x.Key).TotalDays is >= 7 and < 97).Select(x => x.Value).ToList();
            if (win.Count < 3 || bas.Count < 14) continue;
            double mean = bas.Average();
            double z = (win.Average() - mean) / Math.Max(0.05, Math.Sqrt(bas.Average(x => Math.Pow(x - mean, 2))));
            if (d == days.Keys.Last()) current = z;
            if (Math.Abs(z) >= 1.5 && (last == null || (d - last.Value).TotalDays > 7)) { expected.Add((d.ToString("yyyy-MM-dd"), Math.Round(z, 2))); last = d; }
        }

        var result = Compute(new MoodTrajectoryModule());
        Assert.NotEmpty(expected);
        Assert.Equal(expected.TakeLast(10), result["anomalies"]!.Select(a => (a.Value<string>("date")!, a.Value<double>("z_score"))));
        Assert.Equal(Math.Round(current, 2), result.Value<double>("current_mood_z_score"));
    }

    // ── reactions ──

    private void React(string message, string reactor, string emoji, string action, int count = 1) => Exec(
        "INSERT INTO reaction_events(platform_message_id, reactor_platform_user_id, emoji, action, count, occurred_at) VALUES($m,$r,$e,$a,$c,0)",
        ("$m", message), ("$r", reactor), ("$e", emoji), ("$a", action), ("$c", count));

    [Fact]
    public void Reactions_ThatWereTakenBack_DoNotCount()
    {
        Person("me"); Person("you");
        Conversation("c");
        Message("mine", "c", "me", 1);
        Message("yours", "c", "you", 2);

        React("yours", "u-me", "clown", "add"); React("yours", "u-me", "clown", "remove");
        React("yours", "u-me", "heart", "add"); React("yours", "u-me", "heart", "remove"); React("yours", "u-me", "heart", "add");
        React("yours", "u-me", "old", "remove"); // added before capture began
        React("mine", "u-you", "clown", "add"); React("mine", "u-you", "clown", "remove");
        React("mine", "u-you", "fire", "add");
        React("mine", "", "star", "snapshot", 4);

        var result = Compute(new ReactionAffinityModule());
        Assert.Equal((1, 5), (result.Value<int>("reactions_given"), result.Value<int>("reactions_received")));
        Assert.Equal("heart", result.SelectToken("top_reacted_to[0].top_emoji[0].emoji")!.Value<string>());
        Assert.Equal(1, result.SelectToken("top_reactors[0].count")!.Value<int>());
    }
}
