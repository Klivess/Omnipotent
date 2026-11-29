using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAgent.Models;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>
/// One pass over the memories that have no "about:" tags yet: a small model call per batch names what each is
/// about (services, libraries, sites, people), and those names are added as about:name tags. Content is never
/// changed; Klives sees the tags in the Library. v2's recall gives a memory named in a request a lead, so the
/// June "Comprehensive VoiceNext runtime guide" comes back for "join a voice channel with the bot".
/// Started by POST /kliveagent/memories/tag; one pass at a time.
/// </summary>
internal sealed class V2MemoryTagger
{
    private readonly KliveAgent agent;
    private readonly object gate = new();
    private bool running;
    private int total, done, tagged;
    private DateTime? startedUtc, finishedUtc;
    private string? lastError;

    public V2MemoryTagger(KliveAgent agent) => this.agent = agent;

    private const string System = """
You tag an agent's saved memories with what each is about. For each numbered memory, list the specific names it
concerns: services and programs (KliveBot, OmniTrader, KliveCloud), libraries (DSharpPlus, VoiceNext), sites and
apps (Tumblr, Steam, Discord), people, places and accounts. Lowercase, one to four words each, at most six per
memory. Reply with one JSON object and nothing else: {"1": ["klivebot", "voicenext"], "2": []}. A memory about
nothing specific gets [].
""";

    public object Status()
    {
        lock (gate) return new { running, total, done, tagged, startedUtc, finishedUtc, lastError };
    }

    /// <summary>Starts a pass; false when one is already running.</summary>
    public bool Start()
    {
        lock (gate)
        {
            if (running) return false;
            running = true;
            total = done = tagged = 0;
            startedUtc = DateTime.UtcNow;
            finishedUtc = null;
            lastError = null;
        }
        _ = Task.Run(RunAsync);
        return true;
    }

    internal static string BatchPrompt(IReadOnlyList<AgentMemoryEntry> batch)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < batch.Count; i++)
        {
            string text = ((batch[i].Title is { Length: > 0 } title ? title + ": " : "") + (batch[i].Content ?? "")).Replace('\n', ' ').Trim();
            if (text.Length > 600) text = text[..600] + "…";
            sb.Append(i + 1).Append(". ").AppendLine(text);
        }
        return sb.ToString();
    }

    /// <summary>The about: tags a reply gives each memory of the batch (by position), cleaned and capped.</summary>
    internal static Dictionary<int, List<string>> ParseTags(string? reply, int count)
    {
        var result = new Dictionary<int, List<string>>();
        var json = V2Judge.ParseJson(reply);
        if (json == null) return result;
        for (int i = 1; i <= count; i++)
        {
            if (json[i.ToString()] is not JArray names) continue;
            var tags = names.Select(n => n.ToString().Trim().ToLowerInvariant())
                .Where(n => n.Length is > 1 and <= 40 && !n.Contains(':'))
                .Distinct().Take(6).Select(n => "about:" + n).ToList();
            if (tags.Count > 0) result[i - 1] = tags;
        }
        return result;
    }

    private async Task RunAsync()
    {
        try
        {
            var llm = agent.GetActiveServices().OfType<KliveLLM.KliveLLM>().FirstOrDefault()
                      ?? throw new InvalidOperationException("KliveLLM isn't running.");
            var untagged = (await agent.Memory.GetAllMemoriesAsync())
                .Where(m => !(m.Tags ?? new List<string>()).Any(t => t.StartsWith("about:", StringComparison.OrdinalIgnoreCase)))
                .ToList();
            lock (gate) total = untagged.Count;
            foreach (var batch in untagged.Chunk(15))
            {
                var response = await llm.QueryLLM(BatchPrompt(batch), maxTokensOverride: 1500, systemPrompt: System,
                    thinkingOverride: "low", caller: KliveLLM.LlmConsumerCatalog.Callers.KliveAgentChat);
                if (!response.Success)
                {
                    lock (gate) lastError = response.ErrorMessage ?? "the model didn't answer";
                    continue;
                }
                foreach (var (index, tags) in ParseTags(response.Response, batch.Length))
                    if (await agent.Memory.AddTagsAsync(batch[index].Id, tags))
                        lock (gate) tagged++;
                lock (gate) done += batch.Length;
            }
        }
        catch (Exception ex)
        {
            lock (gate) lastError = ex.Message;
        }
        finally
        {
            lock (gate)
            {
                running = false;
                finishedUtc = DateTime.UtcNow;
            }
        }
    }
}
