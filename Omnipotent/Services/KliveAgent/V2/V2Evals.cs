using System.Diagnostics;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAgent.Models;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>One goal of the suite; <see cref="Expect"/> is an optional regex the reply must match.</summary>
internal sealed record V2EvalGoal(string Text, string? Expect = null);

internal sealed class V2EvalResult
{
    [JsonProperty("goal")] public string Goal { get; set; } = "";
    [JsonProperty("conversationId")] public string ConversationId { get; set; } = "";
    [JsonProperty("outcome")] public string Outcome { get; set; } = "";
    [JsonProperty("success")] public bool Success { get; set; }
    [JsonProperty("seconds")] public double Seconds { get; set; }
    [JsonProperty("steps")] public int Steps { get; set; }
    [JsonProperty("toolCalls")] public int ToolCalls { get; set; }
    [JsonProperty("toolFailures")] public int ToolFailures { get; set; }
    [JsonProperty("promptTokens")] public int PromptTokens { get; set; }
    /// <summary>The reply ends on a question: what the audit counted as "asks instead of acting".</summary>
    [JsonProperty("endsAsking")] public bool EndsAsking { get; set; }
    [JsonProperty("expectMatched", NullValueHandling = NullValueHandling.Ignore)] public bool? ExpectMatched { get; set; }
    [JsonProperty("reply")] public string Reply { get; set; } = "";
}

internal sealed class V2EvalRun
{
    [JsonProperty("id")] public string Id { get; set; } = "";
    [JsonProperty("engine")] public string Engine { get; set; } = "v2";
    [JsonProperty("status")] public string Status { get; set; } = "running";
    [JsonProperty("startedUtc")] public DateTime StartedUtc { get; set; }
    [JsonProperty("finishedUtc")] public DateTime? FinishedUtc { get; set; }
    [JsonProperty("goals")] public List<string> Goals { get; set; } = new();
    [JsonProperty("results")] public List<V2EvalResult> Results { get; set; } = new();

    /// <summary>A copy no later goal changes (finished results are never edited, so they are shared).</summary>
    internal V2EvalRun Copy()
    {
        var copy = (V2EvalRun)MemberwiseClone();
        copy.Goals = new List<string>(Goals);
        copy.Results = new List<V2EvalResult>(Results);
        return copy;
    }

    public object Summary()
    {
        var seconds = Results.Select(r => r.Seconds).OrderBy(x => x).ToList();
        return new
        {
            id = Id, engine = Engine, status = Status, startedUtc = StartedUtc, finishedUtc = FinishedUtc,
            goals = Goals.Count, finished = Results.Count,
            done = Results.Count(r => r.Outcome == "done" || r.Outcome == "completed"),
            endsAsking = Results.Count(r => r.EndsAsking),
            expectFailed = Results.Count(r => r.ExpectMatched == false),
            medianSeconds = seconds.Count == 0 ? (double?)null : seconds[seconds.Count / 2],
            totalPromptTokens = Results.Sum(r => r.PromptTokens),
        };
    }
}

/// <summary>
/// The goal suite (plan section 10): real goals from the 29 Nov audit, each run as a fresh conversation pinned
/// to one engine, with outcome, time, steps, tool failures and whether the reply ends on a question. The
/// default suite only reads (nothing here sends, joins, posts or deletes); goals that act are passed in by
/// Klives. One suite runs at a time, goals one after another; Stop lets the goal in progress finish.
/// </summary>
internal sealed class V2Evals
{
    private readonly KliveAgent agent;
    private readonly object gate = new();
    private readonly string directory;
    private V2EvalRun? current;
    private CancellationTokenSource? stop;

