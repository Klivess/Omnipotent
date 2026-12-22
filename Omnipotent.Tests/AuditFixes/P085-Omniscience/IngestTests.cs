using System.Net;
using System.Text;
using DSharpPlus;
using Omnipotent.Services.Omniscience.Domain;
using Omnipotent.Services.Omniscience.Ingest;
using Omnipotent.Services.Omniscience.Ingest.Imports;
using Omnipotent.Services.Omniscience.Ingest.KliveBot;
using OmniscienceService = Omnipotent.Services.Omniscience.Omniscience;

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
    public async Task WithNoOcrEngine_ImagesStayUnprocessed()
    {
        Person("p", "i1");
        Message("m1", "i1", 1);
        for (int i = 0; i < 3; i++)
            Exec("INSERT INTO attachments(attachment_id,message_id,kind,local_path) VALUES($a,'m1','image',$p)", ("$a", "a" + i), ("$p", Path.Combine(Path.GetTempPath(), "none.png")));
        // A service without a manager cannot log the download, so the engine never comes up.
        using var ocr = new OcrService(new OmniscienceService(), Db, new HttpClient(new Stub(() => throw new HttpRequestException("offline"))));
        Assert.Equal(0, await ocr.BackfillBatchAsync(300, CancellationToken.None));
        Assert.Equal(3L, Scalar("SELECT COUNT(*) FROM attachments WHERE ocr_text IS NULL"));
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

    private static (string ChannelId, string Title, string? LegacyChannel) Identify(string file, params string[] lines) =>
        WhatsAppExportImporter.IdentifyChat(file, WhatsAppExportImporter.Parse(lines, CancellationToken.None));

    [Fact]
    public void NamelessExports_AreToldApartByWhatIsInThem()
    {
        string[] sarah = { "[12/05/2024, 14:23:11] Sarah: hi", "[12/05/2024, 14:24:11] Klives: hello" };
        string[] family = { "[01/02/2020, 10:00:00] Family: Messages are encrypted", "[01/02/2020, 10:01:00] Mum: hi", "[01/02/2020, 10:02:00] Klives: hi" };
        var dm = Identify("C:/x/_chat.txt", sarah);
        var group = Identify("C:/x/_chat.txt", family);
        Assert.NotEqual(dm.ChannelId, group.ChannelId);
        Assert.Equal("wa-whatsapp-import", dm.LegacyChannel);
        Assert.Equal("Sarah, Klives", dm.Title);

        // The same chats exported again, longer, under the name a copy gets.
        Assert.Equal(dm.ChannelId, Identify("C:/x/_chat 2.txt", sarah.Reverse().Append("[13/05/2024, 09:00:00] Sarah: morning").ToArray()).ChannelId);
        Assert.Equal(group.ChannelId, Identify("C:/x/_chat (1).txt", family.Append("[01/02/2020, 10:03:00] Dad: hi").ToArray()).ChannelId);

        // A named export keeps the conversation it always had.
        Assert.Equal(("wa-sarah", "Sarah", null), Identify("C:/x/WhatsApp Chat with Sarah.txt", sarah));
    }

    [Fact]
    public void ExportTimes_AreThePhonesLocalTime()
    {
        var london = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
        var parsed = WhatsAppExportImporter.Parse(new[] { "[12/07/2024, 21:30:00] Sarah: summer", "12/01/2024, 21:30 - Sarah: winter" }, CancellationToken.None);
        Assert.Equal(new DateTime(2024, 7, 12, 20, 30, 0, DateTimeKind.Utc), WhatsAppExportImporter.ToUtc(parsed[0].LocalTime, london));
        Assert.Equal(new DateTime(2024, 1, 12, 21, 30, 0, DateTimeKind.Utc), WhatsAppExportImporter.ToUtc(parsed[1].LocalTime, london));
        Assert.Equal(DateTimeKind.Utc, WhatsAppExportImporter.ToUtc(parsed[0].LocalTime, london).Kind);
        // 01:30 does not exist on the night the clocks go forward.
        Assert.Equal(new DateTime(2024, 3, 31, 1, 30, 0, DateTimeKind.Utc), WhatsAppExportImporter.ToUtc(new DateTime(2024, 3, 31, 1, 30, 0), london));
    }
}
