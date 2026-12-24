using System.Text;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniTumblr.Engine;

namespace Omnipotent.Benchmarks;

/// <summary>One AI caption while KliveLLM has no router for the lane. The frames and the planner around it are not included.</summary>
public sealed class RefusedCaptionBenchmark : IBenchmark
{
    private sealed class RefusingModel : ICaptionModel
    {
        public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<bool> SupportsImagesAsync(string? model, CancellationToken ct) => Task.FromResult(true);
        public Task<CaptionModelReply> CompleteAsync(string systemPrompt, string userPrompt, IReadOnlyList<byte[]> jpegImages, string? model, ReplyBudget budget, CancellationToken ct) =>
            throw new RemoteLLMException(RemoteLLMFailureKind.RouterUnavailable, "OmniTumblr is routed to 'gone', which does not exist.", "KliveLLM", "");
    }

    private readonly OmniTumblrCaptioner captioner = new(new RefusingModel());
    private string outcome = "";

    public string Name => "ai/omnitumblr/refused-caption";
    public string DataSize => "one caption, every call refused by the routing";
    public int WarmIterations => 3;

    public Task SetupAsync(string workDirectory) => Task.CompletedTask;

    public async Task RunAsync(int iteration)
    {
        try { outcome = (await captioner.GenerateAiAsync(new CaptionRequest { BlogName = "memeblog" }, CancellationToken.None)).Caption; }
        catch (CaptionGenerationException ex) { outcome = ex.Message; }
    }

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(outcome)));
    public Task CleanupAsync() => Task.CompletedTask;
}
