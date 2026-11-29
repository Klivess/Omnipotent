using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>What a request is: talk, or a goal with a checkable end.</summary>
internal sealed record V2Intake(bool IsGoal, string? DoneWhen, bool FromModel);

/// <summary>The verifier's answer on a finish(done).</summary>
internal sealed record V2Verdict(bool Done, string? Missing);

/// <summary>
/// Two small model calls around a run. The intake (in parallel with the first step, so it adds no wait) says
/// whether a message is talk or a goal and what "done" means for it; the verifier reads a finish(done) against
/// that and the cited results. v1 had neither: a reply counted as the end, so "I'll check that next" ended runs,
/// and "Done!" was believed when the upload had never been called.
/// </summary>
internal static class V2Judge
{
    private const string IntakeSystem = """
You sort messages sent to an agent that runs Klives's server. Reply with one JSON object and nothing else:
{"kind": "chat" or "goal", "doneWhen": "..."}
goal = anything that needs looking something up or doing something: a question about the server, a service, data, a person or the world; an action; a fix; a check.
chat = greetings, thanks, feelings, opinions, small talk, questions about the agent itself that need no lookup.
doneWhen (goal only): one or two short sentences saying what must be true, or what must be answered, when the goal is done. Concrete and checkable.
""";

    private const string VerifySystem = """
You check whether an agent really finished a request. You see the request, what "done" means, the agent's summary, its plan and the results it cites.
Reply with one JSON object and nothing else: {"done": true or false, "missing": "..."}
done = the cited results show the request is done or answered, and the summary matches them.
If not, missing = the one most important thing still not done or not shown, in one sentence.
Be strict about claims the results don't show. Don't ask for more than the request asked.
""";

    private static readonly Regex Chatty = new(@"^\s*(hi|hey|hello|yo|sup|thanks|thank you|thx|ty|ok|okay|cool|nice|lol|haha|gm|gn|good (morning|night|evening)|how are you|how's it going|bye)\b[\s!?.]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Without the model: a short greeting or thanks is chat, anything else a goal.</summary>
    internal static V2Intake Heuristic(string message) =>
        Chatty.IsMatch(message ?? "") ? new V2Intake(false, null, false) : new V2Intake(true, null, false);

    internal static JObject? ParseJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = Regex.Match(text, @"\{[\s\S]*\}");
        if (!match.Success) return null;
        try { return JObject.Parse(match.Value); }
        catch (Newtonsoft.Json.JsonException) { return null; }
    }

    public static async Task<V2Intake> ClassifyAsync(KliveLLM.KliveLLM llm, string message, string? previous, bool background, CancellationToken cancellationToken)
    {
        if (background) return new V2Intake(true, null, false);
        var fallback = Heuristic(message);
        try
        {
            string prompt = (string.IsNullOrWhiteSpace(previous) ? "" : "Earlier message (context only): " + Clip(previous, 400) + "\n\n") + "Message: " + Clip(message, 4000);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            var response = await llm.QueryLLM(prompt, maxTokensOverride: 300, systemPrompt: IntakeSystem, cancellationToken: limit.Token,
                thinkingOverride: "low", caller: KliveLLM.LlmConsumerCatalog.Callers.KliveAgentChat);
            var json = response.Success ? ParseJson(response.Response) : null;
            if (json == null) return fallback;
            bool goal = !string.Equals((string?)json["kind"], "chat", StringComparison.OrdinalIgnoreCase);
            string? doneWhen = (string?)json["doneWhen"];
            return new V2Intake(goal, goal && !string.IsNullOrWhiteSpace(doneWhen) ? doneWhen.Trim() : null, true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return fallback;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return fallback;
        }
    }

    public static async Task<V2Verdict> VerifyAsync(KliveLLM.KliveLLM llm, string request, string? doneWhen, string summary, string plan,
        IEnumerable<string> citedViews, CancellationToken cancellationToken)
    {
        try
        {
            var prompt = new System.Text.StringBuilder();
            prompt.AppendLine("REQUEST:").AppendLine(Clip(request, 3000)).AppendLine();
            if (!string.IsNullOrWhiteSpace(doneWhen)) prompt.AppendLine("DONE MEANS:").AppendLine(doneWhen).AppendLine();
            if (!string.IsNullOrWhiteSpace(plan)) prompt.AppendLine("PLAN:").AppendLine(Clip(plan, 1500)).AppendLine();
            prompt.AppendLine("AGENT'S SUMMARY:").AppendLine(Clip(summary, 3000)).AppendLine();
            prompt.AppendLine("CITED RESULTS:");
            int n = 0;
            foreach (string view in citedViews.Take(5)) prompt.AppendLine($"--- {++n} ---").AppendLine(Clip(view, 1800));
            if (n == 0) prompt.AppendLine("(none cited)");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            var response = await llm.QueryLLM(prompt.ToString(), maxTokensOverride: 300, systemPrompt: VerifySystem, cancellationToken: limit.Token,
                thinkingOverride: "low", caller: KliveLLM.LlmConsumerCatalog.Callers.KliveAgentChat);
            var json = response.Success ? ParseJson(response.Response) : null;
            if (json == null) return new V2Verdict(true, null);
            bool done = json["done"]?.Type == JTokenType.Boolean ? (bool)json["done"]! : true;
            return new V2Verdict(done, done ? null : (string?)json["missing"]);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A verifier that can't answer never blocks a run: the agent's own finish stands.
            return new V2Verdict(true, null);
        }
    }

    private static string Clip(string? text, int max) => string.IsNullOrEmpty(text) ? "" : text.Length <= max ? text : text[..max] + "…";
}
