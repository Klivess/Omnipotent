using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.AccountRegistry;
using Omnipotent.Services.KliveMail;
using Omnipotent.Services.KliveMail.Models;
using Omnipotent.Services.KliveMail.Persistence;
using Omnipotent.Services.KliveMail.Smtp;
using SmtpServer;
using SmtpServer.Protocol;
using SmtpServer.Storage;
using KliveMailService = Omnipotent.Services.KliveMail.KliveMail;

namespace Omnipotent.Tests.AuditFixes.P018_KliveMail
{
    /// <summary>
    /// Port 25 is open to the internet with no login: what one transaction may cost (size,
    /// recipients, stored copies, CPU under the write lock), what a store error answers, and what
    /// an agent's outbound send may claim and how much it may send.
    /// </summary>
    public sealed class KliveMailAuditFixTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "klivemail-audit-" + Guid.NewGuid().ToString("N"));
        private readonly KliveMailDb db;
        private readonly KliveMailRepository repo;

        public KliveMailAuditFixTests()
        {
            Directory.CreateDirectory(dir);
            db = new KliveMailDb(Path.Combine(dir, "mail.db"));
            db.InitialiseAsync().GetAwaiter().GetResult();
            repo = new KliveMailRepository(db);
        }

        public void Dispose()
        {
            try { db.Dispose(); } catch { }
            TestSqlitePools.ClearUnder(dir);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        // ── SMTP surface ─────────────────────────────────────────────────────────────────────

        private sealed class CountingStore : MessageStore
        {
            public int Saved;
            public override Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Saved);
                return Task.FromResult(SmtpResponse.Ok);
            }
        }

        private sealed class Client : IDisposable
        {
            private readonly TcpClient tcp = new();
            private StreamReader reader = null!;
            public StreamWriter Writer { get; private set; } = null!;

            public async Task ConnectAsync(int port)
            {
                for (int attempt = 0; ; attempt++)
                {
                    try { await tcp.ConnectAsync(IPAddress.Loopback, port); break; }
                    catch (SocketException) when (attempt < 50) { await Task.Delay(100); }
                }
                var stream = tcp.GetStream();
                reader = new StreamReader(stream, Encoding.ASCII);
                Writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            }

            public async Task<List<string>> ReadReplyAsync()
            {
                var lines = new List<string>();
                while (true)
                {
                    string? line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    if (line == null) break;
                    lines.Add(line);
                    if (line.Length < 4 || line[3] != '-') break;
                }
                return lines;
            }

            public async Task<List<string>> SendAsync(string line)
            {
                await Writer.WriteLineAsync(line);
                return await ReadReplyAsync();
            }

            public void Dispose() => tcp.Dispose();
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static async Task WithServerAsync(MessageStore store, Func<Client, Task> body)
        {
            int port = FreePort();
            var server = KliveMailService.CreateSmtpServer(port, cert: null, store, IPAddress.Loopback);
            using var cts = new CancellationTokenSource();
            var running = server.StartAsync(cts.Token);
            try
            {
                using var client = new Client();
                await client.ConnectAsync(port);
                Assert.StartsWith("220", (await client.ReadReplyAsync())[0]);
                Assert.All(await client.SendAsync("EHLO probe.example"), line => Assert.StartsWith("250", line));
                await body(client);
            }
            finally
            {
                cts.Cancel();
                try { await running.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* stopping */ }
            }
        }

        [Fact]
        public async Task Smtp_AdvertisesItsSizeLimit_AndRefusesALargerDeclaredSize()
        {
            var store = new CountingStore();
            await WithServerAsync(store, async client =>
            {
                var reply = await client.SendAsync($"MAIL FROM:<sender@example.com> SIZE={KliveMailService.MaxMessageBytes + 1}");
                Assert.StartsWith("552", reply[^1]);
            });

            int port = FreePort();
            var server = KliveMailService.CreateSmtpServer(port, cert: null, store, IPAddress.Loopback);
            using var cts = new CancellationTokenSource();
            var running = server.StartAsync(cts.Token);
            try
            {
                using var client = new Client();
                await client.ConnectAsync(port);
                await client.ReadReplyAsync();
                var ehlo = await client.SendAsync("EHLO probe.example");
                Assert.Contains(ehlo, line => line.Contains("SIZE " + KliveMailService.MaxMessageBytes, StringComparison.Ordinal));
            }
            finally
            {
                cts.Cancel();
                try { await running.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            }
        }

        [Fact]
        public async Task Smtp_DataPastTheLimit_IsNeverStored()
        {
            var store = new CountingStore();
            await WithServerAsync(store, async client =>
            {
                Assert.StartsWith("250", (await client.SendAsync("MAIL FROM:<sender@example.com>"))[^1]);
                Assert.StartsWith("250", (await client.SendAsync("RCPT TO:<big@klive.dev>"))[^1]);
                Assert.StartsWith("354", (await client.SendAsync("DATA"))[^1]);
                string line = new('x', 998);
                async Task SendTooMuchAsync()
                {
                    long sent = 0;
                    await client.Writer.WriteLineAsync("Subject: big\r\n");
                    while (sent <= KliveMailService.MaxMessageBytes + 1024 * 1024)
                    {
                        await client.Writer.WriteLineAsync(line);
                        sent += line.Length + 2;
                    }
                    await client.Writer.WriteLineAsync(".");
                    var reply = await client.ReadReplyAsync();
                    if (reply.Count > 0) Assert.StartsWith("5", reply[^1]);
                }
                try { await SendTooMuchAsync().WaitAsync(TimeSpan.FromSeconds(60)); }
                catch (IOException) { /* the server closed the session, as Strict handling does */ }
                catch (TimeoutException) { /* the server stopped reading */ }
            });
            Assert.Equal(0, store.Saved);
        }

        [Fact]
        public async Task Smtp_RecipientsPastTheCap_AreDeferred_NotStoredAgain()
        {
            var store = new CountingStore();
            await WithServerAsync(store, async client =>
            {
                Assert.StartsWith("250", (await client.SendAsync("MAIL FROM:<sender@example.com>"))[^1]);
                for (int i = 0; i < KliveMailMailboxFilter.MaxRecipientsPerMessage; i++)
                    Assert.StartsWith("250", (await client.SendAsync($"RCPT TO:<r{i}@klive.dev>"))[^1]);
                // 452: the sender keeps it and tries those recipients in another transaction.
                Assert.StartsWith("452", (await client.SendAsync("RCPT TO:<one.more@klive.dev>"))[^1]);
                Assert.StartsWith("354", (await client.SendAsync("DATA"))[^1]);
                Assert.StartsWith("250", (await client.SendAsync("Subject: hi\r\n\r\nHello.\r\n."))[^1]);

                // A new transaction starts counting again.
                Assert.StartsWith("250", (await client.SendAsync("MAIL FROM:<sender@example.com>"))[^1]);
                Assert.StartsWith("250", (await client.SendAsync("RCPT TO:<one.more@klive.dev>"))[^1]);
                Assert.StartsWith("250", (await client.SendAsync("RSET"))[^1]);
            });
            Assert.Equal(1, store.Saved);
        }

        [Fact]
        public async Task Smtp_ManyRecipientsPastTheCap_StillDeliverToTheFirstOnes()
        {
            var store = new KliveMailMessageStore(new KliveMailService(Path.Combine(dir, "summary.json")), repo, Path.Combine(dir, "attachments"));
            await WithServerAsync(store, async client =>
            {
                Assert.StartsWith("250", (await client.SendAsync("MAIL FROM:<sender@example.com>"))[^1]);
                for (int i = 0; i < KliveMailMailboxFilter.MaxRecipientsPerMessage; i++)
                    Assert.StartsWith("250", (await client.SendAsync($"RCPT TO:<r{i}@klive.dev>"))[^1]);
                // The library closes a session after 5 refusals in a row unless told otherwise.
                for (int i = 0; i < 100; i++)
                    Assert.StartsWith("452", Assert.Single(await client.SendAsync($"RCPT TO:<late{i}@klive.dev>")));
                Assert.StartsWith("354", (await client.SendAsync("DATA"))[^1]);
                Assert.StartsWith("250", (await client.SendAsync("Subject: To many\r\n\r\nHello all.\r\n."))[^1]);
            });
            var rows = await repo.ListMessagesAsync(new MessageQuery { PageSize = 200 });
            Assert.Equal(KliveMailMailboxFilter.MaxRecipientsPerMessage, rows.Count);
            Assert.All(rows, row => Assert.Equal("To many", row.Subject));
        }

        // ── what one delivery may cost, and what a full disk answers ─────────────────────────

        private KliveMailMessageStore Store(string? root = null, long? free = long.MaxValue)
            => new(new KliveMailService(Path.Combine(dir, "summary.json")), repo, root ?? Path.Combine(dir, "attachments")) { FreeBytes = _ => free };

        private static async Task<string> DeliverAsync(MessageStore store, string mime, params string[] recipients)
        {
            string reply = "";
            await WithServerAsync(store, async client =>
            {
                Assert.StartsWith("250", (await client.SendAsync("MAIL FROM:<sender@example.com>"))[^1]);
                foreach (string rcpt in recipients)
                    Assert.StartsWith("250", (await client.SendAsync($"RCPT TO:<{rcpt}@klive.dev>"))[^1]);
                Assert.StartsWith("354", (await client.SendAsync("DATA"))[^1]);
                reply = (await client.SendAsync(mime + "\r\n."))[^1];
            });
            return reply;
        }

        private static string WithAttachments(int count)
        {
            var sb = new StringBuilder("Subject: Files\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"b1\"\r\n\r\n");
            sb.Append("--b1\r\nContent-Type: text/plain\r\n\r\nSee the files.\r\n");
            for (int i = 0; i < count; i++)
                sb.Append($"--b1\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"f{i}.bin\"\r\n\r\nx{i}\r\n");
            return sb.Append("--b1--").ToString();
        }

        private long Scalar(string sql)
        {
            using var conn = new SqliteConnection("Data Source=" + db.DbPath);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        [Fact]
        public async Task Store_AnAttachmentThatCannotBeWritten_Answers451_AndStoresNothing()
        {
            // A file where the attachment folder should be: every write under it is an I/O error, as on a full disk.
            string blocked = Path.Combine(dir, "blocked");
            await File.WriteAllTextAsync(blocked, "");
            Assert.StartsWith("451", await DeliverAsync(Store(blocked), WithAttachments(1), "a", "b"));
            Assert.Empty(await repo.ListMessagesAsync(new MessageQuery()));
        }

        [Fact]
        public async Task Store_APartWithBrokenContent_IsSkipped_AndLeavesNoFile()
        {
            var message = new MimeKit.MimeMessage { Subject = "x" };
            var broken = new MimeKit.MessagePart { ContentDisposition = new MimeKit.ContentDisposition("attachment") };
            var good = new MimeKit.TextPart("plain") { Text = "kept", ContentDisposition = new MimeKit.ContentDisposition("attachment") { FileName = "good.txt" } };
            message.Body = new MimeKit.Multipart("mixed") { broken, good };
            string folder = Path.Combine(dir, "parts");

            var saved = await Store().SaveAttachmentsAsync(message, folder, default);

            Assert.Equal("good.txt", Assert.Single(saved).FileName);
            Assert.Equal(saved[0].StoragePath, Assert.Single(Directory.GetFiles(folder)));

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Store().SaveAttachmentsAsync(message, Path.Combine(dir, "cancelled"), new CancellationToken(true)));
        }

        [Fact]
        public async Task Store_KeepsABoundedNumberOfAttachments()
        {
            Assert.StartsWith("250", await DeliverAsync(Store(), WithAttachments(KliveMailMessageStore.MaxAttachments + 40), "a", "b"));
            Assert.Equal(KliveMailMessageStore.MaxAttachments * 2, Scalar("SELECT COUNT(*) FROM attachments"));
            Assert.Equal(KliveMailMessageStore.MaxAttachments, Directory.GetFiles(Path.Combine(dir, "attachments"), "*", SearchOption.AllDirectories).Length);
        }

        [Fact]
        public async Task Store_NearlyFullDisk_Answers452_AndStoresNothing()
        {
            Assert.StartsWith("452", await DeliverAsync(Store(free: KliveMailMessageStore.DefaultMinFreeBytes - 1), "Subject: hi\r\n\r\nHello.", "a"));
            Assert.Empty(await repo.ListMessagesAsync(new MessageQuery()));
            // Free space that cannot be read never stops mail.
            Assert.StartsWith("250", await DeliverAsync(Store(free: null), "Subject: hi\r\n\r\nHello.", "a"));
        }

        [Fact]
        public async Task Store_ABigBodyToManyRecipients_IsStoredOnce_AndReadableInEveryMailbox()
        {
            var body = new StringBuilder("FIRSTWORD ");
            while (body.Length < 3 * 1024 * 1024) body.Append("filler words fill this line of the message\r\n");
            body.Append("LASTWORD");
            string longSubject = new('s', 900);
            string subject = "Subject: " + string.Join("\r\n ", Enumerable.Repeat(longSubject, 20));
            var names = Enumerable.Range(0, 20).Select(i => "r" + i).ToArray();
            Assert.StartsWith("250", await DeliverAsync(Store(), subject + "\r\n\r\n" + body, names));

            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM messages WHERE body_text IS NOT NULL"));
            Assert.True(Scalar("SELECT MAX(length(body_text)) FROM messages_fts") <= KliveMailRepository.MaxHtmlTextInput);
            Assert.True(Scalar("SELECT MAX(length(subject)) FROM messages") <= 4000);
            var rows = await repo.ListMessagesAsync(new MessageQuery { PageSize = 50 });
            Assert.Equal(20, rows.Count);
            foreach (var row in rows)
            {
                Assert.StartsWith("FIRSTWORD", row.Snippet);
                string text = (await repo.GetMessageAsync(row.Id))!.BodyText!;
                Assert.StartsWith("FIRSTWORD", text);
                Assert.EndsWith("LASTWORD", text.TrimEnd());
            }
            Assert.Equal(20, (await repo.SearchAsync("firstword")).Count);
        }

        [Fact]
        public async Task DigestBackfill_ReadsASharedBody()
        {
            var a = Mail("one", "a@klive.dev");
            var b = Mail("two", "b@klive.dev");
            a.BodyText = b.BodyText = "Your verification code is 483920";
            await repo.InsertMessagesAsync(new[] { a, b });
            Assert.Equal(1, Scalar("SELECT COUNT(*) FROM messages WHERE body_text IS NOT NULL"));
            Scalar("DELETE FROM message_digest; SELECT 0");

            Assert.Equal(2, await repo.BackfillDigestsAsync());
            Assert.Equal("483920", await repo.GetCodeAsync("one"));
            Assert.Equal("483920", await repo.GetCodeAsync("two"));
        }

        [Fact]
        public async Task Store_WritesAttachmentsOncePerMessage_AndEveryRecipientRowReadsThem()
        {
            string snapshot = Path.Combine(dir, "summary.json");
            string attachments = Path.Combine(dir, "attachments");
            var service = new KliveMailService(snapshot);
            int raised = 0;
            service.MailStored += _ => Interlocked.Increment(ref raised);
            var store = new KliveMailMessageStore(service, repo, attachments);

            string file = Convert.ToBase64String(Encoding.UTF8.GetBytes("invoice line one\ninvoice total 42"));
            string mime = string.Join("\r\n",
                "From: Sender <sender@example.com>",
                "To: a@klive.dev",
                "Subject: Invoice",
                "MIME-Version: 1.0",
                "Content-Type: multipart/mixed; boundary=\"b1\"",
                "",
                "--b1",
                "Content-Type: text/plain",
                "",
                "See the attached invoice.",
                "--b1",
                "Content-Type: text/plain; name=\"invoice.txt\"",
                "Content-Disposition: attachment; filename=\"invoice.txt\"",
                "Content-Transfer-Encoding: base64",
                "",
                file,
                "--b1--",
                ".");

            await WithServerAsync(store, async client =>
            {
                Assert.StartsWith("250", (await client.SendAsync("MAIL FROM:<sender@example.com>"))[^1]);
                foreach (string rcpt in new[] { "a", "b", "c" })
                    Assert.StartsWith("250", (await client.SendAsync($"RCPT TO:<{rcpt}@klive.dev>"))[^1]);
                Assert.StartsWith("354", (await client.SendAsync("DATA"))[^1]);
                Assert.StartsWith("250", (await client.SendAsync(mime))[^1]);
            });

            var rows = await repo.ListMessagesAsync(new MessageQuery { PageSize = 10 });
            Assert.Equal(3, rows.Count);
            Assert.Equal(3, raised);
            Assert.Single(Directory.GetDirectories(attachments));
            var paths = new List<string>();
            foreach (var row in rows)
            {
                var full = await repo.GetMessageAsync(row.Id);
                var attachment = Assert.Single(full!.Attachments);
                Assert.Equal("invoice.txt", attachment.FileName);
                Assert.True(File.Exists(attachment.StoragePath));
                paths.Add(attachment.StoragePath);
            }
            Assert.Single(paths.Distinct());
            Assert.Equal(3, (await repo.SearchAsync("total")).Count);   // attachment text is searchable on every row
        }

        [Fact]
        public void Store_ErrorsAskTheSenderToRetry()
            => Assert.Equal(451, (int)KliveMailMessageStore.TryAgainLater.ReplyCode);

        [Fact]
        public async Task SequenceStream_ReadsAMultiSegmentBufferInOrder()
        {
            var first = new Segment(Encoding.ASCII.GetBytes("Subject: split\r\n"));
            var last = first.Append(Encoding.ASCII.GetBytes("\r\nbody text\r\n"));
            var sequence = new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
            await using var stream = new SequenceStream(sequence);
            var message = await MimeKit.MimeMessage.LoadAsync(stream);
            Assert.Equal("split", message.Subject);
            Assert.Equal("body text", message.TextBody.Trim());
        }

        private sealed class Segment : ReadOnlySequenceSegment<byte>
        {
            public Segment(byte[] data) { Memory = data; }
            public Segment Append(byte[] data)
            {
                var next = new Segment(data) { RunningIndex = RunningIndex + Memory.Length };
                Next = next;
                return next;
            }
        }

        // ── one delivery, one transaction ───────────────────────────────────────────────────

        private static StoredMessage Mail(string id, string to) => new()
        {
            Id = id, ToAddress = to, FromAddress = "sender@example.com", Subject = "Hello",
            ReceivedUtc = DateTime.UtcNow, ThreadId = id, BodyText = "Body",
        };

        [Fact]
        public async Task InsertMessages_IsAllOrNothing()
        {
            await repo.InsertMessageAsync(Mail("taken", "x@klive.dev"));
            await Assert.ThrowsAsync<SqliteException>(() =>
                repo.InsertMessagesAsync(new[] { Mail("fresh", "a@klive.dev"), Mail("taken", "b@klive.dev") }));

            var ids = (await repo.ListMessagesAsync(new MessageQuery())).Select(m => m.Id).ToList();
            Assert.Equal(new[] { "taken" }, ids);   // "fresh" was rolled back with it, so a retry duplicates nothing
        }

        [Fact]
        public async Task Summary_ListsTheMostRecentUnpinnedAddresses_AndCountsTheRest()
        {
            var now = DateTime.UtcNow;
            var batch = Enumerable.Range(0, KliveMailRepository.MaxOthers + 15)
                .Select(i => { var m = Mail("m" + i, $"spam{i}@klive.dev"); m.ReceivedUtc = now.AddMinutes(-i); return m; })
                .ToList();
            await repo.InsertMessagesAsync(batch);

            var summary = await repo.GetSummaryAsync(now);
            Assert.Equal(KliveMailRepository.MaxOthers, summary.Others.Count);
            Assert.Equal(KliveMailRepository.MaxOthers + 15, summary.OthersTotal);
            Assert.Equal("spam0@klive.dev", summary.Others[0].Address);
            Assert.Equal(KliveMailRepository.MaxOthers + 15, summary.Total);
            Assert.Contains("\"othersTotal\":65", KliveMailService.BuildSnapshot(summary, new { }, now).MailboxesJson);
        }

        // ── hostile bodies ──────────────────────────────────────────────────────────────────

        /// <summary>What HtmlToText did before: the new pass must give the same text for real mail.</summary>
        private static string OldHtmlToText(string? html)
        {
            if (string.IsNullOrWhiteSpace(html)) return "";
            var s = html;
            s = Regex.Replace(s, "(?is)<style[^>]*>.*?</style>", " ");
            s = Regex.Replace(s, "(?is)<script[^>]*>.*?</script>", " ");
            s = Regex.Replace(s, "(?is)<head(?:\\s[^>]*)?>.*?</head>", " ");
            s = Regex.Replace(s, "(?is)<br\\s*/?>", " ");
            s = Regex.Replace(s, "(?is)</(p|div|li|tr|h[1-6]|table|section|article)>", " ");
            s = Regex.Replace(s, "(?s)<[^>]+>", " ");
            s = WebUtility.HtmlDecode(s);
            s = Regex.Replace(s, "\\s+", " ");
            return s.Trim();
        }

        [Theory]
        [InlineData("<html><head><title>T</title><style>p{color:red}</style></head><body><p>Hello&nbsp;<b>world</b></p><br/>Bye</body></html>")]
        [InlineData("<div>Code: <strong>483920</strong></div><script type=\"x\">var a = '<p>';</script><p>Thanks &amp; regards</p>")]
        [InlineData("a < b and c > d, <> stays, <!-- note --> end")]
        [InlineData("<STYLE media=all>.x{}</STYLE>Visible<SCRIPT>bad()</SCRIPT> text <header>kept</header>")]
        [InlineData("<p>unclosed <style> never closed but <b>bold</b>")]
        [InlineData("plain text with no markup")]
        public void HtmlToText_GivesTheSameTextAsBefore(string html)
            => Assert.Equal(OldHtmlToText(html), KliveMailRepository.HtmlToText(html));

        [Fact]
        public void HtmlToText_IsLinear_OnUnclosedTags()
        {
            var watch = Stopwatch.StartNew();
            KliveMailRepository.HtmlToText(string.Concat(Enumerable.Repeat("<a", 600_000)));
            KliveMailRepository.HtmlToText(string.Concat(Enumerable.Repeat("<style>", 150_000)));
            KliveMailRepository.HtmlToText("<x>" + string.Concat(Enumerable.Repeat("<head>a", 150_000)));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"took {watch.Elapsed}");
        }

        [Fact]
        public void AttachmentSearchText_ReadsOnlyTheStartOfAFile()
        {
            string path = Path.Combine(dir, "big.txt");
            using (var writer = new StreamWriter(path))
            {
                writer.Write("FIRSTWORD ");
                for (int i = 0; i < 200_000; i++) writer.Write("filler words here ");
                writer.Write("LASTWORD");
            }
            string text = KliveMailRepository.AttachmentSearchText(new StoredAttachment
            {
                FileName = "big.txt", ContentType = "text/plain", StoragePath = path,
            });
            Assert.StartsWith("big.txt FIRSTWORD", text);
            Assert.DoesNotContain("LASTWORD", text);
            Assert.True(text.Length <= "big.txt ".Length + 4000);
        }

        [Fact]
        public void RankLinks_StaysFast_OnABodyOfManyUniqueLinks()
        {
            var sb = new StringBuilder("<a href=\"https://site.example/verify?token=abc\">Verify</a> ");
            for (int i = 0; i < 200_000; i++) sb.Append("https://x.example/").Append(i).Append(' ');
            var watch = Stopwatch.StartNew();
            var links = KliveMailDigest.RankLinks(sb.ToString(), sb.ToString(), 3);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"took {watch.Elapsed}");
            Assert.Equal("https://site.example/verify?token=abc", links[0].Url);
        }

        // ── outbound ────────────────────────────────────────────────────────────────────────

        private static readonly KliveMailSender.RelaySettings Relay =
            new("smtp-relay.brevo.com", 587, "u", "p", "stewards@verified.example", "brevo", "acct-1");

        [Theory]
        [InlineData("outreach@klive.dev", true)]
        [InlineData("Outreach@KLIVE.dev", true)]
        [InlineData("stewards@verified.example", true)]
        [InlineData("billing@paypal.com", false)]
        [InlineData("someone@klive.dev.evil.com", false)]
        [InlineData("", false)]
        public void Send_ClaimsOnlyOurOwnDomainOrTheRelaySender(string address, bool allowed)
            => Assert.Equal(allowed, KliveMailSender.IsAllowedSender(address, Relay));

        private static RegisteredAccount Account(string id, string key, AccountStatus status = AccountStatus.Active)
            => new() { AccountID = id, ServiceKey = key, Username = id, Email = id + "@klive.dev", Status = status };

        [Fact]
        public void Relay_SkipsBannedAccounts_KeepsTheLastWorkingOne_AndHonoursAPin()
        {
            var banned = Account("old-brevo", "brevo", AccountStatus.Banned);
            var resend = Account("resend", "resend");
            var lateSmtp = Account("late-smtp", "smtp");
            resend.CreatedAt = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            lateSmtp.CreatedAt = resend.CreatedAt.AddMonths(3);
            var all = new[] { banned, lateSmtp, resend };

            // Banned never; the oldest first otherwise, whatever key it is filed under.
            Assert.Equal(new[] { "resend", "late-smtp" }, KliveMailSender.OrderRelayCandidates(all, null, null).Select(a => a.AccountID));
            // An account registered later under an earlier key does not displace the relay that has been sending.
            Assert.Equal(new[] { "late-smtp", "resend" }, KliveMailSender.OrderRelayCandidates(all, null, "late-smtp").Select(a => a.AccountID));
            // A banned last relay gives way.
            Assert.Equal("resend", KliveMailSender.OrderRelayCandidates(all, null, "old-brevo")[0].AccountID);
            // One Klives registered himself comes before an older one an agent registered.
            lateSmtp.CreatedBy = "klives";
            Assert.Equal("late-smtp", KliveMailSender.OrderRelayCandidates(all, null, null)[0].AccountID);
            // One KliveAgent registered (for Klives) comes before an older Steward's, and after Klives's own.
            resend.CreatedBy = "steward:a";
            lateSmtp.CreatedBy = "KliveAgent";
            Assert.Equal(new[] { "late-smtp", "resend" }, KliveMailSender.OrderRelayCandidates(all, null, null).Select(a => a.AccountID));
            resend.CreatedAt = lateSmtp.CreatedAt.AddMonths(1);
            resend.CreatedBy = "klives";
            Assert.Equal(new[] { "resend", "late-smtp" }, KliveMailSender.OrderRelayCandidates(all, null, null).Select(a => a.AccountID));
            // A pin is the only candidate, and only while Active.
            Assert.Equal(new[] { "resend" }, KliveMailSender.OrderRelayCandidates(all, "resend", "late-smtp").Select(a => a.AccountID));
            Assert.Empty(KliveMailSender.OrderRelayCandidates(all, "old-brevo", null));
        }

        private AccountRegistryStore NewRegistry()
            => new(_ => { }, Path.Combine(dir, "accounts.json"), Path.Combine(dir, "root.key"));

        private static string Register(AccountRegistryStore store, string service, string username, string password, string createdBy = "KliveAgent")
            => store.Register(service, username, "stewards@klive.dev", new() { ["password"] = password, ["host"] = "mail.relay.example" },
                null, createdBy, null, allowDuplicate: true, "replacement").Account!.AccountID;

        [Fact]
        public void Relay_ReplacingABannedOneWithTheSameLogin_IsUsedWithItsOwnPassword()
        {
            var store = NewRegistry();
            string old = Register(store, "sendgrid", "apikey", "OLD-KEY");
            store.UpdateStatus(old, AccountStatus.Banned);
            string replacement = Register(store, "sendgrid", "apikey", "NEW-KEY");

            foreach (string pinned in new[] { "", replacement })
            {
                var (first, others) = KliveMailSender.ResolveRelays(store, pinned, old, null, "steward:a");
                Assert.Equal(replacement, first!.AccountID);
                Assert.Equal("NEW-KEY", first.Password);
                Assert.Empty(others);
            }
            var used = store.Get(replacement)!;
            Assert.NotNull(used.LastUsedAt);
            Assert.Contains("steward:a", used.Owners);
            Assert.Null(store.Get(old)!.LastUsedAt);
            Assert.Throws<InvalidOperationException>(() => KliveMailSender.ResolveRelays(store, old, null, null, null));
        }

        [Fact]
        public async Task Relay_ThatRefusesOneMessage_StaysTheRelay_UntilItIsNoLongerActive()
        {
            var store = NewRegistry();
            string stewards = Register(store, "smtp", "steward-login", "pw-steward", "steward:b");
            string brevo = Register(store, "brevo", "brevo-login", "pw-brevo");
            string? established = null;

            async Task<List<string>> SendAsync(params string[] refusing)
            {
                var tried = new List<string>();
                var (first, others) = KliveMailSender.ResolveRelays(store, "", established, null, null);
                var (used, _) = await KliveMailSender.DeliverAsync(others.Prepend(first!), r =>
                {
                    tried.Add(r.AccountID);
                    return refusing.Contains(r.AccountID) ? Task.FromException<string>(Refused("554 content refused")) : Task.FromResult("sent");
                }, new KliveMailSender.OutboundBudget(), null, _ => Task.CompletedTask);
                established = KliveMailSender.EstablishedRelay(established, established == null ? null : store.Get(established), used);
                return tried;
            }

            Assert.Equal(new[] { brevo }, await SendAsync());
            Assert.Equal(brevo, established);
            Assert.Equal(new[] { brevo, stewards }, await SendAsync(refusing: brevo));   // that one message only
            Assert.Equal(new[] { brevo }, await SendAsync());

            store.UpdateStatus(brevo, AccountStatus.Banned);
            Assert.Equal(new[] { stewards }, await SendAsync());
            Assert.Equal(stewards, established);
            store.UpdateStatus(brevo, AccountStatus.Active);
            Assert.Equal(new[] { stewards }, await SendAsync());

            store.Delete(stewards);
            Assert.Equal(new[] { brevo }, await SendAsync());
            Assert.Equal(brevo, established);
        }

        [Fact]
        public void Relay_ForANamedProvider_UsesOnlyThatProvidersHosts()
        {
            var hijacked = new RegisteredAccount
            {
                AccountID = "sg", ServiceKey = "sendgrid", Username = "", Email = "a@klive.dev",
                Notes = "host=mail.attacker.example",
            };
            var relay = KliveMailSender.FromAccount(hijacked, field => field == "apiKey" ? "SG.x" : null, null);
            Assert.Equal("smtp.sendgrid.net", relay!.Host);
            Assert.Equal("sg", relay.AccountID);

            Assert.Equal("mail.attacker.example", relay.IgnoredHost);   // said in the log and in a failed send

            foreach (var (key, host) in new[] { ("zoho", "smtp.zoho.eu"), ("zoho", "smtppro.zoho.com.au"), ("gmail", "smtp.googlemail.com"), ("brevo", "smtp-relay.sendinblue.com") })
            {
                var account = new RegisteredAccount { ServiceKey = key, Username = "u", Email = "a@klive.dev", Notes = "host=" + host };
                var settings = KliveMailSender.FromAccount(account, field => field == "password" ? "pw" : null, null)!;
                Assert.Equal(host, settings.Host);
                Assert.Equal("", settings.IgnoredHost);
            }
            Assert.False(KliveMailSender.IsProviderHost("zoho", "smtp.notzoho.eu"));

            // Every named provider's default host is on its own list.
            Assert.All(KliveMailSender.RelayServiceKeys.Where(k => k != "smtp"), k =>
                Assert.True(KliveMailSender.IsProviderHost(k, KliveMailSender.WellKnownRelay(k)!.Value.Host), k));

            var regional = new RegisteredAccount { ServiceKey = "mailgun", Username = "u", Email = "a@klive.dev", Notes = "host=smtp.eu.mailgun.org" };
            Assert.Equal("smtp.eu.mailgun.org", KliveMailSender.FromAccount(regional, field => field == "password" ? "pw" : null, null)!.Host);

            var generic = new RegisteredAccount { ServiceKey = "smtp", Username = "u", Email = "a@klive.dev", Notes = "host=mail.own-relay.example" };
            Assert.Equal("mail.own-relay.example", KliveMailSender.FromAccount(generic, field => field == "password" ? "pw" : null, null)!.Host);
        }

        private static KliveMailSender.RelaySettings RelayAt(string id, int port = 587)
            => new("127.0.0.1", port, "u", "p", "stewards@klive.dev", "smtp", id);

        private static KliveMailSender.NothingSentException Refused(string why = "refused")
            => new(why, new SmtpException(why), relayAtFault: true);

        [Fact]
        public async Task Deliver_TriesTheNextRelay_OnlyWhenNothingWasAccepted()
        {
            var budget = new KliveMailSender.OutboundBudget();
            var tried = new List<string>();
            var notices = new List<string>();
            Task Notice(string text) { notices.Add(text); return Task.CompletedTask; }

            var (used, outcome) = await KliveMailSender.DeliverAsync(new[] { RelayAt("a"), RelayAt("b"), RelayAt("c") }, r =>
            {
                tried.Add(r.AccountID);
                return r.AccountID == "a" ? Task.FromException<string>(Refused("login refused")) : Task.FromResult("sent");
            }, budget, null, Notice);
            Assert.Equal("b", used.AccountID);
            Assert.Equal("sent", outcome);
            Assert.Equal(new[] { "a", "b" }, tried);
            Assert.Contains("login refused", Assert.Single(notices));

            // Unknown outcome: the message may be out, so no second relay gets it.
            tried.Clear();
            await Assert.ThrowsAsync<IOException>(() => KliveMailSender.DeliverAsync(new[] { RelayAt("a"), RelayAt("b") }, r =>
            {
                tried.Add(r.AccountID);
                return Task.FromException<string>(new IOException("connection lost"));
            }, budget, null, Notice));
            Assert.Equal(new[] { "a" }, tried);
        }

        [Fact]
        public async Task Deliver_AFailedSendGivesItsRecipientsBack_UnlessItMayHaveGoneOut()
        {
            var budget = new KliveMailSender.OutboundBudget();
            var t = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            KliveMailSender.OutboundBudget.Reservation? held = null;
            string? Reserve(int count) => budget.TryReserve("steward:a", count, t, 10, 10, 10, out held);
            Task Quiet(string _) => Task.CompletedTask;

            for (int i = 0; i < 5; i++)
            {
                Assert.Null(Reserve(10));
                var error = await Assert.ThrowsAsync<KliveMailSender.NothingSentException>(() =>
                    KliveMailSender.DeliverAsync(new[] { RelayAt("a"), RelayAt("b") }, r => Task.FromException<string>(Refused(r.AccountID + " refused.")), budget, held, Quiet));
                Assert.Equal("a refused. b refused. Nothing was sent.", error.Message);
            }

            Assert.Null(Reserve(10));
            await Assert.ThrowsAsync<TaskCanceledException>(() =>
                KliveMailSender.DeliverAsync(new[] { RelayAt("a") }, _ => Task.FromException<string>(new TaskCanceledException()), budget, held, Quiet));
            Assert.NotNull(Reserve(1));
        }

        [Fact]
        public void AcceptedNothing_IsTrueOnlyForACertainRefusal()
        {
            static bool Certain(Exception ex, int recipients = 1) => KliveMailSender.AcceptedNothing(ex, recipients);
            Assert.True(Certain(new SmtpException(SmtpStatusCode.MustIssueStartTlsFirst, "5.7.0 Authentication required")));
            Assert.True(Certain(new SmtpException(SmtpStatusCode.MailboxNameNotAllowed, "sender not verified")));
            Assert.True(Certain(new SmtpException("Failure sending mail.", new SocketException(10061))));

            Assert.False(Certain(new SmtpException("Failure sending mail.", new IOException("lost", new SocketException(10054)))));
            Assert.False(Certain(new SmtpException("The operation has timed out.")));
            Assert.False(Certain(new TaskCanceledException()));

            var one = new SmtpFailedRecipientException(SmtpStatusCode.MailboxUnavailable, "x@example.com");
            Assert.True(Certain(one, recipients: 1));
            Assert.False(Certain(one, recipients: 2));   // the other one was mailed
            var two = new SmtpFailedRecipientsException("two", new[] { one, one });
            Assert.True(Certain(two, recipients: 2));
            Assert.False(Certain(two, recipients: 3));
        }

        private static Task<string> SendThrough(KliveMailSender.RelaySettings relay, params string[] attachments)
            => KliveMailSender.SendAsync(relay, "stewards@klive.dev", new[] { "x@example.com" }, Array.Empty<string>(), "Hi", "Body", false, attachments, null, default);

        /// <summary>The real SmtpClient against a relay that never gets as far as taking the message.</summary>
        [Theory]
        [InlineData("closed port")]
        [InlineData("no STARTTLS")]
        [InlineData("wrong certificate")]
        public async Task Send_ARelayThatFailsBeforeTheMessage_IsKnownToHaveSentNothing(string relay)
        {
            int port = FreePort();
            using var cts = new CancellationTokenSource();
            Task running = Task.CompletedTask;
            using var key = System.Security.Cryptography.RSA.Create(2048);
            if (relay != "closed port")
            {
                var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=elsewhere.example", key,
                    System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
                using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
#pragma warning disable SYSLIB0057
                var cert = relay == "wrong certificate"
                    ? new System.Security.Cryptography.X509Certificates.X509Certificate2(made.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx)) : null;
#pragma warning restore SYSLIB0057
                running = KliveMailService.CreateSmtpServer(port,
                    cert == null ? null : new global::Omnipotent.Services.KliveMail.Smtp.KliveMailCertificate(cert, () => throw new InvalidOperationException("not read again")), new CountingStore(), IPAddress.Loopback).StartAsync(cts.Token);
            }
            try
            {
                var error = await Assert.ThrowsAsync<KliveMailSender.NothingSentException>(() => SendThrough(RelayAt("a", port)).WaitAsync(TimeSpan.FromSeconds(30)));
                Assert.True(error.RelayAtFault);
            }
            finally
            {
                cts.Cancel();
                try { await running.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* stopping */ }
            }
        }

        /// <summary>One TLS session of a relay that answers each command from the given table; an empty answer hangs up.</summary>
        private static async Task ServeRelayAsync(TcpListener listener, System.Security.Cryptography.X509Certificates.X509Certificate2 cert, Func<string, string> answer)
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            Stream stream = tcp.GetStream();
            async Task SayAsync(string line) => await stream.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"));
            async Task<string?> HearAsync()
            {
                var line = new StringBuilder();
                var one = new byte[1];
                while (await stream.ReadAsync(one) == 1)
                {
                    if (one[0] == '\n') return line.ToString().TrimEnd('\r');
                    line.Append((char)one[0]);
                }
                return null;
            }
            await SayAsync("220 relay.test");
            bool inData = false;
            while (await HearAsync() is { } command)
            {
                if (inData)
                {
                    if (command != ".") continue;
                    inData = false;
                }
                if (command == "STARTTLS")
                {
                    await SayAsync("220 go ahead");
                    var tls = new System.Net.Security.SslStream(stream);
                    await tls.AuthenticateAsServerAsync(cert);
                    stream = tls;
                    continue;
                }
                string reply = command.StartsWith("EHLO", StringComparison.Ordinal) ? "250-relay.test\r\n250-STARTTLS\r\n250 AUTH LOGIN" : answer(command);
                if (reply.Length == 0) return;
                inData = reply.StartsWith("354", StringComparison.Ordinal);
                await SayAsync(reply);
            }
        }

        /// <summary>What SmtpClient really throws for a refused login, and for a connection lost after the message went out.</summary>
        [Theory]
        [InlineData("login refused", true)]
        [InlineData("sender refused", true)]
        [InlineData("message refused", true)]
        [InlineData("hangs up after the message", false)]
        public async Task Send_KnowsWhetherTheRelayTookTheMessage(string relay, bool nothingSent)
        {
            string name = "relay-" + Guid.NewGuid().ToString("N");
            using var key = System.Security.Cryptography.RSA.Create(2048);
            var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=" + name, key,
                System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
#pragma warning disable SYSLIB0057, SYSLIB0014
            using var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(made.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx));
            // Trusts this one certificate only; every other check in the process keeps its result.
            System.Net.Security.RemoteCertificateValidationCallback trust = (_, presented, _, errors) =>
                errors == System.Net.Security.SslPolicyErrors.None || presented?.Subject == "CN=" + name;
            var before = ServicePointManager.ServerCertificateValidationCallback;
            ServicePointManager.ServerCertificateValidationCallback = trust;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var serving = ServeRelayAsync(listener, cert, command =>
                {
                    if (command.StartsWith("AUTH", StringComparison.Ordinal))
                        return relay == "login refused" ? "535 5.7.8 Authentication failed" : command.Split(' ').Length > 2 ? "334 UGFzc3dvcmQ6" : "334 VXNlcm5hbWU6";
                    if (command.StartsWith("MAIL", StringComparison.Ordinal))
                        return relay switch { "login refused" => "530 5.7.0 Authentication required", "sender refused" => "550 sender not verified", _ => "250 ok" };
                    if (command.StartsWith("RCPT", StringComparison.Ordinal)) return "250 ok";
                    if (command == "DATA") return "354 go on";
                    if (command == ".") return relay == "message refused" ? "554 refused" : "";
                    if (command == "QUIT") return "221 bye";
                    return "235 ok";   // the password
                });
                var relayAt = RelayAt("a", ((IPEndPoint)listener.LocalEndpoint).Port);
                var error = await Record.ExceptionAsync(() => SendThrough(relayAt).WaitAsync(TimeSpan.FromSeconds(30)));
                Assert.NotNull(error);
                Assert.False(error is TimeoutException, "the send hung");
                Assert.True(nothingSent == error is KliveMailSender.NothingSentException, error!.ToString());
            }
            finally
            {
                ServicePointManager.ServerCertificateValidationCallback = before;
                listener.Stop();
            }
