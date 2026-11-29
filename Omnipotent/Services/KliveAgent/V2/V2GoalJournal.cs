using Newtonsoft.Json;
using Omnipotent.Data_Handling;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>One v2 run, as the goal metrics count it. No results or code: the request's first words and numbers.</summary>
internal sealed class V2GoalRecord
{
    [JsonProperty("atUtc")] public DateTime AtUtc { get; set; }
    [JsonProperty("conversationId")] public string ConversationId { get; set; } = "";
    [JsonProperty("request")] public string Request { get; set; } = "";
    [JsonProperty("goal")] public bool Goal { get; set; }
    [JsonProperty("background")] public bool Background { get; set; }
    [JsonProperty("outcome")] public string Outcome { get; set; } = "";
    [JsonProperty("wallMs")] public long WallMs { get; set; }
    [JsonProperty("steps")] public int Steps { get; set; }
    [JsonProperty("promptTokens")] public long PromptTokens { get; set; }
    [JsonProperty("cachedTokens")] public long CachedTokens { get; set; }
    [JsonProperty("completionTokens")] public long CompletionTokens { get; set; }
    [JsonProperty("toolCalls")] public int ToolCalls { get; set; }
    [JsonProperty("toolFailures")] public int ToolFailures { get; set; }
    [JsonProperty("failuresByTool")] public Dictionary<string, int> FailuresByTool { get; set; } = new();
    [JsonProperty("verifierRefusals")] public int VerifierRefusals { get; set; }
    [JsonProperty("textNudges")] public int TextNudges { get; set; }
    /// <summary>The run ended asking Klives (ask_klives or a held action).</summary>
    [JsonProperty("asked")] public bool Asked { get; set; }
    /// <summary>The run came within an hour of an unfinished one in the same conversation: Klives pushing again.</summary>
    [JsonProperty("pushed")] public bool Pushed { get; set; }
    [JsonProperty("suite", NullValueHandling = NullValueHandling.Ignore)] public string? Suite { get; set; }
}

/// <summary>
/// Every v2 run's outcome and cost, appended to a journal (KliveAgent/Goals/goals.jsonl) and summed by
/// <c>GET /kliveagent/stats/goals</c>: done rate, the pushes Klives needed, wall time, steps, cache rate, tool
/// failures, verifier refusals and asks. The audit that led to v2 had to rebuild these from 60 transcripts by hand.
/// </summary>
internal sealed class V2GoalJournal
{
    private readonly string path;
    private readonly object gate = new();
    private readonly List<V2GoalRecord> records = new();
    private long consumedBytes;