    public V2Evals(KliveAgent agent, string? directory = null)
    {
        this.agent = agent;
        this.directory = directory ?? Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentDirectory), "Evals");
    }

    internal static readonly V2EvalGoal[] ReadOnlySuite =
    {
        new("How many strategies are deployed on OmniTrader right now?", @"\d"),
        new("How is OmniTrader doing today?"),
        new("How long has KliveBot been up, and how long have you been up?", @"\d"),
        new("Do you have a PowerShell tool? Run something with it to show me."),
        new("Check why Alpha Lab is offline and tell me."),
        new("What was my last workout?"),
        new("What is the most used custom emoji in the Hypixel discord server?"),
        new("Read my CV in KliveCloud and tell me what you think of it."),
        new("Why is the C drive nearly full? Give me a breakdown of what is using the space.", @"GB"),
    };

    /// <summary>The newest suite as it stands now: a copy, since the live one gains results while a route writes it out.</summary>
    public V2EvalRun? Current { get { lock (gate) return current?.Copy(); } }

    /// <summary>Starts a suite, or returns the one already running.</summary>
    public V2EvalRun Start(string engine, IReadOnlyList<V2EvalGoal>? goals = null)
    {
        lock (gate)
        {
            if (current is { Status: "running" }) return current.Copy();
            var list = (goals is { Count: > 0 } ? goals : ReadOnlySuite).ToList();
            var run = new V2EvalRun
            {
                Id = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{engine}",
                Engine = engine,
                StartedUtc = DateTime.UtcNow,
                Goals = list.Select(g => g.Text).ToList(),
            };
            current = run;
            stop = new CancellationTokenSource();
            var token = stop.Token;
            Save(run);
            _ = Task.Run(() => RunAsync(run, list, token));
            return run.Copy();
        }
    }

    public bool Stop()
    {
        lock (gate)
        {
            if (current is not { Status: "running" } || stop == null) return false;
            stop.Cancel();
            return true;
        }
    }

    private async Task RunAsync(V2EvalRun run, List<V2EvalGoal> goals, CancellationToken token)
    {
        foreach (var goal in goals)
        {
            if (token.IsCancellationRequested) break;
            string conversationId = agent.CreateConversation(run.Engine);
            agent.V2.SuiteByConversation[conversationId] = run.Id;
            var timer = Stopwatch.StartNew();
            AgentChatResponse response;
            try
            {
                response = await agent.RunDurableAsync(goal.Text, conversationId, "Klives", background: false);
            }
            catch (Exception ex)
            {
                response = new AgentChatResponse { Success = false, Outcome = "failed", Response = ex.Message };
            }
            Record(run, ResultOf(goal, conversationId, response, timer.Elapsed));
        }
        lock (gate)
        {
            run.Status = token.IsCancellationRequested ? "stopped" : "done";
            run.FinishedUtc = DateTime.UtcNow;
        }
        Save(run);
    }

    private void Record(V2EvalRun run, V2EvalResult result)
    {
        lock (gate) run.Results.Add(result);
        Save(run);
    }

    /// <summary>Test seam: a running suite without an agent behind it, and what adds a finished goal to it.</summary>
    internal Action<V2EvalResult> StartForTest(V2EvalRun run)
    {
        lock (gate) current = run;
        return result => Record(run, result);
    }

    internal static V2EvalResult ResultOf(V2EvalGoal goal, string conversationId, AgentChatResponse response, TimeSpan elapsed)
    {
        string reply = (response.Response ?? "").Trim();
        bool? matched = null;
        if (!string.IsNullOrWhiteSpace(goal.Expect))
        {
            try { matched = Regex.IsMatch(reply, goal.Expect, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)); }
            catch (ArgumentException) { matched = null; }
            catch (RegexMatchTimeoutException) { matched = false; }
        }
        var scripts = response.ScriptsExecuted ?? new List<AgentScriptResult>();
        return new V2EvalResult
        {
            Goal = goal.Text,
            ConversationId = conversationId,
            Outcome = response.Outcome ?? (response.Success ? "completed" : "failed"),
            Success = response.Success,
            Seconds = Math.Round(elapsed.TotalSeconds, 1),
            Steps = response.Iterations,
            ToolCalls = scripts.Count,
            ToolFailures = scripts.Count(s => !s.Success),
            PromptTokens = response.PromptTokens,
            EndsAsking = reply.TrimEnd('*', '_', ' ', '\n', ')').EndsWith('?'),
            ExpectMatched = matched,
            Reply = reply.Length > 1500 ? reply[..1500] + "…" : reply,
        };
    }

    private void Save(V2EvalRun run)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string json;
            lock (gate) json = JsonConvert.SerializeObject(run, Formatting.Indented);
            string file = Path.Combine(directory, run.Id + ".json");
            File.WriteAllText(file + ".tmp", json);
            File.Move(file + ".tmp", file, overwrite: true);
        }
        catch { /* the in-memory run still answers the route */ }
    }

    /// <summary>The newest suites, or one by id.</summary>
    public IReadOnlyList<V2EvalRun> Recent(int max = 10)
    {
        var runs = new List<V2EvalRun>();
        if (Directory.Exists(directory))
            foreach (string file in Directory.EnumerateFiles(directory, "*.json").OrderByDescending(f => f, StringComparer.Ordinal).Take(max))
                try { if (JsonConvert.DeserializeObject<V2EvalRun>(File.ReadAllText(file)) is { } run) runs.Add(run); }
                catch { }
        var live = Current;
        if (live != null)
        {
            runs.RemoveAll(r => r.Id == live.Id);
            runs.Insert(0, live);
        }
        return runs;
    }

    public V2EvalRun? Get(string id)
    {
        if (Current is { } live && live.Id == id) return live;
        if (!Regex.IsMatch(id ?? "", @"^[0-9A-Za-z\-]{1,64}$")) return null;
        string file = Path.Combine(directory, id + ".json");
        try { return File.Exists(file) ? JsonConvert.DeserializeObject<V2EvalRun>(File.ReadAllText(file)) : null; }
        catch { return null; }
    }
}
