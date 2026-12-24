using System.Net;
using System.Text;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniBlox.Agents;
using Omnipotent.Services.OmniBlox.Assets;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Rbx;
using Omnipotent.Services.OmniBlox.Roblox;
using LlmTurn = Omnipotent.Services.OmniBlox.Agents.LlmTurn;

namespace Omnipotent.Benchmarks;

/// <summary>
/// One harvester step with models waiting for a label while only the labeller's own lane is refused. The step's one search
/// is answered at once with an outage. The digest is the models still waiting, which must be all of them.
/// </summary>
public sealed class RefusedLabellerBenchmark : IBenchmark
{
    /// <summary>Has the availability question both with and without a lane, so it fits the interface before and after.</summary>
    private sealed class LabellerRefusedLlm : IOmniBloxLlm
    {
        public TimeSpan PrefixLifetime => TimeSpan.FromMinutes(5);
        public bool HasSpareCapacity() => true;
        public Task<(bool Ok, string? Reason)> CheckAvailableAsync(CancellationToken ct) => Task.FromResult((true, (string?)null));
        public Task<(bool Ok, string? Reason)> CheckAvailableAsync(CancellationToken ct, LlmCaller? lane) =>
            Task.FromResult(lane == LlmConsumerCatalog.Callers.OmniBloxLabeller ? (false, "paused") : (true, (string?)null));
        public void StartSession(string sessionId, string systemPrompt) { }
        public void AppendUser(string sessionId, string text, IReadOnlyList<byte[]>? images = null) { }
        public void AppendStableUser(string sessionId, string text, IReadOnlyList<byte[]>? images = null) { }
        public void AppendAssistant(string sessionId, string text) { }
        public void AppendToolResult(string sessionId, string toolCallId, string toolName, string content) { }
        public Task<LlmTurn> QueryAsync(string sessionId, IReadOnlyList<ToolDefinition> tools, LlmCallOptions options, CancellationToken ct) =>
            Task.FromResult(new LlmTurn { Success = false, Error = "paused" });
        public int DropPictures(string sessionId, int keepNewest) => 0;
        public void EndSession(string sessionId) { }
    }

    private sealed class Outage : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") });
    }

    private const int Waiting = 60;
    private DateTime now = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private AssetLibrary library = null!;
    private AssetHarvester harvester = null!;

    public string Name => "ai/omniblox/refused-labeller-step";
    public string DataSize => $"{Waiting} models waiting, each with a thumbnail and four 512 px renders";
    public int WarmIterations => 50;

    public Task SetupAsync(string workDirectory)
    {
        var store = new OmniBloxStore(workDirectory);
        store.Load();
        library = new AssetLibrary(Path.Combine(workDirectory, "assets"));
        library.Open();
        for (int i = 0; i < Waiting; i++)
        {
            long id = 900_001 + i;
            library.UpsertDiscovered(new[]
            {
                new CreatorStoreAsset { AssetId = id, Name = "Crate stack " + i, AssetTypeId = 10, CategoryPath = "3d__models", CreatorName = "Maker", UpVotes = 10_000 - i, Triangles = 400 },
            }, "seed", 0, now);
            var analysis = AssetAnalyzer.Analyze(Crates(i), id, "crates");
            var renders = SchematicRenderer.RenderStandardViews(SchematicRenderer.PrimitivesOf(analysis.Model), 512);
            library.SaveThumbnail(id, renders[^1].Png);
            library.SaveAnalysis(id, RbxXmlWriter.WriteBytes(Crates(i)), analysis, renders, 400, now);
        }
        Func<DateTime> clock = () => now;
        var http = new RobloxHttp(new HttpClient(new Outage()), clock, (_, _) => Task.CompletedTask);
        var llm = new LabellerRefusedLlm();
        harvester = new AssetHarvester(library, new RobloxPublicClient(http), new RobloxCloudClient(http, () => null), new AssetLabeler(llm), llm, store, clock, _ => { });
        return Task.CompletedTask;
    }

    private static RbxDocument Crates(int seed)
    {
        var doc = new RbxDocument();
        var model = doc.AddRoot(new RbxInstance("Model", "Crates"));
        for (int i = 0; i < 24; i++)
        {
            var part = model.AddChild(new RbxInstance("Part", "Crate" + i));
            part.Set("size", RbxValue.Vec3(new RbxVector3(3, 3, 3)));
            part.Set("CFrame", RbxValue.Frame(new RbxCFrame(new RbxVector3(i % 4 * 3.5f, 1.5f + i / 8 * 3, i / 4 % 2 * 3.5f))));
            part.Set("Color3uint8", RbxValue.Color8(new RbxColor3uint8((byte)(80 + i * 5), (byte)(60 + seed), 45)));
        }
        return doc;
    }

    public async Task RunAsync(int iteration)
    {
        now += TimeSpan.FromHours(2); // past the hour a model rests after two failed calls
        await harvester.RunOnceAsync(CancellationToken.None);
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(
        string.Join(",", library.NextForLabel(Waiting * 2).Select(r => r.AssetId + ":" + r.Attempts)))));

    public Task CleanupAsync()
    {
        library.Dispose();
        return Task.CompletedTask;
    }
}
