using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MimeKit;
using MimeKit.Cryptography;
using Newtonsoft.Json;
using Omnipotent.Services.AccountRegistry;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveMail;
using Omnipotent.Services.KliveMail.Models;
using Omnipotent.Services.KliveMail.Persistence;
using Omnipotent.Services.KliveMail.Smtp;
using KliveMailService = Omnipotent.Services.KliveMail.KliveMail;
using RegistryService = Omnipotent.Services.AccountRegistry.AccountRegistry;

namespace Omnipotent.Tests.AuditFixes.R09_Mail
{
    /// <summary>I0085 and I0512: SPF and DKIM decide what a From address is worth, and the tools that wait
    /// for a mail put confirmed mail first without ever keeping the rest from the agent.</summary>
    [Collection("DemiurgeSerial")]
    public sealed class MailSenderCheckTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "klivemail-sender-" + Guid.NewGuid().ToString("N"));
        private readonly KliveMailDb db;
        private readonly KliveMailRepository repo;

        public MailSenderCheckTests()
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

        private sealed class FakeDns : IMailDns
        {
            public readonly Dictionary<string, string[]> Txt = new(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string[]> Hosts = new(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, string[]> Mx = new(StringComparer.OrdinalIgnoreCase);
            public bool Down;
            public bool Hangs;
            public int Lookups;

            private async Task<string[]> FindAsync(Dictionary<string, string[]> records, string name, CancellationToken ct)
            {
                Interlocked.Increment(ref Lookups);
                if (Hangs) await Task.Delay(Timeout.Infinite, ct);
                if (Down) throw new MailDnsException("no DNS server answered");
                return records.GetValueOrDefault(name) ?? Array.Empty<string>();
            }

            public async Task<IReadOnlyList<string>> TxtAsync(string name, CancellationToken ct) => await FindAsync(Txt, name, ct);
            public async Task<IReadOnlyList<string>> MxAsync(string name, CancellationToken ct) => await FindAsync(Mx, name, ct);
            public async Task<IReadOnlyList<IPAddress>> AddressesAsync(string name, bool ipv6, CancellationToken ct)
                => (await FindAsync(Hosts, name, ct)).Select(IPAddress.Parse)
                    .Where(a => a.AddressFamily == (ipv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork)).ToList();
        }

        // ── SPF ──────────────────────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("v=spf1 ip4:203.0.113.0/24 -all", "203.0.113.9", "Pass")]
        [InlineData("v=spf1 ip4:203.0.113.0/24 -all", "203.0.114.9", "Fail")]
        [InlineData("v=spf1 ip4:203.0.113.0/24 ~all", "::ffff:203.0.113.9", "Pass")]
        [InlineData("v=spf1 ip6:2001:db8::/32 -all", "2001:db8:1::5", "Pass")]
        [InlineData("v=spf1 a mx -all", "198.51.100.1", "Pass")]
        [InlineData("v=spf1 mx -all", "198.51.100.2", "Pass")]
        [InlineData("v=spf1 mx/24 -all", "198.51.100.77", "Pass")]
        [InlineData("v=spf1 include:_spf.relay.test ~all", "192.0.2.50", "Pass")]
        [InlineData("v=spf1 include:_spf.relay.test ~all", "192.0.3.50", "Fail")]
        [InlineData("v=spf1 redirect=_spf.relay.test", "192.0.2.50", "Pass")]
        [InlineData("v=spf1 exists:%{ir}.%{v}._spf.%{d2} -all", "203.0.113.9", "Pass")]
        [InlineData("v=spf1 -ip4:203.0.113.9 +all", "203.0.113.9", "Fail")]
        [InlineData("v=spf1 ptr -all", "203.0.113.9", "Unknown")]
        [InlineData("v=spf1 include:missing.test -all", "203.0.113.9", "Unknown")]
        [InlineData("v=spf1 include:site.test -all", "203.0.113.9", "Unknown")]
        [InlineData("some other record", "203.0.113.9", "None")]
        public async Task Spf_FollowsTheRecord(string record, string client, string expected)
        {
            var dns = new FakeDns();
            dns.Txt["site.test"] = new[] { "unrelated", record };
            dns.Txt["_spf.relay.test"] = new[] { "v=spf1 ip4:192.0.2.0/24 -all" };
            dns.Hosts["site.test"] = new[] { "198.51.100.1" };
            dns.Hosts["mx.site.test"] = new[] { "198.51.100.2" };
            dns.Hosts["9.113.0.203.in-addr._spf.site.test"] = new[] { "127.0.0.2" };
            dns.Mx["site.test"] = new[] { "mx.site.test" };

            var result = await KliveMailSpf.CheckAsync(dns, IPAddress.Parse(client), "a@site.test", "site.test", default);

            Assert.Equal(expected, result.ToString());
            Assert.True(dns.Lookups <= 15, dns.Lookups + " lookups");
        }

        // ── the verdict ──────────────────────────────────────────────────────────────────────

        private static readonly RSA Key = RSA.Create(2048);

        private static string KeyRecord() => "v=DKIM1; k=rsa; p=" + Convert.ToBase64String(Key.ExportSubjectPublicKeyInfo());

        private static string Mime(string from, string? signedBy, string subject = "Your code is 482913")
        {
            var message = new MimeMessage();
            message.From.Add(MailboxAddress.Parse(from));
            message.To.Add(MailboxAddress.Parse("signup@klive.dev"));
            message.Subject = subject;
            message.Body = new TextPart("plain") { Text = "Your verification code is 482913\r\n.dots stay\r\n" };
            message.Prepare(EncodingConstraint.SevenBit);
            if (signedBy != null)
                new DkimSigner(new MemoryStream(Encoding.ASCII.GetBytes(Key.ExportRSAPrivateKeyPem())), signedBy, "s1") { SignatureAlgorithm = DkimSignatureAlgorithm.RsaSha256 }
                    .Sign(message, new[] { HeaderId.From, HeaderId.Subject, HeaderId.To });
            using var stream = new MemoryStream();
            var format = FormatOptions.Default.Clone();
            format.NewLineFormat = NewLineFormat.Dos;
            message.WriteTo(format, stream);
            return Encoding.ASCII.GetString(stream.ToArray());
        }

        private static async Task<SenderVerdict> VerdictAsync(FakeDns dns, string mime, string? envelope, string client = "203.0.113.9")
        {
            byte[] raw = Encoding.ASCII.GetBytes(mime);
            var message = await MimeMessage.LoadAsync(new MemoryStream(raw));
            return await new KliveMailSenderCheck(dns, TimeSpan.FromSeconds(1)).CheckAsync(message, raw.Length, IPAddress.Parse(client), envelope);
        }

        private static FakeDns SiteDns()
        {
            var dns = new FakeDns();
            dns.Txt["site.test"] = new[] { "v=spf1 ip4:198.51.100.0/24 -all" };
            dns.Txt["s1._domainkey.mail.site.test"] = new[] { KeyRecord() };
            dns.Txt["s1._domainkey.evil.test"] = new[] { KeyRecord() };
            dns.Txt["evil.test"] = new[] { "v=spf1 +all" };
            return dns;
        }

        [Fact]
        public async Task Verdict_PassesOnAnAlignedSignatureOrSpf()
        {
            var dns = SiteDns();
            Assert.Equal("pass", (await VerdictAsync(dns, Mime("no-reply@site.test", "mail.site.test"), "bounce@relay.test")).Verdict);
            Assert.Equal("pass", (await VerdictAsync(dns, Mime("no-reply@news.site.test", null), "bounce@site.test", "198.51.100.7")).Verdict);
        }

        [Fact]
        public async Task Verdict_FailsAForgedFrom_WhateverTheForgersOwnDomainSays()
        {
            var dns = SiteDns();
            Assert.Equal("fail", (await VerdictAsync(dns, Mime("no-reply@site.test", null), "no-reply@site.test")).Verdict);
            // Signed and SPF-listed, but for the forger's domain.
            dns.Txt["_dmarc.site.test"] = new[] { "v=DMARC1; p=none" };
            Assert.Equal("fail", (await VerdictAsync(dns, Mime("no-reply@site.test", "evil.test"), "x@evil.test")).Verdict);
            // A real signature on text that was changed afterwards.
            string changed = Mime("no-reply@site.test", "mail.site.test").Replace("Your code is 482913", "Your code is 111111");
            Assert.Equal("fail", (await VerdictAsync(dns, changed, "x@evil.test")).Verdict);
            // A second From header in front of the signed one.
            string twoFroms = "From: no-reply@bank.test\r\n" + Mime("no-reply@site.test", "mail.site.test");
            Assert.Equal("fail", (await VerdictAsync(dns, twoFroms, "x@evil.test")).Verdict);
        }

        [Fact]
        public async Task Verdict_IsNoneWithoutRecords_AndUnknownWhenItCouldNotBeChecked()
        {
            Assert.Equal("none", (await VerdictAsync(new FakeDns(), Mime("a@small.test", null), "a@small.test")).Verdict);
            Assert.Equal("unknown", (await VerdictAsync(SiteDns(), Mime("a@site.test", null), "a@site.test", "192.168.1.1")).Verdict);
            Assert.Equal("unknown", (await VerdictAsync(new FakeDns { Down = true }, Mime("a@site.test", "mail.site.test"), "a@site.test")).Verdict);
            var watch = Stopwatch.StartNew();
            Assert.Equal("unknown", (await VerdictAsync(new FakeDns { Hangs = true }, Mime("a@site.test", "mail.site.test"), "a@site.test")).Verdict);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8));
        }

        // "aaa...a@site.test"@evil.test, padded so that what the store keeps of it ends in @site.test.
        private static string PaddedAddress(int keptChars)
            => "\"" + new string('a', keptChars - "\"@site.test".Length) + "@site.test\"@evil.test";

        [Fact]
        public async Task Verdict_FailsAnAddressTooLongToStore_WhichWouldNameAnotherDomainOnceCut()
        {
            const int max = KliveMailMessageStore.MaxHeaderChars;
            string padded = PaddedAddress(max);
            Assert.Equal("site.test", KliveMailDomains.HostOf(padded[..max]));
            Assert.Equal("fail", (await VerdictAsync(SiteDns(), Mime(padded, "evil.test"), "x@evil.test")).Verdict);
            Assert.Equal("fail", (await VerdictAsync(SiteDns(), Mime(padded, null), "x@evil.test")).Verdict);
            // The same trick in an address that is kept whole is confirmed as what it is: mail from evil.test.
            string whole = PaddedAddress(max - 20);
            Assert.Equal("pass", (await VerdictAsync(SiteDns(), Mime(whole, "evil.test"), "x@evil.test")).Verdict);
            Assert.Contains("evil.test", KliveMailSenderTrust.Describe("pass", whole, "site.test"));
            Assert.Contains("not clearly the site", KliveMailSenderTrust.Describe("pass", whole, "site.test"));
        }

        [Theory]
        [InlineData("site.com", "mail.site.com", true)]
        [InlineData("news.site.com", "mail.site.com", true)]
        [InlineData("site.co.uk", "evil.co.uk", false)]
        [InlineData("shop.gob.mx", "evil.gob.mx", false)]
        [InlineData("site.com", "evilsite.com", false)]
        [InlineData("a.github.io", "b.github.io", false)]
        public void SameOrganisation_NeedsOneOwner(string a, string b, bool expected)
        {
            Assert.Equal(expected, KliveMailDomains.SameOrganisation(a, b));
            Assert.Equal(expected, KliveMailDomains.SameOrganisation(b, a));
        }

        // ── arriving mail ────────────────────────────────────────────────────────────────────

        private KliveMailMessageStore Store(IMailDns dns, TimeSpan? timeout = null)
            => new(new KliveMailService(Path.Combine(dir, "summary.json")), repo, Path.Combine(dir, "attachments"))
            {
                FreeBytes = _ => long.MaxValue,
                SenderCheck = new KliveMailSenderCheck(dns, timeout),
            };

        private static async Task DeliverAsync(KliveMailMessageStore store, string mime, params string[] recipients)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            using var cts = new CancellationTokenSource();
            var running = KliveMailService.CreateSmtpServer(port, cert: null, store, IPAddress.Loopback).StartAsync(cts.Token);
            try
            {
                using var tcp = new TcpClient();
                for (int attempt = 0; ; attempt++)
                {
                    try { await tcp.ConnectAsync(IPAddress.Loopback, port); break; }
                    catch (SocketException) when (attempt < 50) { await Task.Delay(100); }
                }
                using var reader = new StreamReader(tcp.GetStream(), Encoding.ASCII);
                using var writer = new StreamWriter(tcp.GetStream(), Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                async Task ExpectAsync(string code)
                {
                    string? line;
                    do { line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)); } while (line is { Length: > 3 } && line[3] == '-');
                    Assert.StartsWith(code, line);
                }
                await ExpectAsync("220");
                await writer.WriteLineAsync("EHLO probe.example"); await ExpectAsync("250");
                await writer.WriteLineAsync("MAIL FROM:<bounce@relay.test>"); await ExpectAsync("250");
                foreach (string to in recipients) { await writer.WriteLineAsync($"RCPT TO:<{to}@klive.dev>"); await ExpectAsync("250"); }
                await writer.WriteLineAsync("DATA"); await ExpectAsync("354");
                await writer.WriteAsync(mime.Replace("\r\n.", "\r\n..") + "\r\n.\r\n"); await ExpectAsync("250");
            }
            finally
            {
                cts.Cancel();
                try { await running.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* stopping */ }
            }
        }

        [Fact]
        public async Task ArrivingMail_GetsItsVerdictOnEveryRecipientsRow_AndKeepsItThroughADigestRebuild()
        {
            await DeliverAsync(Store(SiteDns()), Mime("no-reply@site.test", "mail.site.test"), "a", "b");

            List<MessageSummary> rows;
            var until = DateTime.UtcNow.AddSeconds(15);
            do { await Task.Delay(50); rows = await repo.ListMessagesAsync(new MessageQuery()); }
            while (rows.Any(r => r.SenderCheck == null) && DateTime.UtcNow < until);
            Assert.Equal(2, rows.Count);
            Assert.All(rows, r => Assert.Equal("pass", r.SenderCheck));

            await using (var conn = await db.OpenAsync())
                await KliveMailDb.ExecuteAsync(conn, "UPDATE message_digest SET version = 0");
            Assert.Equal(2, await repo.BackfillDigestsAsync());
            var message = await repo.GetMessageAsync(rows[0].Id);
            Assert.Equal("pass", message!.SenderCheck);
            Assert.Contains("mail.site.test", message.SenderCheckDetail);
        }

        [Fact]
        public async Task ArrivingMail_FromAPaddedAddress_IsNotConfirmedAsTheDomainItsStoredFormEndsIn()
        {
            await DeliverAsync(Store(SiteDns()), Mime(PaddedAddress(KliveMailMessageStore.MaxHeaderChars), "evil.test"), "a");

            MessageSummary row;
            var until = DateTime.UtcNow.AddSeconds(15);
            do { await Task.Delay(50); row = Assert.Single(await repo.ListMessagesAsync(new MessageQuery())); }
            while (row.SenderCheck == null && DateTime.UtcNow < until);
            Assert.EndsWith("@site.test", row.FromAddress);
            Assert.Equal("fail", row.SenderCheck);
            Assert.Equal(0, KliveMailSenderTrust.Rank(row, "site.test"));
        }

        [Fact]
        public async Task HangingDns_NeitherDelaysNorRefusesMail()
        {
            var watch = Stopwatch.StartNew();
            await DeliverAsync(Store(new FakeDns { Hangs = true }, TimeSpan.FromMinutes(1)), Mime("a@site.test", "mail.site.test"), "a");
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30));
            Assert.Null(Assert.Single(await repo.ListMessagesAsync(new MessageQuery())).SenderCheck);
        }

        // ── the DNS client ───────────────────────────────────────────────────────────────────

        [Fact]
        public async Task Dns_ReadsTxt_SkipsAForgedReply_AndFollowsTruncationToTcp()
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var endpoint = (IPEndPoint)udp.Client.LocalEndPoint!;
            var tcp = new TcpListener(IPAddress.Loopback, endpoint.Port);
            tcp.Start();
            string first = new('a', 255);
            byte[] Reply(byte[] query, bool truncated)
            {
                int question = query.Length - 11;
                var reply = query[..question].ToList();
                reply[2] = (byte)(truncated ? 0x83 : 0x81);
                reply[7] = (byte)(truncated ? 0 : 1);
                reply[11] = 0;
                if (truncated) return reply.ToArray();
                reply.AddRange(new byte[] { 0xC0, 12, 0, 16, 0, 1, 0, 0, 0, 60, 1, 4, 255 });
                reply.AddRange(Encoding.ASCII.GetBytes(first));
                reply.AddRange(new byte[] { 3, (byte)'e', (byte)'n', (byte)'d' });
                return reply.ToArray();
            }
            var serving = Task.Run(async () =>
            {
                var asked = await udp.ReceiveAsync();
                byte[] forged = Reply(asked.Buffer, false);
                forged[0] ^= 0xFF;
                await udp.SendAsync(forged, asked.RemoteEndPoint);
                await udp.SendAsync(Reply(asked.Buffer, true), asked.RemoteEndPoint);
                using var client = await tcp.AcceptTcpClientAsync();
                var stream = client.GetStream();
                var length = new byte[2];
                await stream.ReadExactlyAsync(length);
                var query = new byte[BinaryPrimitives.ReadUInt16BigEndian(length)];
                await stream.ReadExactlyAsync(query);
                byte[] reply = Reply(query, false);
                BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)reply.Length);
                await stream.WriteAsync(length.Concat(reply).ToArray());
            });
            try
            {
                var records = await new KliveMailDns(new[] { endpoint }).TxtAsync("site.test", default).WaitAsync(TimeSpan.FromSeconds(20));
                Assert.Equal(first + "end", Assert.Single(records));
                await serving;
            }
            finally { tcp.Stop(); }
        }

        [Fact]
        public async Task Dns_ANameItCannotAsk_DoesNotExist_AndAMalformedReplyIsAFailure()
        {
            var dns = new KliveMailDns(Array.Empty<IPEndPoint>());
            Assert.Empty(await dns.TxtAsync("a..b", default));
            Assert.Empty(await dns.TxtAsync(new string('x', 64) + ".test", default));
            await Assert.ThrowsAsync<MailDnsException>(() => dns.TxtAsync("site.test", default));

            byte[] loop = KliveMailDns.BuildQuery("site.test", KliveMailDns.TypeTxt, 7)!;
            loop[2] = 0x81;
            loop[12] = 0xC0; loop[13] = 12; // a name that points at itself
            Assert.Throws<MailDnsException>(() => KliveMailDns.Parse(loop, KliveMailDns.TypeTxt));
            Assert.Throws<MailDnsException>(() => KliveMailDns.Parse(loop[..14], KliveMailDns.TypeTxt));
        }

        // ── the tools that wait ──────────────────────────────────────────────────────────────

        private async Task<string> MailAsync(string from, string? verdict, double ageSeconds, string code, string to = "signup@klive.dev")
        {
            string id = Guid.NewGuid().ToString("N");
            DateTime received = DateTime.UtcNow.AddSeconds(-ageSeconds);
            await repo.InsertMessageAsync(new StoredMessage
            {
                Id = id, ThreadId = id, ToAddress = to, FromAddress = from, Subject = "Verify",
                BodyText = "Your verification code is " + code, ReceivedUtc = received,
            });
            if (verdict != null) await repo.SetSenderCheckAsync(new[] { id }, verdict, "test");
            return id;
        }

        private Task<string> WaitAsync(string from, int timeout)
            => KliveAgentMailTools.WaitForMatchAsync(repo, "signup@klive.dev", from, null, timeout, 900, CancellationToken.None);

        [Fact]
        public async Task WaitForEmail_TakesTheConfirmedMail_ThenStillHandsOverTheOthers()
        {
            string real = await MailAsync("no-reply@site.test", "pass", 60, "111222");
            string forged = await MailAsync("no-reply@site.test", "fail", 30, "999888");
            string lookalike = await MailAsync("x@site.test.evil.test", "pass", 25, "777666");

            string reply = await WaitAsync("site.test", 5);
            Assert.StartsWith($"A newer matching mail (id={lookalike}", reply);
            Assert.Contains("Email id=" + real, reply);
            Assert.Contains("Sender verified", reply);

            reply = await WaitAsync("site.test", 5);
            Assert.Contains("Email id=" + lookalike, reply);
            Assert.Contains("not clearly the site you filtered for", reply);

            reply = await WaitAsync("site.test", 5);
            Assert.Contains("Email id=" + forged, reply);
            Assert.Contains("SENDER CHECK FAILED", reply);
            Assert.Contains("999888", reply);
        }

        [Fact]
        public async Task WaitForEmail_HoldsAnUncheckedMailOnlyBriefly()
        {
            // The real mail arrives while a fresh unconfirmed one is held.
            await MailAsync("no-reply@site.test", null, 0, "999888");
            var waiting = WaitAsync("site.test", 60);
            await Task.Delay(500);
            Assert.False(waiting.IsCompleted);
            string real = await MailAsync("no-reply@site.test", "pass", 0, "111222");
            Assert.Contains("Email id=" + real, await waiting.WaitAsync(TimeSpan.FromSeconds(15)));

            // On its own it is returned when it is old enough, long before the timeout, and at the deadline in any case.
            var watch = Stopwatch.StartNew();
            Assert.Contains("999888", await WaitAsync("site.test", 300));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(40), watch.Elapsed.ToString());
            await MailAsync("no-reply@site.test", null, 0, "555444");
            Assert.Contains("555444", await WaitAsync("site.test", 1));
        }

        [Theory]
        [InlineData("no-reply@site.test", null, 1, false)]
        [InlineData("no-reply@site.test", null, 25, true)]
        [InlineData("no-reply@site.test", "pass", 1, true)]
        [InlineData("no-reply@site.test", "fail", 1, true)]
        [InlineData("x@site.test.evil.test", null, 1, true)] // cannot come before the confirmed one, whatever its check says
        public void AConfirmedMail_WaitsOnlyForANewerOneThatMayReplaceIt(string newerFrom, string? newerCheck, int newerAge, bool ready)
        {
            var now = DateTime.UtcNow;
            var older = new MessageSummary { FromAddress = "no-reply@site.test", SenderCheck = "pass", ReceivedUtc = now.AddMinutes(-3) };
            var newer = new MessageSummary { FromAddress = newerFrom, SenderCheck = newerCheck, ReceivedUtc = now.AddSeconds(-newerAge) };
            Assert.Equal(ready, KliveMailSenderTrust.Ready(older, new[] { newer, older }, "site.test", now));
            // An unchecked mail from before the confirmed one never holds it up.
            newer.ReceivedUtc = older.ReceivedUtc.AddSeconds(-1);
            Assert.True(KliveMailSenderTrust.Ready(older, new[] { newer, older }, "site.test", now));
        }

        [Theory]
        [InlineData("signup@klive.dev")]
        [InlineData("sign.up@klive.dev")] // the near-miss address
        public async Task WaitForEmail_AfterAResend_WaitsForTheNewMailsCheckInsteadOfReturningTheOldCode(string to)
        {
            await MailAsync("no-reply@site.test", "pass", 120, "111222", to);
            string resent = await MailAsync("no-reply@site.test", null, 0, "333444", to);
            var waiting = WaitAsync("site.test", 60);
            await Task.Delay(500);
            Assert.False(waiting.IsCompleted);
            await repo.SetSenderCheckAsync(new[] { resent }, "pass", "test");

            string reply = await waiting.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Contains("Email id=" + resent, reply);
            Assert.Contains("333444", reply);
        }

        [Theory]
        [InlineData("signup@klive.dev")]
        [InlineData("sign.up@klive.dev")]
        public async Task StewardWaitForCode_AfterAResend_ReturnsTheNewCode(string to)
        {
            var tools = StewardTools();
            // The near-miss address is only searched when this Steward may read it.
            await tools.DispatchAsync("klivemail_create_mailbox", JsonConvert.SerializeObject(new { address = to }), CancellationToken.None);
            await MailAsync("no-reply@site.test", "pass", 120, "111222", to);
            string resent = await MailAsync("no-reply@site.test", null, 0, "333444", to);
            var waiting = tools.DispatchAsync("klivemail_wait_for_code",
                JsonConvert.SerializeObject(new { mailbox = "signup", senderContains = "site.test", timeoutSeconds = 60 }), CancellationToken.None);
            await Task.Delay(1500);
            Assert.False(waiting.IsCompleted, waiting.IsCompleted ? (await waiting).ResultText : "");
            await repo.SetSenderCheckAsync(new[] { resent }, "pass", "test");

            var result = await waiting.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(result.Succeeded, result.ResultText);
            Assert.Contains("Verification code 333444", result.ResultText);
        }

        private StewardCommanderTools StewardTools()
        {
            var registry = new RegistryService();
            typeof(RegistryService).GetProperty(nameof(RegistryService.Store))!.SetValue(registry,
                new AccountRegistryStore(_ => { }, Path.Combine(dir, "accounts.json"), Path.Combine(dir, "root.key")));
            var log = new StewardEventLogStore(_ => { });
            var store = new StewardStore(_ => { });
            var steward = store.CreateSteward("mail", "goal", 100, 100, 10, 5);
            return new StewardCommanderTools(steward, log, new StewardDigestStore(_ => { }), new StewardSubAgentManager(store, log),
                new StewardGateManager(log, _ => { }),
                new StewardBudgetLedger(store, log, new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { }),
                new StewardVault(_ => { }), store, "commander", "wake1")
            {
                RuntimeState = new StewardRuntimeStateStore(_ => { }, Path.Combine(dir, "runtime")),
                Accounts = registry,
                MailRepository = repo,
            };
        }

        [Fact]
        public async Task StewardWaitForCode_PrefersTheConfirmedSender_AndNeverLosesACode()
        {
            var tools = StewardTools();
            Task<CommanderToolResult> WaitForCodeAsync() => tools.DispatchAsync("klivemail_wait_for_code",
                JsonConvert.SerializeObject(new { mailbox = "signup", senderContains = "site.test", timeoutSeconds = 5 }), CancellationToken.None);

            await MailAsync("no-reply@site.test", "pass", 40, "111222");
            await MailAsync("no-reply@site.test", "fail", 1, "999888");

            var result = await WaitForCodeAsync();
            Assert.True(result.Succeeded, result.ResultText);
            Assert.Contains("Verification code 111222", result.ResultText);
            Assert.Contains("Sender verified", result.ResultText);
            Assert.Contains("SENDER CHECK FAILED", result.ResultText);

            // Still younger than the hold when the wait ends: it is returned all the same.
            result = await WaitForCodeAsync();
            Assert.True(result.Succeeded, result.ResultText);
            Assert.Contains("Verification code 999888", result.ResultText);
            Assert.Contains("SENDER CHECK FAILED", result.ResultText);

            var list = await tools.DispatchAsync("klivemail_list_messages", JsonConvert.SerializeObject(new { mailbox = "signup" }), CancellationToken.None);
            Assert.Contains("| sender verified |", list.ResultText);
            Assert.Contains("| SENDER CHECK FAILED |", list.ResultText);
        }
    }
}
