using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Omnipotent.Services.KliveRAG;
using Omnipotent.Services.KliveRAG.Web;

namespace Omnipotent.Benchmarks;

/// <summary>web_search reading its top three pages, each new, from three addresses of this machine that answer after 200 ms.</summary>
public sealed class KliveRAGWebSearchBenchmark : IBenchmark
{
    private static readonly string Body = "<html><title>Page</title><body>" + string.Concat(Enumerable.Range(0, 400).Select(i => $"<p>Paragraph {i} of a page about the scheduler.</p>")) + "</body></html>";
    private readonly TcpListener[] servers = Enumerable.Range(1, 3).Select(i => new TcpListener(IPAddress.Parse("127.0.0." + i), 0)).ToArray();
    private readonly StringBuilder output = new();
    private Omnipotent.Services.KliveRAG.KliveRAG service = null!;
    private string results = "";

    public string Name => "web/kliverag/web-search-3-pages";
    public string DataSize => "three uncached 20 KB pages on three hosts, 200 ms each";
    public int WarmIterations => 10;

    public Task SetupAsync(string workDirectory)
    {
        foreach (var server in servers)
        {
            server.Start();
            _ = ServeAsync(server);
        }
        var db = new KliveRAGDb(Path.Combine(workDirectory, "rag.db"));
        db.Migrate();
        var http = new HttpClient(new Results(() => results));
        var container = new SearxngContainerManager(http, _ => { });
        Set(container, "ready", true);
        service = new Omnipotent.Services.KliveRAG.KliveRAG();
        Set(service, "searxngClient", new SearxngClient(container, http, _ => { }));
        Set(service, "webIngest", new WebIngestPipeline(db, new RagIndexWriter(db), new WebFetcher(_ => true), _ => { }));
        return Task.CompletedTask;
    }

    public async Task RunAsync(int iteration)
    {
        results = JsonConvert.SerializeObject(new { results = servers.Select(s => new { title = "Page", url = $"http://{s.LocalEndpoint}/{iteration}" }) });
        output.Append(await service.WebSearchAsync("scheduler", 5, 3, null));
    }

    /// <summary>The ports differ from run to run; document ids do not hold them.</summary>
    public Task<string> OutputDigestAsync()
    {
        string text = output.ToString();
        foreach (var server in servers) text = text.Replace(":" + ((IPEndPoint)server.LocalEndpoint).Port + "/", "/");
        return Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(text)));
    }

    public Task CleanupAsync()
    {
        foreach (var server in servers) server.Stop();
        SqliteConnection.ClearAllPools();
        return Task.CompletedTask;
    }

    private static async Task ServeAsync(TcpListener server)
    {
        while (true)
        {
            TcpClient client;
            try { client = await server.AcceptTcpClientAsync(); } catch { return; }
            using (client)
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                await Task.Delay(200);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {Body.Length}\r\nConnection: close\r\n\r\n{Body}"));
            }
        }
    }

    private static void Set(object target, string field, object value)
        => (target.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance) ?? throw new MissingFieldException(target.GetType().Name, field)).SetValue(target, value);

    private sealed class Results(Func<string> json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json()) });
    }
}
