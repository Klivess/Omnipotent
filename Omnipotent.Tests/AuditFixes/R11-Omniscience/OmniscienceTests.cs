using DSharpPlus;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.Omniscience.Analytics;
using Omnipotent.Services.Omniscience.Deduction;
using Omnipotent.Services.Omniscience.Domain;
using Omnipotent.Services.Omniscience.Ingest;
using Omnipotent.Services.Omniscience.Ingest.KliveBot;
using Omnipotent.Services.Omniscience.Scheduling;
using Omnipotent.Tests.AuditFixes.P084Omniscience;
using System.Collections.Concurrent;
using OmniscienceService = Omnipotent.Services.Omniscience.Omniscience;

namespace Omnipotent.Tests.AuditFixes.R11Omniscience;

/// <summary>What KliveBot missed while it was offline (I0691), event retention (I0700) and accepted identity links (I0705).</summary>
public sealed class OmniscienceTests : OmniscienceFixture
{
    // ── I0691 ──

    private const string Room = "discord:9";

    private KliveBotIngester Feed() => new(new OmniscienceService(), Db, new IngestPipeline(new OmniscienceService(), Db, new HttpClient()), null!);

    private void Cursor(string? earliest, string? latest, bool fully, long syncedAt, string conversation = Room) => Exec(
        "INSERT INTO ingest_cursors(source_id, conversation_id, earliest_message_id, latest_message_id, fully_backfilled, last_synced_at) VALUES('klivebot',$c,$e,$l,$f,$t)",
        ("$c", conversation), ("$e", (object?)earliest ?? DBNull.Value), ("$l", (object?)latest ?? DBNull.Value), ("$f", fully ? 1 : 0), ("$t", syncedAt));

    private string Saved() => (string)Scalar("SELECT earliest_message_id||'|'||latest_message_id||'|'||fully_backfilled FROM ingest_cursors WHERE conversation_id='" + Room + "'")!;

    private static HarvestedMessage Read(ulong id) => new()
    {
        Platform = "discord", PlatformMessageId = id.ToString(), SentAt = DateTimeOffset.FromUnixTimeMilliseconds((long)id * 1000).UtcDateTime, Content = "message " + id,
        ConversationKind = "guild_channel", ChannelId = "9", Author = new HarvestedIdentity { Platform = "discord", PlatformUserId = "u", Username = "u" },
    };

    /// <summary>A channel holding messages 1 to <paramref name="last"/>, paged forward as Discord does: newest first within a page.</summary>
    private static Func<ulong, Task<IReadOnlyList<ulong>>> Channel(ulong last, List<ulong> asked, int failAt = -1) => after =>
    {
        asked.Add(after);
        if (asked.Count == failAt) throw new HttpRequestException("offline");
        IReadOnlyList<ulong> page = Enumerable.Range(1, 100).Select(i => after + (ulong)i).Where(id => id <= last).Reverse().ToList();
        return Task.FromResult(page);
    };

    private static Task<int> CatchUp(KliveBotIngester feed, Func<ulong, Task<IReadOnlyList<ulong>>> channel, bool isDm = false) =>
        feed.CatchUpChannelAsync(Room, isDm, channel, id => id, Read, TimeSpan.Zero, CancellationToken.None);

    [Fact]
    public async Task MessagesSentWhileOffline_AreReadForward_FromTheNewestOneStored()
    {
        Cursor("40", "100", fully: true, syncedAt: 0); // fully backfilled channels used to be skipped for good
        var asked = new List<ulong>();
        var feed = Feed();
        Assert.Equal(250, await CatchUp(feed, Channel(350, asked)));
        Assert.Equal(new ulong[] { 100, 200, 300 }, asked);
        Assert.Equal("250|101|350", Scalar("SELECT COUNT(*)||'|'||MIN(CAST(platform_message_id AS INTEGER))||'|'||MAX(CAST(platform_message_id AS INTEGER)) FROM messages"));
        Assert.Equal("40|350|1", Saved());

        // Nothing new: one request, and the cursor stays.
        Assert.Equal(0, await CatchUp(feed, Channel(350, asked)));
        Assert.Equal((350UL, 4), (asked[^1], asked.Count));
        Assert.Equal("40|350|1", Saved());
    }

