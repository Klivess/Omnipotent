using System.Net;
using System.Text;
using DSharpPlus;
using Omnipotent.Services.OmniscienceCapture.Domain;
using Omnipotent.Services.OmniscienceCapture.Ingest;
using Omnipotent.Services.OmniscienceCapture.Ingest.KliveBot;
using OmniscienceService = Omnipotent.Services.OmniscienceCapture.OmniscienceCapture;

namespace Omnipotent.Tests.AuditFixes.P085Omniscience;

/// <summary>Attachments (I0703), OCR (I0695), the KliveBot feed (I0729) and WhatsApp exports (I0702, I0728).</summary>
public sealed class IngestTests : OmniscienceDbTest
{
    private sealed class Stub(Func<HttpContent> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = body() });
    }

    /// <summary>Gives bytes with no declared length; stalls for good once they run out when asked to.</summary>
    private sealed class Drip(int bytes, bool stall) : Stream
    {
        private int left = bytes;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (left == 0 && stall) await Task.Delay(Timeout.Infinite, ct);
            int n = Math.Min(left, buffer.Length);
            left -= n;
            return n;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task<(bool Stored, long? KnownSize)> Download(Func<HttpContent> body, long max, long? declared = null, TimeSpan? timeout = null)
    {
        string path = Path.GetTempFileName();
        try
        {
            using var http = new HttpClient(new Stub(body));
            return await IngestPipeline.DownloadCappedAsync(http, "http://test/file", path, declared, max, timeout ?? TimeSpan.FromSeconds(30), CancellationToken.None);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ADownload_StopsAtTheCap_HoweverTheSizeIsLearnt()
    {
        Assert.Equal((true, 1000L), await Download(() => new ByteArrayContent(new byte[1000]), 1000));
        Assert.Equal((false, 5000L), await Download(() => throw new InvalidOperationException("must not be requested"), 1000, declared: 5000));
        Assert.Equal((false, 1001L), await Download(() => new ByteArrayContent(new byte[1001]), 1000));
        Assert.Equal((false, null), await Download(() => new StreamContent(new Drip(500_000, stall: false)), 1000));
    }

    [Fact]
    public async Task ABodyThatStalls_TimesOut() =>
        await Assert.ThrowsAsync<TimeoutException>(() => Download(() => new StreamContent(new Drip(10, stall: true)), 1000, timeout: TimeSpan.FromMilliseconds(200)));

    [Fact]
    public async Task AnOversizedAttachment_IsRecordedWithoutALocalCopy()
    {
        using var http = new HttpClient(new Stub(() => throw new InvalidOperationException("must not be requested")));
        await new IngestPipeline(new OmniscienceService(), Db, http).IngestAsync(new HarvestedMessage
        {
            Platform = "test", PlatformMessageId = "1", SentAt = DateTime.UtcNow, Content = "video", ConversationKind = "dm", ChannelId = "c",
            Author = new HarvestedIdentity { Platform = "test", PlatformUserId = "u", Username = "u" },
            Attachments = { new HarvestedAttachment { OriginalUrl = "http://test/big.mp4", Kind = "video", Filename = "big.mp4", SizeBytes = 400_000_000 } },
        }, CancellationToken.None);
        Assert.Equal("http://test/big.mp4|400000000|1", Scalar("SELECT original_url || '|' || size_bytes || '|' || (local_path IS NULL AND sha256 IS NULL) FROM attachments"));
    }

    [Fact]
    public async Task TheKliveBotFeed_FollowsANewClient_AndLetsGoWhenStopped()
    {
        static DiscordClient Client() => new(new DiscordConfiguration { Token = "test", TokenType = TokenType.Bot });
        using var first = Client();
        using var second = Client();
        DiscordClient? current = null;
        var feed = new KliveBotIngester(new OmniscienceService(), Db, null!, null!);
        using var stop = new CancellationTokenSource();
        Task following = feed.FollowAsync(() => Volatile.Read(ref current), TimeSpan.FromMilliseconds(10), stop.Token);
        Assert.Null(feed.AttachedClient);

        foreach (var client in new[] { first, second })
        {
            Volatile.Write(ref current, client);
            for (int i = 0; i < 500 && !ReferenceEquals(feed.AttachedClient, client); i++) await Task.Delay(10);
            Assert.Same(client, feed.AttachedClient);
        }
        stop.Cancel();
        // The stop may come during the wait between checks (cancelled) or just after it (the loop ends): both are a stop.
        try { await following.WaitAsync(TimeSpan.FromSeconds(30)); }
        catch (OperationCanceledException) { }
        Assert.Null(feed.AttachedClient);
    }

    [Fact]
    public async Task ABackfillStoppedMidPage_LeavesTheCursor_AndFinishesTheMessageInHand()
    {
        using var stop = new CancellationTokenSource();
        // The stop comes while message 2's file is being fetched; the reply is over the cap, so nothing is written to disk.
        using var http = new HttpClient(new Stub(() =>
        {
            stop.Cancel();
            var body = new ByteArrayContent(Array.Empty<byte>());
            body.Headers.ContentLength = 400_000_000;
            return body;
        }));
        var feed = new KliveBotIngester(new OmniscienceService(), Db, new IngestPipeline(new OmniscienceService(), Db, http), null!);
        static HarvestedMessage Read(int id)
        {
            var m = new HarvestedMessage
            {
                Platform = "discord", PlatformMessageId = id.ToString(), SentAt = DateTime.UtcNow, Content = "hi", ConversationKind = "guild_channel", ChannelId = "9",
                Author = new HarvestedIdentity { Platform = "discord", PlatformUserId = "u", Username = "u" },
            };
            if (id == 2) m.Attachments.Add(new HarvestedAttachment { OriginalUrl = "http://test/2.png", Kind = "image", Filename = "2.png" });
            return m;
        }
        Task Store(CancellationToken ct) => feed.StorePageAsync("discord:9", new[] { 3, 2, 1 }, Read, "1", fully: true, ct);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Store(stop.Token));
        Assert.Equal("2,3", Scalar("SELECT group_concat(id) FROM (SELECT platform_message_id id FROM messages ORDER BY 1)"));
        Assert.Equal("discord:2", Scalar("SELECT group_concat(message_id) FROM attachments"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM ingest_cursors"));

        await Store(CancellationToken.None); // the next start
        Assert.Equal(3L, Scalar("SELECT COUNT(*) FROM messages"));
        Assert.Equal("1|1", Scalar("SELECT earliest_message_id || '|' || fully_backfilled FROM ingest_cursors WHERE source_id='klivebot' AND conversation_id='discord:9'"));
    }

    private static HarvestedMessage Line(int id, string author = "ann", string? name = null, string channel = "9") => new()
    {
        Platform = "discord", PlatformMessageId = id.ToString(), SentAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(id), Content = "line " + id,
        ConversationKind = "group_dm", ChannelId = channel, ChannelTitle = "room", RawJson = "{}",
        Author = new HarvestedIdentity { Platform = "discord", PlatformUserId = author, Username = author, DisplayName = name ?? author },
    };

    [Fact]
    public async Task APage_StoresWhatOneMessageAtATimeStores_IncludingNamesThatChangeBackAndForth()
    {
        List<HarvestedMessage> Page()
        {
            var page = new List<HarvestedMessage>();
            for (int i = 1; i <= 40; i++)
            {
                // Bo writes under a name that differs from the one in the recipient list; message 7 comes twice.
                var m = Line(i == 20 ? 7 : i, i % 3 == 0 ? "bo" : "ann", i % 6 == 0 ? "Bobby" : null);
                if (i % 4 == 0) m.Author.AltNames.Add(("nick " + i % 8, "discord_nick"));
                foreach (string who in new[] { "ann", "bo", "cy", "" })
                    m.Participants.Add(new HarvestedIdentity { Platform = "discord", PlatformUserId = who, Username = who, DisplayName = who, AltNames = { ("alt " + who, "discord_global_name") } });
                page.Add(m);
            }
            return page;
        }
        // Everything but the ids made up for the rows and the times they were written.
        const string Dump = @"SELECT group_concat(x, char(10)) FROM (
            SELECT 'm' || m.message_id || m.conversation_id || i.platform_user_id || m.sent_at || m.content || m.raw_json x FROM messages m JOIN platform_identities i ON i.identity_id=m.author_identity_id
            UNION ALL SELECT 'i' || i.platform_user_id || i.platform_username || i.display_name || p.display_name FROM platform_identities i JOIN persons p ON p.person_id=i.person_id
            UNION ALL SELECT 'h' || i.platform_user_id || h.field || h.old_value || h.new_value || COUNT(*) FROM identity_history h JOIN platform_identities i ON i.identity_id=h.identity_id GROUP BY i.platform_user_id, h.field, h.old_value, h.new_value
            UNION ALL SELECT 'a' || i.platform_user_id || n.alt_name || n.source FROM identity_alt_names n JOIN platform_identities i ON i.identity_id=n.identity_id
            UNION ALL SELECT 'c' || c.conversation_id || c.kind || c.title || i.platform_user_id FROM conversations c JOIN conversation_participants cp ON cp.conversation_id=c.conversation_id JOIN platform_identities i ON i.identity_id=cp.identity_id
            ORDER BY 1)";
        using var http = new HttpClient();
        var pipeline = new IngestPipeline(new OmniscienceService(), Db, http);
        await pipeline.IngestAsync(Line(5), CancellationToken.None);
        foreach (var m in Page()) await pipeline.IngestAsync(m, CancellationToken.None);
        string oneAtATime = (string)Scalar(Dump)!;
        Assert.Contains("Bobby", oneAtATime);

        Exec("DELETE FROM identity_history; DELETE FROM identity_alt_names; DELETE FROM conversation_participants; DELETE FROM messages; DELETE FROM conversations; DELETE FROM platform_identities; DELETE FROM persons;");
        await pipeline.IngestAsync(Line(5), CancellationToken.None);
        await pipeline.IngestPageAsync(Page(), CancellationToken.None);
        Assert.Equal(oneAtATime, Scalar(Dump));
    }

    [Fact]
    public async Task AMessageThatCannotBeStored_KeepsThoseBeforeIt_AndThePageCanBeReadAgain()
    {
        using var http = new HttpClient();
        var pipeline = new IngestPipeline(new OmniscienceService(), Db, http);
        var bad = Line(3, channel: "new");
        bad.ConversationKind = null!; // a new conversation has to have one
        await Assert.ThrowsAnyAsync<Exception>(() => pipeline.IngestPageAsync(new[] { Line(1), Line(2), bad, Line(4) }, CancellationToken.None));
        Assert.Equal("1,2", Scalar("SELECT group_concat(id) FROM (SELECT platform_message_id id FROM messages ORDER BY 1)"));

        await pipeline.IngestPageAsync(new[] { Line(1), Line(2), Line(3, channel: "new"), Line(4) }, CancellationToken.None);
        Assert.Equal("1,2,3,4", Scalar("SELECT group_concat(id) FROM (SELECT platform_message_id id FROM messages ORDER BY 1)"));
    }

    [Fact]
    public async Task APageStoppedDuringADownload_HasStoredNothingAfterTheMessageInHand()
    {
        using var stop = new CancellationTokenSource();
        long storedMeanwhile = 0;
        using var http = new HttpClient(new Stub(() =>
        {
            storedMeanwhile = (long)Scalar("SELECT COUNT(*) FROM messages")!;
            stop.Cancel();
            var body = new ByteArrayContent(Array.Empty<byte>());
            body.Headers.ContentLength = 400_000_000;
            return body;
        }));
        var page = new[] { Line(1), Line(2), Line(3), Line(4) };
        page[1].Attachments.Add(new HarvestedAttachment { OriginalUrl = "http://test/2.png", Kind = "image", Filename = "2.png" });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new IngestPipeline(new OmniscienceService(), Db, http).IngestPageAsync(page, stop.Token));
        Assert.Equal(2, storedMeanwhile);
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM messages"));
        Assert.Equal("discord:2", Scalar("SELECT group_concat(message_id) FROM attachments"));
    }

    [Fact]
    public async Task LiveMessagesDuringABackfill_AreStoredOnce()
    {
        using var http = new HttpClient();
        var pipeline = new IngestPipeline(new OmniscienceService(), Db, http);
        var pages = Task.Run(async () =>
        {
            for (int p = 0; p < 5; p++) await pipeline.IngestPageAsync(Enumerable.Range(p * 100, 100).Select(i => Line(i)).ToList(), CancellationToken.None);
        });
        var live = Task.Run(async () =>
        {
            for (int i = 0; i < 600; i += 7) await pipeline.IngestAsync(Line(i), CancellationToken.None);
        });
        await Task.WhenAll(pages, live);
        Assert.Equal(500L + Enumerable.Range(0, 600).Count(i => i % 7 == 0 && i >= 500), Scalar("SELECT COUNT(*) FROM messages"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM persons"));
    }

    [Fact]
    public async Task ACallerStoppedMidDownload_StillGetsTheAttachment()
    {
        using var stop = new CancellationTokenSource();
        using var http = new HttpClient(new Stub(() =>
        {
            stop.Cancel();
            var body = new ByteArrayContent(Array.Empty<byte>());
            body.Headers.ContentLength = 400_000_000;
            return body;
        }));
        await new IngestPipeline(new OmniscienceService(), Db, http).IngestAsync(new HarvestedMessage
        {
            Platform = "test", PlatformMessageId = "1", SentAt = DateTime.UtcNow, ConversationKind = "dm", ChannelId = "c",
            Author = new HarvestedIdentity { Platform = "test", PlatformUserId = "u", Username = "u" },
            Attachments = { new HarvestedAttachment { OriginalUrl = "http://test/a.png", Kind = "image", Filename = "a.png" } },
        }, stop.Token);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM attachments"));
    }
}