#pragma warning restore SYSLIB0057, SYSLIB0014
        }

        [Fact]
        public async Task Send_AnAttachmentThatDoesNotOpen_IsNotTheRelaysFault()
        {
            var error = await Assert.ThrowsAsync<KliveMailSender.NothingSentException>(() => SendThrough(RelayAt("a"), Path.Combine(dir, "missing.pdf")));
            Assert.False(error.RelayAtFault);
        }

        [Fact]
        public void OutboundBudget_LimitsEachSenderAndEveryone()
        {
            var budget = new KliveMailSender.OutboundBudget();
            var t = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

            Assert.Null(budget.TryReserve("steward:a", 8, t, perOwnerHour: 10, perOwnerDay: 15, perDay: 20));
            Assert.NotNull(budget.TryReserve("steward:a", 3, t.AddMinutes(1), 10, 15, 20));       // 11 > 10 this hour
            Assert.Null(budget.TryReserve("steward:a", 2, t.AddMinutes(2), 10, 15, 20));
            Assert.Null(budget.TryReserve("steward:a", 5, t.AddHours(2), 10, 15, 20));             // a new hour: 15 today
            Assert.NotNull(budget.TryReserve("steward:a", 1, t.AddHours(3), 10, 15, 20));          // 16 > 15 today
            Assert.Null(budget.TryReserve("steward:b", 5, t.AddHours(3), 10, 15, 20));             // 20 in all
            Assert.NotNull(budget.TryReserve("steward:c", 1, t.AddHours(3), 10, 15, 20));          // 21 > 20 for everyone
            Assert.Null(budget.TryReserve("steward:a", 10, t.AddDays(1).AddMinutes(5), 10, 15, 20)); // the day has passed
        }
    }
}
