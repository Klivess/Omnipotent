using Newtonsoft.Json;
using Omnipotent.Services.KliveRAG;
using Omnipotent.Services.KliveRAG.Web;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;

namespace Omnipotent.Tests.KliveRAG
{
    /// <summary>web_search reads its top pages at the same time: same text and order as one after another, one page of
    /// a host at a time, and every address still checked.</summary>
    public class KliveRAGParallelFetchTests : RagLegTestBase
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

        [Fact]
        public async Task Search_ReadsDifferentHostsTogether_AndListsThemInOrder()
        {
            // No page is answered until all three have been asked for: one after another, none ever would be.
            var allAsked = new TaskCompletionSource();
            int asked = 0;
            using var server = new PageServer(async (host, path) =>
            {
                if (Interlocked.Increment(ref asked) == 3) allAsked.SetResult();
                await allAsked.Task;
                if (host == "127.0.0.1") await Task.Delay(200); // the first result answers last
                return Page(host + path);
            });
            string[] urls = { server.Url("127.0.0.1", "/a"), server.Url("127.0.0.2", "/b"), server.Url("127.0.0.3", "/c"), server.Url("127.0.0.4", "/d") };

            string text = await Search(urls, fetchTop: 3).WaitAsync(Patience);

            var expected = new StringBuilder("Web results for \"q\":\n");
            for (int i = 0; i < urls.Length; i++)
            {
                expected.Append($"{i + 1}. title {i}\n   {urls[i]}\n");
                if (i < 3) expected.Append($"   → indexed as doc:{DocId(urls[i])} (read_knowledge_doc for full text)\n");
            }
            Assert.Equal(expected.ToString().TrimEnd(), text.Replace("\r\n", "\n"));
            Assert.Equal(3, asked);
        }

        [Fact]
        public async Task PagesOfOneHost_StayOneAfterAnother_AndARepeatedPageIsFetchedOnce()
        {
            int now = 0, most = 0, asked = 0;
            using var server = new PageServer(async (host, path) =>
            {
                Interlocked.Increment(ref asked);
                int running = Interlocked.Increment(ref now);
                lock (Folder) most = Math.Max(most, running);
                await Task.Delay(100);
                Interlocked.Decrement(ref now);
                return Page(host + path);
            });
            string[] urls = { server.Url("127.0.0.1", "/a"), server.Url("127.0.0.1", "/b"), server.Url("127.0.0.1", "/a") };

            var results = await Pipeline(_ => true).IngestManyAsync(urls, false, CancellationToken.None).WaitAsync(Patience);

            Assert.Equal(1, most);
            Assert.Equal(2, asked);
            Assert.Equal(urls, results.Select(r => r.Url));
            Assert.All(results, r => Assert.True(r.Ok, r.Error));
            Assert.True(results[2].FromCache);
        }

        [Fact]
        public async Task OnePageRefusedOrFailing_LeavesTheOthers()
        {
            using var server = new PageServer((host, path) => Task.FromResult(path == "/missing"
                ? "HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n" : Page(host + path)));
            string[] urls = { server.Url("127.0.0.1", "/ok"), server.Url("127.0.0.2", "/private"), "not a url", server.Url("127.0.0.3", "/missing") };

            var results = await Pipeline(ip => !ip.Equals(IPAddress.Parse("127.0.0.2"))).IngestManyAsync(urls, false, CancellationToken.None).WaitAsync(Patience);

            Assert.True(results[0].Ok, results[0].Error);
            Assert.Contains("local or private network address", results[1].Error);
            Assert.Contains("Invalid", results[2].Error);
            Assert.Contains("404", results[3].Error);
        }

        [Fact]
        public async Task ACancelledSearch_Ends()
        {
            using var stop = new CancellationTokenSource();
            using var server = new PageServer(async (_, _) => { stop.Cancel(); await Task.Delay(Timeout.Infinite); return ""; });
            var pages = Pipeline(_ => true).IngestManyAsync(new[] { server.Url("127.0.0.1", "/a"), server.Url("127.0.0.2", "/b") }, false, stop.Token);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pages.WaitAsync(Patience));
        }

        // ── helpers ──

        private WebIngestPipeline Pipeline(Func<IPAddress, bool> mayConnect) => new(Db, new RagIndexWriter(Db), new WebFetcher(mayConnect), _ => { });

        private Task<string> Search(string[] urls, int fetchTop)
        {
            var http = new HttpClient(new Results(JsonConvert.SerializeObject(new { results = urls.Select((u, i) => new { title = "title " + i, url = u }) })));
            var container = new SearxngContainerManager(http, _ => { });
            Set(container, "ready", true);
            var service = new global::Omnipotent.Services.KliveRAG.KliveRAG();
            Set(service, "searxngClient", new SearxngClient(container, http, _ => { }));
            Set(service, "webIngest", Pipeline(_ => true));
            return service.WebSearchAsync("q", 10, fetchTop, null);
        }

        private static void Set(object target, string field, object value) =>
            target.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(target, value);

        private static string DocId(string url) => "web:" + RagChunker.ShortHash($"http://{new Uri(url).Authority}{new Uri(url).AbsolutePath}");

        private static string Page(string name)
        {
            string text = $"the page {name} with more than enough text to be indexed";
            return $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {text.Length}\r\nConnection: close\r\n\r\n{text}";
        }

        private sealed class Results(string json) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }

        /// <summary>Four addresses of this machine, each request answered on its own.</summary>
        private sealed class PageServer : IDisposable
        {
            private readonly TcpListener[] listeners = Enumerable.Range(1, 4).Select(i => new TcpListener(IPAddress.Parse("127.0.0." + i), 0)).ToArray();

            public PageServer(Func<string, string, Task<string>> answer)
            {
                foreach (var listener in listeners)
                {
                    listener.Start();
                    _ = Task.Run(async () =>
                    {
                        while (true)
                        {
                            TcpClient client;
                            try { client = await listener.AcceptTcpClientAsync(); } catch { return; }
                            _ = AnswerAsync(client, answer);
                        }
                    });
                }
            }

            public string Url(string host, string path) => $"http://{listeners.Select(l => l.LocalEndpoint.ToString()!).First(e => e.StartsWith(host + ":"))}{path}";

            private static async Task AnswerAsync(TcpClient client, Func<string, string, Task<string>> answer)
            {
                using (client)
                {
                    var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII);
                    string path = (await reader.ReadLineAsync() ?? "").Split(' ').ElementAtOrDefault(1) ?? "";
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                    string host = ((IPEndPoint)client.Client.LocalEndPoint!).Address.ToString();
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(await answer(host, path)));
                }
            }

            public void Dispose()
            {
                foreach (var listener in listeners) listener.Stop();
            }
        }
    }
}