    [Fact]
    public async Task ACatchUpThatFails_GoesOnFromTheLastPageStored()
    {
        Cursor("40", "100", fully: false, syncedAt: 0);
        var asked = new List<ulong>();
        await Assert.ThrowsAsync<HttpRequestException>(() => CatchUp(Feed(), Channel(350, asked, failAt: 2)));
        Assert.Equal("40|200|0", Saved());
        Assert.Equal(150, await CatchUp(Feed(), Channel(350, asked)));
        Assert.Equal("40|350|0", Saved());
        Assert.Equal(250, Number("SELECT COUNT(*) FROM messages"));
    }

    [Fact]
    public async Task ACursorFromBeforeForwardPaging_StartsAtWhatWasStoredByThen_NotAtLiveMessagesSince()
    {
        Person("a");
        foreach (var (id, at) in new[] { ("50", 50_000L), ("60", 60_000L), ("900", long.MaxValue / 2) })
            Exec("INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, author_identity_id, sent_at, captured_at) VALUES('discord:'||$m,'discord',$m,$c,'id-a',$t,0)",
                ("$m", id), ("$c", Room), ("$t", at));
        using var client = new DiscordClient(new DiscordConfiguration { Token = "test", TokenType = TokenType.Bot });
        var feed = Feed();
        using var stop = new CancellationTokenSource();
        Task following = feed.FollowAsync(() => client, TimeSpan.FromMilliseconds(10), stop.Token);
        for (int i = 0; i < 500 && feed.AttachedClient == null; i++) await Task.Delay(10);

        Assert.Null(feed.CatchUpFrom(Room, isDm: false)); // a channel never read is walked backwards from its newest message
        Assert.Equal(60UL, feed.CatchUpFrom(Room, isDm: true)); // a direct message is not
        Cursor("40", null, fully: true, syncedAt: 55_000);
        Assert.Equal(50UL, feed.CatchUpFrom(Room, isDm: false));
        Cursor("7", null, fully: false, syncedAt: 55_000, "discord:no-messages");
        Assert.Equal(7UL, feed.CatchUpFrom("discord:no-messages", isDm: false));
        Cursor(null, null, fully: true, syncedAt: 55_000, "discord:was-empty");
        Assert.Equal(0UL, feed.CatchUpFrom("discord:was-empty", isDm: false));

        stop.Cancel();
        try { await following.WaitAsync(TimeSpan.FromSeconds(30)); } // a stop just after a check ends the loop without cancelling it
        catch (OperationCanceledException) { }
    }

    // ── I0691: the loop that runs the catch-up ──

    /// <summary>Discord as the bot sees it: channels holding messages 1 to their newest, and what goes wrong on the way.</summary>
    private sealed class Discord
    {
        public readonly ConcurrentDictionary<string, ulong> Newest = new();
        public readonly ConcurrentQueue<string> Asked = new();
        public volatile bool ServersLoaded = true;
        public Func<string, Exception?> Fail = _ => null; // given "room>after" or "room<before"

        public KliveBotIngester.RoomSource<(string Room, ulong Id)> Source(Func<List<string>>? directMessages = null) => new(
            () => (directMessages?.Invoke() ?? new()).Select(Room).ToList(),
            () => (ServersLoaded ? Newest.Keys.Where(k => !k.Contains("dm")).Order().Select(Room).ToList() : new(), true),
            m => m.Id);

        private KliveBotIngester.Room<(string Room, ulong Id)> Room(string room) => new(room, "discord:" + room,
            after => Page($"{room}>{after}", Enumerable.Range(1, 100).Select(i => after + (ulong)i).Where(id => id <= Newest[room]).Reverse(), room),
            before => Page($"{room}<{before}", Enumerable.Range(1, 100).Select(i => (long)(before ?? Newest[room] + 1) - i).Where(id => id > 0).Select(id => (ulong)id), room),
            m =>
            {
                var read = Read(m.Id);
                read.PlatformMessageId = m.Room + "-" + m.Id;
                read.ChannelId = m.Room;
                return read;
            });