    public V2GoalJournal(string? path = null)
    {
        this.path = path ?? Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentDirectory), "Goals", "goals.jsonl");
    }

    public void Append(V2GoalRecord record)
    {
        lock (gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            CatchUpLocked();
            string line = JsonConvert.SerializeObject(record, Formatting.None) + "\n";
            File.AppendAllText(path, line);
            consumedBytes += System.Text.Encoding.UTF8.GetByteCount(line);
            records.Add(record);
        }
    }

    public List<V2GoalRecord> Since(DateTime sinceUtc)
    {
        lock (gate)
        {
            CatchUpLocked();
            return records.Where(r => r.AtUtc >= sinceUtc).ToList();
        }
    }

    /// <summary>The newest record of a conversation, if any.</summary>
    public V2GoalRecord? LastFor(string conversationId)
    {
        lock (gate)
        {
            CatchUpLocked();
            for (int i = records.Count - 1; i >= 0; i--)
                if (string.Equals(records[i].ConversationId, conversationId, StringComparison.OrdinalIgnoreCase)) return records[i];
            return null;
        }
    }

    private void CatchUpLocked()
    {
        if (!File.Exists(path)) return;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length < consumedBytes) { records.Clear(); consumedBytes = 0; }   // replaced: read it again
        if (stream.Length == consumedBytes) return;
        stream.Seek(consumedBytes, SeekOrigin.Begin);
        using var reader = new StreamReader(stream);
        string rest = reader.ReadToEnd();
        int lastNewline = rest.LastIndexOf('\n');
        if (lastNewline < 0) return;   // only a partial line so far
        foreach (string line in rest[..lastNewline].Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try { if (JsonConvert.DeserializeObject<V2GoalRecord>(line) is { } record) records.Add(record); }
            catch (JsonException) { /* a torn or foreign line is skipped */ }
        }
        consumedBytes += System.Text.Encoding.UTF8.GetByteCount(rest[..(lastNewline + 1)]);
    }

    /// <summary>The record of one finished run.</summary>
    internal static V2GoalRecord RecordOf(string conversationId, string request, V2RunState state, bool goal, bool background, long wallMs,
        V2GoalRecord? previousInConversation, DateTime nowUtc, string? suite = null)
    {
        var failures = state.Calls.Where(c => !c.Success && c.FailureKind != "held").ToList();
        string firstWords = (request ?? "").Trim().Replace('\n', ' ');
        if (firstWords.Length > 160) firstWords = firstWords[..160] + "…";
        return new V2GoalRecord
        {
            AtUtc = nowUtc,
            ConversationId = conversationId,
            Request = firstWords,
            Goal = goal,
            Background = background,
            Outcome = state.Outcome ?? "partial",
            WallMs = wallMs,
            Steps = state.Steps,
            PromptTokens = state.PromptTokens,
            CachedTokens = state.CachedTokens,
            CompletionTokens = state.CompletionTokens,
            ToolCalls = state.Calls.Count,
            ToolFailures = failures.Count,
            FailuresByTool = failures.GroupBy(c => ToolOf(c.Code)).ToDictionary(g => g.Key, g => g.Count()),
            VerifierRefusals = state.VerifierRefusals,
            TextNudges = state.TextOnlyNudges,
            Asked = state.Outcome == "needs_you",
            Pushed = previousInConversation != null && previousInConversation.Outcome != "done"
                     && nowUtc - previousInConversation.AtUtc - TimeSpan.FromMilliseconds(wallMs) < TimeSpan.FromHours(1),
            Suite = suite,
        };
    }

    /// <summary>A call's tool from its record line ("call_route GET /x" → call_route; a script's code → run_csharp).</summary>
    private static string ToolOf(string? code)
    {
        string first = (code ?? "").TrimStart().Split(' ', 2)[0];
        return V2Tools.Definitions.Any(t => t.function.name == first) ? first : V2Tools.RunCSharp;
    }

    private static double? Percentile(List<double> sorted, double p) =>
        sorted.Count == 0 ? null : sorted[Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1)];

    /// <summary>The goal metrics over a window: what the switch from v1 is judged on.</summary>
    internal static object BuildStats(IReadOnlyList<V2GoalRecord> all, int days, int recent = 50)
    {
        var goals = all.Where(r => r.Goal).ToList();
        var done = goals.Where(r => r.Outcome == "done").ToList();
        var doneSeconds = done.Select(r => r.WallMs / 1000.0).OrderBy(x => x).ToList();
        var steps = goals.Select(r => (double)r.Steps).OrderBy(x => x).ToList();
        long prompt = all.Sum(r => r.PromptTokens), cached = all.Sum(r => r.CachedTokens);
        int calls = all.Sum(r => r.ToolCalls), failures = all.Sum(r => r.ToolFailures);
        return new
        {
            days,
            runs = all.Count,
            goals = goals.Count,
            chats = all.Count - goals.Count,
            outcomes = goals.GroupBy(r => r.Outcome).OrderByDescending(g => g.Count()).ToDictionary(g => g.Key, g => g.Count()),
            doneRate = goals.Count == 0 ? (double?)null : Math.Round((double)done.Count / goals.Count, 3),
            doneWithoutPush = goals.Count == 0 ? (double?)null : Math.Round((double)done.Count(r => !r.Pushed) / goals.Count, 3),
            pushes = all.Count(r => r.Pushed),
            asked = all.Count(r => r.Asked),
            doneSeconds = new { median = Percentile(doneSeconds, 0.5), p90 = Percentile(doneSeconds, 0.9), max = doneSeconds.Count > 0 ? doneSeconds[^1] : (double?)null },
            stepsPerGoal = new { median = Percentile(steps, 0.5), p90 = Percentile(steps, 0.9) },
            cacheRate = prompt == 0 ? (double?)null : Math.Round((double)cached / prompt, 3),
            tokens = new { prompt, cached, completion = all.Sum(r => r.CompletionTokens) },
            toolCalls = calls,
            toolFailureRate = calls == 0 ? (double?)null : Math.Round((double)failures / calls, 3),
            failuresByTool = all.SelectMany(r => r.FailuresByTool).GroupBy(kv => kv.Key).OrderByDescending(g => g.Sum(kv => kv.Value))
                .ToDictionary(g => g.Key, g => g.Sum(kv => kv.Value)),
            verifierRefusals = all.Sum(r => r.VerifierRefusals),
            textNudges = all.Sum(r => r.TextNudges),
            recent = all.OrderByDescending(r => r.AtUtc).Take(recent).Select(r => new
            {
                atUtc = r.AtUtc, conversationId = r.ConversationId, request = r.Request, goal = r.Goal, outcome = r.Outcome, seconds = Math.Round(r.WallMs / 1000.0, 1),
                steps = r.Steps, toolCalls = r.ToolCalls, toolFailures = r.ToolFailures, pushed = r.Pushed, suite = r.Suite,
                cacheRate = r.PromptTokens == 0 ? (double?)null : Math.Round((double)r.CachedTokens / r.PromptTokens, 3),
            }),
        };
    }
}
