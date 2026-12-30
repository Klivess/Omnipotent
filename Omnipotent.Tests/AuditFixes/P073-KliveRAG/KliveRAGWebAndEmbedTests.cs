using Microsoft.Data.Sqlite;
using Omnipotent.Services.KliveRAG;
using Omnipotent.Services.KliveRAG.Web;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Omnipotent.Tests.AuditFixes.KliveRAGWeb
{
    public class KliveRAGWebAndEmbedTests : IDisposable
    {
        private readonly string dbPath = Path.Combine(Path.GetTempPath(), "kliverag_p073_" + Guid.NewGuid().ToString("N") + ".db");
        private readonly KliveRAGDb db;
        private readonly RagIndexWriter writer;

        public KliveRAGWebAndEmbedTests()
        {
            db = new KliveRAGDb(dbPath);
            db.Migrate();
            writer = new RagIndexWriter(db);
        }

        public void Dispose()
        {
            TestSqlitePools.ClearUnder(dbPath);
            try { File.Delete(dbPath); } catch { }
        }

        // ── embed queue: a batch is stored against the text it was embedded from ──

        [Fact]
        public async Task StoreBatch_SkipsChunksRewrittenOrDeletedWhileEmbedding()
        {
            await Upsert("doc:same", "text that stays the same");
            await Upsert("doc:changed", "User: hello");
            await Upsert("doc:deleted", "text that goes away");
            var batch = Pending();
            Assert.Equal(3, batch.Count);

            await Upsert("doc:changed", "User: hello / Agent: a full reply");
            await writer.DeleteAsync("doc:deleted");

            using var queue = new RagEmbedQueue(db, new HttpClient(), _ => { });
            int stored = await queue.StoreBatchAsync(batch, batch.Select(_ => new[] { 1f, 2f }).ToList(), CancellationToken.None);

            Assert.Equal(1, stored);
            Assert.Equal("doc:same#0", Scalar("SELECT GROUP_CONCAT(chunk_id) FROM rag_chunk_embeddings"));
            var left = Assert.Single(Pending());
            Assert.Equal("doc:changed#0", left.ChunkId);
            Assert.Contains("full reply", left.Text);

            Assert.Equal(1, await queue.StoreBatchAsync(new[] { left }, new[] { new[] { 3f, 4f } }, CancellationToken.None));
            Assert.Empty(Pending());
        }

        // ── web fetch: public internet only ──

        [Theory]
        [InlineData("127.0.0.1", false)]
        [InlineData("0.0.0.0", false)]
        [InlineData("10.1.2.3", false)]
        [InlineData("100.64.0.1", false)]
        [InlineData("169.254.169.254", false)]
        [InlineData("172.16.0.1", false)]
        [InlineData("172.31.255.255", false)]
        [InlineData("192.168.1.1", false)]
        [InlineData("198.18.0.1", false)]
        [InlineData("224.0.0.1", false)]
        [InlineData("255.255.255.255", false)]
        [InlineData("::", false)]
        [InlineData("::1", false)]
        [InlineData("::ffff:192.168.1.1", false)]
        [InlineData("64:ff9b::7f00:1", false)]
        [InlineData("fe80::1", false)]
        [InlineData("fd00::1", false)]
        [InlineData("ff02::1", false)]
        [InlineData("2002:7f00:1::", false)]
        [InlineData("2001:0:1::1", false)]
        [InlineData("8.8.8.8", true)]
        [InlineData("100.128.0.1", true)]
        [InlineData("172.32.0.1", true)]
        [InlineData("192.169.0.1", true)]
        [InlineData("::ffff:8.8.8.8", true)]
        [InlineData("2001:4860:4860::8888", true)]
        [InlineData("2606:4700::1111", true)]
        public void IsPublicAddress_KnowsLocalFromPublic(string ip, bool isPublic)
            => Assert.Equal(isPublic, WebFetcher.IsPublicAddress(IPAddress.Parse(ip)));

        [Theory]
        [InlineData("127.0.0.1")]
        [InlineData("localhost")]
        [InlineData("2130706433")] // 127.0.0.1 as one number
        [InlineData("[::ffff:127.0.0.1]")]
        public async Task Fetch_RefusesThisMachine_AndIndexesAndCachesNothing(string host)
        {
            using var server = new TinyServer(IPAddress.Loopback, _ => Page("a local admin page with plenty of text to index"));
            string url = $"http://{host}:{server.Port}/";
            var pipeline = new WebIngestPipeline(db, writer, new WebFetcher(new HttpClient()), _ => { });

            for (int i = 0; i < 2; i++)
            {
                var result = await pipeline.IngestAsync(url, false, CancellationToken.None);
                Assert.False(result.Ok);
                Assert.Contains("local or private network address", result.Error);
            }
            Assert.Equal(0, server.Requests);
            Assert.Equal("0", Scalar("SELECT COUNT(*) FROM rag_documents"));
            Assert.Equal("0", Scalar("SELECT COUNT(*) FROM rag_web_cache"));
        }

        [Fact]
        public async Task Fetch_ChecksTheTargetOfARedirect()
        {
            using var inside = new TinyServer(IPAddress.Parse("127.0.0.2"), _ => Page("the page behind the redirect"));
            using var outside = new TinyServer(IPAddress.Loopback, path => path == "/ok"
                ? Page("reached")
                : Redirect(path == "/in" ? $"http://127.0.0.2:{inside.Port}/" : "/ok"));
            var fetcher = new WebFetcher(ip => ip.Equals(IPAddress.Loopback));

            var allowed = await fetcher.FetchAsync($"http://127.0.0.1:{outside.Port}/start", CancellationToken.None);
            Assert.True(allowed.Ok, allowed.Error);
            Assert.Contains("reached", allowed.Html);

            var refused = await fetcher.FetchAsync($"http://127.0.0.1:{outside.Port}/in", CancellationToken.None);
            Assert.True(refused.Refused, refused.Error);
            Assert.Null(refused.Html);
            Assert.Equal(0, inside.Requests);
        }

        // ── web cache and document expire together ──

        [Fact]
        public async Task Ingest_SamePageAgain_RenewsTheDocumentWithItsCacheRow()
        {
            using var server = new TinyServer(IPAddress.Loopback, _ => Page("the very same page text on every single fetch"));
            var pipeline = new WebIngestPipeline(db, writer, new WebFetcher(_ => true), _ => { });
            string url = $"http://127.0.0.1:{server.Port}/";

            var first = await pipeline.IngestAsync(url, true, CancellationToken.None);
            Assert.True(first.Ok, first.Error);
            Execute("UPDATE rag_web_cache SET expires_at=1");
            Execute("UPDATE rag_documents SET expires_at=1");

            Assert.True((await pipeline.IngestAsync(url, true, CancellationToken.None)).Ok);
            Assert.Equal(2, server.Requests);
            Assert.Equal(Scalar("SELECT expires_at FROM rag_web_cache"), Scalar("SELECT expires_at FROM rag_documents"));

            await pipeline.EvictExpiredAsync(CancellationToken.None);
            var cached = await pipeline.IngestAsync(url, true, CancellationToken.None);
            Assert.True(cached.FromCache);
            Assert.Contains("very same page", cached.Text);
        }

        [Fact]
        public async Task Ingest_CachedPageWhoseDocumentIsGone_IsFetchedAgain()
        {
            using var server = new TinyServer(IPAddress.Loopback, _ => Page("a page whose document is deleted before its cache row"));
            var pipeline = new WebIngestPipeline(db, writer, new WebFetcher(_ => true), _ => { });
            string url = $"http://127.0.0.1:{server.Port}/";

            var first = await pipeline.IngestAsync(url, false, CancellationToken.None);
            await writer.DeleteAsync(first.DocId!);
            var again = await pipeline.IngestAsync(url, false, CancellationToken.None);

            Assert.True(again.Ok, again.Error);
            Assert.False(again.FromCache);
            Assert.Contains("document is deleted", again.Text);
            Assert.Equal("1", Scalar("SELECT COUNT(*) FROM rag_documents"));
        }

        // ── extractor: linear, and the same text as before ──

        [Theory]
        [InlineData("<svg ")]
        [InlineData("<svg>")]
        [InlineData("<svg></")]
        [InlineData("<svg><nav></nav>")]
        [InlineData("<!--")]
        [InlineData("<title>")]
        [InlineData("<li ")]
        [InlineData("<")]
        [InlineData("</p ")]
        [InlineData("\n ")]
        public void Extractor_UnclosedOpenersDoNotGoQuadratic(string opener)
        {
            string html = string.Concat(Enumerable.Repeat(opener, 2_000_000 / opener.Length));
            var sw = Stopwatch.StartNew();
            HtmlTextExtractor.ExtractTitle(html);
            HtmlTextExtractor.ExtractText(html);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"took {sw.Elapsed}");
        }

        [Fact]
        public void Extractor_GivesTheTextTheOldPatternsGave()
        {
            string[] parts = { "<svg", "<SVG x='1'>", "</svg>", "<nav>", "</nav>", "<navy>", "<script>", "</Script>", "<!--", "-->", "<!-->", ">", "<", " ",
                "word", "<p>", "</p >", "<br/>", "<li a>", "<li", "<title>", "<title", "</title>", "&amp;", "\n", "<h2>", "</h2>", "<header>", "</header>", "<head>" };
            var random = new Random(73);
            for (int i = 0; i < 20_000; i++)
            {
                string html = string.Concat(Enumerable.Range(0, random.Next(1, 25)).Select(_ => parts[random.Next(parts.Length)]));
                Assert.Equal(OldText(html), HtmlTextExtractor.ExtractText(html));
                var title = Regex.Match(html, @"<title\b[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                Assert.Equal(title.Success ? Tidy(WebUtility.HtmlDecode(title.Groups[1].Value)) : "", HtmlTextExtractor.ExtractTitle(html));
            }
        }

        private static string OldText(string html)
        {
            string s = Regex.Replace(html, @"<!--.*?-->", " ", RegexOptions.Singleline);
            s = Regex.Replace(s, @"<(script|style|noscript|svg|nav|header|footer|form|aside|iframe|template)\b[^>]*>.*?</\1>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            s = Regex.Replace(s, @"</(p|div|section|article|li|ul|ol|tr|table|h[1-6]|br|blockquote)\s*>|<br\s*/?>|<li\b[^>]*>|<h[1-6]\b[^>]*>", "\n", RegexOptions.IgnoreCase);
            s = WebUtility.HtmlDecode(Regex.Replace(s, @"<[^>]+>", ""));
            s = Regex.Replace(s, @"\n[ \t]*\n[ \t\n]*", "\n\n");
            return string.Join("\n", s.Split('\n').Select(Tidy)).Trim();
        }

        private static string Tidy(string s) => Regex.Replace(s, @"\s+", " ").Trim();

        // ── SearXNG: a container that stopped answering is looked at again ──

        [Theory]
        [InlineData("refused", false)]
        [InlineData("error page", true)]
        [InlineData("caller gave up", true)]
        public async Task Search_ConnectionFailure_ClearsReady(string outcome, bool staysReady)
        {
            using var caller = new CancellationTokenSource();
            var http = new HttpClient(new StubHandler(() =>
            {
                if (outcome == "refused") throw new HttpRequestException("connection refused");
                if (outcome == "caller gave up") { caller.Cancel(); throw new OperationCanceledException(caller.Token); }
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }));
            var container = new SearxngContainerManager(http, _ => { });
            typeof(SearxngContainerManager).GetField("ready", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(container, true);

            var response = await new SearxngClient(container, http, _ => { }).SearchAsync("anything", 5, null, caller.Token);

            Assert.NotNull(response.Error);
            Assert.Equal(staysReady, container.IsReady);
        }

        // ── a search that did not work is not an empty answer ──

        private const string TimedOut = """{"results":[],"unresponsive_engines":[["google","timeout"],["bing","timeout"]]}""";
        private const string ShutOut = """{"results":[],"unresponsive_engines":[["google","Suspended: CAPTCHA"]]}""";
        private const string Nothing = """{"results":[],"unresponsive_engines":[]}""";
        private const string One = """{"results":[{"title":"t","url":"https://example.com/"}],"unresponsive_engines":[["bing","timeout"]]}""";

        [Theory]
        [InlineData(new[] { TimedOut, One }, 2, true, "https://example.com/")]
        [InlineData(new[] { TimedOut, TimedOut }, 2, false, "did not answer (google: timeout, bing: timeout)")]
        [InlineData(new[] { ShutOut }, 1, false, "Suspended")]
        [InlineData(new[] { Nothing }, 1, true, "No results for \"q\"")]
        [InlineData(new[] { One }, 1, true, "unresponsive engines: bing: timeout")]
        public async Task Search_TellsBrokenFromEmpty_AndTriesATimeOutAgain(string[] answers, int asked, bool answered, string says)
        {
            var pause = SearxngClient.RetryPause;
            SearxngClient.RetryPause = TimeSpan.Zero;
            try
            {
                int calls = 0;
                var http = new HttpClient(new StubHandler(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answers[calls++]) }));
                var container = new SearxngContainerManager(http, _ => { });
                static void Set(object target, string field, object value) =>
                    target.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);
                Set(container, "ready", true);
                var rag = new global::Omnipotent.Services.KliveRAG.KliveRAG();
                Set(rag, "searxngClient", new SearxngClient(container, http, _ => { }));
                Set(rag, "webIngest", new WebIngestPipeline(db, writer, new WebFetcher(_ => false), _ => { }));

                var result = await rag.SearchWebAsync("q", 5, 0, null);

                Assert.Equal(asked, calls);
                Assert.Equal(answered, result.Answered);
                Assert.Contains(says, result.Text);
            }
            finally { SearxngClient.RetryPause = pause; }
        }

        private sealed class StubHandler(Func<HttpResponseMessage> answer) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer());
        }

        // ── helpers ──

        private Task<bool> Upsert(string id, string text) => writer.UpsertAsync(new RagDocument
        {
            DocId = id, Source = RagSource.AgentConversations, Title = id, Content = text,
            ContentHash = RagChunker.Hash(text), CreatedAtUnixMs = 1, SingleChunk = true,
        });

        private List<RagEmbedQueue.PendingChunk> Pending()
        {
            var rows = new List<RagEmbedQueue.PendingChunk>();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT chunk_id, text, content_hash FROM rag_chunks WHERE embedded_at IS NULL ORDER BY chunk_id";
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Add(new(r.GetString(0), r.GetString(1), r.GetString(2)));
            return rows;
        }

        private string? Scalar(string sql)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar()?.ToString();
        }

        private void Execute(string sql)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        private static string Page(string text) =>
            $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {text.Length}\r\nConnection: close\r\n\r\n{text}";

        private static string Redirect(string to) =>
            $"HTTP/1.1 302 Found\r\nLocation: {to}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

        private sealed class TinyServer : IDisposable
        {
            private readonly TcpListener listener;
            private int requests;
            public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
            public int Requests => Volatile.Read(ref requests);

            public TinyServer(IPAddress address, Func<string, string> answer)
            {
                listener = new TcpListener(address, 0);
                listener.Start();
                _ = Task.Run(async () =>
                {
                    while (true)
                    {
                        TcpClient client;
                        try { client = await listener.AcceptTcpClientAsync(); } catch { return; }
                        using (client)
                        {
                            Interlocked.Increment(ref requests);
                            var stream = client.GetStream();
                            using var reader = new StreamReader(stream, Encoding.ASCII);
                            string path = (await reader.ReadLineAsync() ?? "").Split(' ').ElementAtOrDefault(1) ?? "";
                            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(answer(path)));
                        }
                    }
                });
            }

            public void Dispose() => listener.Stop();
        }
    }
}