        private Task<IReadOnlyList<(string, ulong)>> Page(string request, IEnumerable<ulong> ids, string room)
        {
            Asked.Enqueue(request);
            return Fail(request) is { } error
                ? Task.FromException<IReadOnlyList<(string, ulong)>>(error)
                : Task.FromResult<IReadOnlyList<(string, ulong)>>(ids.Select(id => (room, id)).ToList());
        }
    }

    private static KliveBotIngester.BackfillPace Pace(int settleMs = 0, int retryMs = 600_000) =>
        new(TimeSpan.FromMilliseconds(settleMs), TimeSpan.Zero, TimeSpan.FromMilliseconds(retryMs), TimeSpan.FromMilliseconds(retryMs * 4L));

    private static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 1000 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }

    private string? Latest(string room) => Scalar($"SELECT latest_message_id FROM ingest_cursors WHERE conversation_id='discord:{room}'") as string;

    [Fact]
    public async Task ASlowRequest_IsThatChannelsFailure_AndLaterSessionsAreStillCaughtUp()
    {
        Cursor("1", "10", fully: true, 0, "discord:a"); Cursor("1", "10", fully: true, 0, "discord:b");
        var discord = new Discord { Newest = { ["a"] = 12, ["b"] = 12, ["c"] = 5 } };
        bool slow = true;
        discord.Fail = r => slow && (r.StartsWith("a>") || r.StartsWith("c<")) ? new TaskCanceledException("HttpClient.Timeout") : null;
        var feed = Feed();
        using var stop = new CancellationTokenSource();
        // The list of direct messages comes from the database, which can fail too.
        Task run = feed.BackfillAsync(discord.Source(() => slow ? throw new InvalidOperationException("database is locked") : new()), Pace(), stop.Token);
        await Until(() => discord.Asked.Contains("c<") && Latest("b") == "12");
        Assert.Equal("10", Latest("a"));

        slow = false;
        discord.Newest["b"] = 15; // sent during the next disconnect
        feed.SessionBegan();
        await Until(() => Latest("a") == "12" && Latest("b") == "15" && Latest("c") == "5");
        discord.Newest["b"] = 17;
        feed.SessionBegan();
        await Until(() => Latest("b") == "17");

        Assert.False(run.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task AFailedChannel_IsReadAgainWithoutANewSession_AndTheOthersAreNot()
    {
        Cursor("1", "10", fully: true, 0, "discord:a"); Cursor("1", "10", fully: true, 0, "discord:b");
        var discord = new Discord { Newest = { ["a"] = 12, ["b"] = 12 } };
        int failures = 2;
        discord.Fail = r => r.StartsWith("a>") && failures-- > 0 ? new HttpRequestException("502") : null;
        using var stop = new CancellationTokenSource();
        Task run = Feed().BackfillAsync(discord.Source(), Pace(retryMs: 20), stop.Token);
        await Until(() => Latest("a") == "12");
        await Task.Delay(300); // complete: nothing runs until the next session
        Assert.Equal(new[] { "a>10", "b>10", "a>10", "a>10" }, discord.Asked);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task ASessionBegunDuringTheWalk_IsCaughtUpOnceItsServersHaveArrived()
    {
        Cursor("1", "10", fully: true, 0, "discord:a");
        var discord = new Discord { Newest = { ["a"] = 10, ["b"] = 450 } };
        var feed = Feed();
        discord.Fail = r =>
        {
            if (r != "b<351") return null;
            // The bot reconnects while b is walked: its server list is empty until a moment after the session has begun.
            discord.ServersLoaded = false;
            discord.Newest["a"] = 13;
            feed.SessionBegan();
            _ = Task.Delay(300).ContinueWith(_ => discord.ServersLoaded = true);
            return null;
        };
        using var stop = new CancellationTokenSource();
        Task run = feed.BackfillAsync(discord.Source(), Pace(settleMs: 1000), stop.Token);
        await Until(() => Latest("a") == "13" && Number("SELECT COUNT(*) FROM messages WHERE conversation_id='discord:b'") == 450);
        var asked = discord.Asked.ToList();
        Assert.True(asked.IndexOf("a>10") < asked.IndexOf("b<351"));
        Assert.True(asked.LastIndexOf("a>10") < asked.IndexOf("b<251")); // before the walk went on
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task WhereAFirstCatchUpStarts_IsKeptWhenItFails()
    {
        Person("a"); Conversation("discord:dm");
        Message("50", "discord:dm", "a", 50_000);
        var discord = new Discord { Newest = { ["dm"] = 60 } };
        discord.Fail = _ => new HttpRequestException("502");
        var feed = Feed();
        feed.SessionBegan();
        using var stop = new CancellationTokenSource();
        Task run = feed.BackfillAsync(discord.Source(() => new() { "dm" }), Pace(), stop.Token);
        await Until(() => discord.Asked.Contains("dm>50"));
        Message("70", "discord:dm", "a", 70_000); // received live before the next session
        discord.Fail = _ => null;
        feed.SessionBegan();
        await Until(() => Latest("dm") == "60");
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public void OnlyTheBotsOwnDirectMessages_AreCaughtUp()
    {
        Person("bot"); Person("self"); Person("ana");
        foreach (var (conversation, kind, people) in new[]
                 {
                     ("discord:1", "dm", new[] { "bot", "ana" }), ("discord:2", "dm", new[] { "self", "ana" }), ("discord:3", "guild_channel", new[] { "bot", "ana" }),
                 })
        {
            Conversation(conversation, kind);
            foreach (string p in people) Exec("INSERT INTO conversation_participants(conversation_id, identity_id) VALUES($c,'id-'||$p)", ("$c", conversation), ("$p", p));
        }
        Assert.Equal(new[] { "discord:1" }, Feed().OwnDirectMessages("u-bot"));
        Assert.Empty(Feed().OwnDirectMessages(null));
    }

    // ── I0700 ──

    [Fact]
    public async Task Retention_PrunesOldReactions_AndKeepsDeletedMessagesUntilAskedOtherwise()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), old = now - 400 * 86_400_000L, recent = now - 86_400_000L;
        foreach (var (at, name) in new[] { (old, "old"), (recent, "recent") })
        {
            foreach (string action in new[] { "add", "remove", "snapshot" })
                Exec("INSERT INTO reaction_events(platform_message_id, reactor_platform_user_id, emoji, action, occurred_at) VALUES($m,'u','x',$a,$t)", ("$m", name), ("$a", action), ("$t", at));
            Exec("INSERT INTO message_deletes(message_id, content, deleted_at) VALUES($m,'gone',$t)", ("$m", name), ("$t", at));
            Exec("INSERT INTO typing_events(platform_user_id, started_at) VALUES('u',$t)", ("$t", at));
        }

        var done = await MaintenanceJobs.PruneEventsAsync(Db, 365, deletedMessageDays: 0, CancellationToken.None);
        Assert.Equal(new[] { ("presence_events", 365, 0), ("typing_events", 365, 1), ("reaction_events", 365, 2) }, done);
        Assert.Equal(new[] { "old snapshot", "recent add", "recent remove", "recent snapshot" },
            Column("SELECT platform_message_id||' '||action FROM reaction_events ORDER BY 1"));
        Assert.Equal(new[] { "old", "recent" }, Column("SELECT message_id FROM message_deletes ORDER BY 1"));

        Assert.Contains(("message_deletes", 365, 1), await MaintenanceJobs.PruneEventsAsync(Db, 365, deletedMessageDays: 365, CancellationToken.None));
        Assert.Equal(new[] { "recent" }, Column("SELECT message_id FROM message_deletes"));
    }

    // ── I0705 ──

    private void Suggest(string id, string a, string b) => Exec(
        "INSERT INTO person_link_suggestions(suggestion_id, person_id_a, person_id_b, score, created_at) VALUES($i,$a,$b,0.9,0)", ("$i", id), ("$a", a), ("$b", b));

    private string Status(string id) => (string)Scalar($"SELECT status FROM person_link_suggestions WHERE suggestion_id='{id}'")!;

    [Fact]
    public async Task AcceptedLink_TakesThePeopleMergedEarlierWithIt()
    {
        Person("a"); Person("b"); Person("c");
        await new ActivitySummaryStore(Db).EnsureBackfilledAsync();
        Suggest("bc", "b", "c"); Suggest("ab", "a", "b");
        Assert.Null(await DeductionRoutes.ResolveLinkSuggestionAsync(Db, "bc", accept: true));
        Assert.Null(await DeductionRoutes.ResolveLinkSuggestionAsync(Db, "ab", accept: true));
        Assert.Equal(new[] { "b>a", "c>a" }, Column("SELECT person_id||'>'||merged_into_person_id FROM persons WHERE merged_into_person_id IS NOT NULL ORDER BY 1")); // c>b pointed at a merged person
        Assert.Equal(3, Number("SELECT COUNT(*) FROM platform_identities WHERE person_id='a'"));
    }

    [Fact]
    public async Task ALinkThatCannotBeMerged_StaysOpen_AndAnAnswerIsGivenOnce()
    {
        Person("a"); Person("b"); Person("z");
        await new ActivitySummaryStore(Db).EnsureBackfilledAsync();
        Exec("UPDATE persons SET merged_into_person_id='z' WHERE person_id='b'");
        Suggest("ab", "a", "b"); Suggest("az", "a", "z");
        Assert.NotNull(await DeductionRoutes.ResolveLinkSuggestionAsync(Db, "ab", accept: true));
        Assert.Equal("pending", Status("ab"));
        Assert.Equal(1, Number("SELECT COUNT(*) FROM platform_identities WHERE person_id='a'"));

        Assert.Null(await DeductionRoutes.ResolveLinkSuggestionAsync(Db, "az", accept: false));
        Assert.NotNull(await DeductionRoutes.ResolveLinkSuggestionAsync(Db, "az", accept: true)); // a second tab, still showing it
        Assert.Equal("rejected", Status("az"));
        Assert.Equal(0, Number("SELECT COUNT(*) FROM persons WHERE person_id='z' AND merged_into_person_id IS NOT NULL"));
    }

    // ── the test suite's own pools ──

    [Fact]
    public void ClearingATestsPools_ReleasesItsFiles_AndLeavesOtherDatabasesAlone()
    {
        string root = Path.Combine(Path.GetTempPath(), "pools-" + Guid.NewGuid().ToString("N")), mine = Path.Combine(root, "mine"), beside = Path.Combine(root, "mine-too");
        Directory.CreateDirectory(mine);
        Directory.CreateDirectory(beside);
        void Touch(string file, string extra = "")
        {
            using var c = new SqliteConnection("Data Source=" + file + extra);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS t(x)";
            cmd.ExecuteNonQuery();
        }
        string own = Path.Combine(mine, "a.db"), other = Path.Combine(beside, "a.db");
        // Whether the other database's pooled connection is still open shows in its file being held (Windows only). Another
        // test, or a store it closes, may empty every pool in the process at that moment, so one held file in a few tries is
        // the proof; if ClearUnder let go of the other database too, no try would find it held.
        bool leftAlone = false;
        for (int i = 0; i < 20 && !leftAlone; i++)
        {
            Touch(own); Touch(own, ";Default Timeout=5"); Touch(other);
            TestSqlitePools.ClearUnder(mine);
            File.Delete(own);
            try { File.Delete(other); }
            catch (IOException) { leftAlone = true; }
        }
        if (OperatingSystem.IsWindows()) Assert.True(leftAlone, "clearing one folder's pools also closed another folder's database");
        TestSqlitePools.ClearUnder(other);
        Directory.Delete(root, true);
    }
}
