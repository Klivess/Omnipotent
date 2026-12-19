using System.Buffers;
using System.Diagnostics;
using System.Net;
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
            SqliteConnection.ClearAllPools();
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
            var all = new[] { banned, resend, lateSmtp };

            // Banned never; provider order otherwise.
            Assert.Equal(new[] { "late-smtp", "resend" }, KliveMailSender.OrderRelayCandidates(all, null, null).Select(a => a.AccountID));
            // An account registered later under an earlier key does not displace the relay that has been sending.
            Assert.Equal(new[] { "resend", "late-smtp" }, KliveMailSender.OrderRelayCandidates(all, null, "resend").Select(a => a.AccountID));
            // A banned last relay gives way.
            Assert.Equal("late-smtp", KliveMailSender.OrderRelayCandidates(all, null, "old-brevo")[0].AccountID);
            // A pin is the only candidate, and only while Active.
            Assert.Equal(new[] { "resend" }, KliveMailSender.OrderRelayCandidates(all, "resend", "late-smtp").Select(a => a.AccountID));
            Assert.Empty(KliveMailSender.OrderRelayCandidates(all, "old-brevo", null));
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

            var regional = new RegisteredAccount { ServiceKey = "mailgun", Username = "u", Email = "a@klive.dev", Notes = "host=smtp.eu.mailgun.org" };
            Assert.Equal("smtp.eu.mailgun.org", KliveMailSender.FromAccount(regional, field => field == "password" ? "pw" : null, null)!.Host);

            var generic = new RegisteredAccount { ServiceKey = "smtp", Username = "u", Email = "a@klive.dev", Notes = "host=mail.own-relay.example" };
            Assert.Equal("mail.own-relay.example", KliveMailSender.FromAccount(generic, field => field == "password" ? "pw" : null, null)!.Host);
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
