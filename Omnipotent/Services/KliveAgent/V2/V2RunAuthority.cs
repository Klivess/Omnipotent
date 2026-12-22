using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.ServiceTools;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>What waits for Klives's yes: the exact call the policy held, or (no tool) a question the agent asked
/// him, whose reason is one of <see cref="ActionPolicy.AskReasons"/>.</summary>
internal sealed record HeldAction(string? Tool, string Args, string Reason);

/// <summary>
/// Whose words approve a run's actions, and what a "yes" allows.
///
/// Only what Klives typed for this run counts as asking. A service's brief can carry text strangers wrote (the
/// Alpha Lab's embeds paper abstracts), and a "delete" from two messages back is not a request now. A scheduled
/// task's instruction does count: it is what he asked to have done later, and schedule_task only takes a delete,
/// payment or message his request asked for. KliveAgent worded it, so <see cref="ScheduledRequestReader"/> reads it.
///
/// A yes to a held action allows that one call once, not its whole category for the rest of the run. In a run
/// nobody is waiting on, a held action is refused with its reason and the run carries on.
/// </summary>
internal sealed class V2RunAuthority
{
    internal const string AlphaLab = "OmniTrader Alpha Lab";
    private const string Scheduler = "Scheduler", Continuation = "System";

    private readonly Func<string?, bool> isKlives;
    private readonly Action<HeldAction> hold;
    private readonly bool background;
    private readonly object gate = new();
    private readonly AsyncLocal<string?> granted = new();
    private string request;
    private bool klivesIsHere;
    private HeldAction? approvedCall;
    private bool pointedAtApproval;
    private string? approvedQuestion, approvedKind, approvedKindWords;

    public V2RunAuthority(AgentConversation? conversation, string message, string? sender, bool background,
        Func<string?, bool> isKlives, Action<HeldAction> hold)
    {
        this.isKlives = isKlives;
        this.hold = hold;
        this.background = background;
        var asked = AskedBy(conversation, message, sender);
        request = string.Join("\n", asked.Where(m => m.Sender == Scheduler || isKlives(m.Sender)).Select(m => m.Sender == Scheduler ? Scheduled(m.Text) : m.Text));
        klivesIsHere = isKlives(sender);
        ResearchOnly = asked.Count > 0 && asked.All(m => string.Equals(m.Sender, AlphaLab, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A run the Alpha Lab started to read papers: the web and OmniTrader's research tools, nothing that
    /// reaches the host, code, Klives's own routes, memory or another service.</summary>
    public bool ResearchOnly { get; }

    /// <summary>What the policy reads as asked for: the request, and inside an approved call the words that allow it.</summary>
    public string Goal
    {
        get
        {
            string words;
            lock (gate) words = request;
            return granted.Value is { } approved ? words + "\n" + approved : words;
        }
    }

    /// <summary>A scheduled instruction, under the words that allow what it tells the run to do.</summary>
    private static string Scheduled(string instruction)
    {
        var (delete, spend, message) = ScheduledRequestReader.Read(instruction);
        return string.Concat(new[] { (delete, "delete"), (spend, "spend"), (message, "message_unnamed") }.Where(k => k.Item1).Select(k => WordsFor[k.Item2] + "\n")) + instruction;
    }

    /// <summary>The messages a run answers: its own, or for a restart's continuation those of the run it continues.</summary>
    private static List<(string? Sender, string Text)> AskedBy(AgentConversation? conversation, string message, string? sender)
    {
        if (!string.Equals(sender, Continuation, StringComparison.OrdinalIgnoreCase)) return new() { (sender, message ?? "") };
        List<AgentMessage> earlier;
        if (conversation == null) return new();
        lock (conversation.SyncRoot)
            earlier = (conversation.Messages ?? new List<AgentMessage>())
                .Where(m => m.Role == AgentMessageRole.User && !string.Equals(m.SenderName, Continuation, StringComparison.OrdinalIgnoreCase)).ToList();
        if (earlier.Count == 0) return new();
        var last = earlier[^1];
        return (string.IsNullOrEmpty(last.RequestId) ? new List<AgentMessage> { last } : earlier.Where(m => m.RequestId == last.RequestId))
            .Select(m => ((string?)m.SenderName, m.Content ?? "")).ToList();
    }

    // ── A yes ──

    private const string Yes = @"(?:yes|yep|yeah|yup|ya|y|ok|okay|k|sure|go|go ahead|do it|do that|approved?|confirm(?:ed)?|fine|alright|please|please do|of course|absolutely|definitely|that'?s (?:fine|ok|okay)|go for it"
        + @"|(?:delete|remove|clear|wipe|send|post|buy|sell|place|pay|run|do) (?:it|them|that|those|this|these|the (?:order|trade|message|email|files?)))";
    private static readonly Regex YesClause = new($@"^\s*{Yes}(?:\s+{Yes}|\s+(?:then|mate|bro|dude|man|now|thanks|thank you))*\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Hedge = new(@"\b(?:no|not|nope|dont|cant|never|stop|cancel|wait|hold (?:on|off)|but|except|unless|only|instead|if|first|later)\b|n['’]t\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Whether a message is a plain yes (it starts with one, and nothing in it takes that back), and what
    /// else it asks for. "ok, don't delete it" and "ok what's next" are not.</summary>
    internal static (bool Approves, string Other) ReadYes(string? message)
    {
        string text = message ?? "";
        if (Hedge.IsMatch(text)) return (false, text);
        var clauses = Regex.Split(text, @"(?<=[,.!;\n])");
        int yes = 0;
        while (yes < clauses.Length && (YesClause.IsMatch(clauses[yes].TrimEnd(',', '.', '!', ';', '\n', '\r', ' ')) || (yes > 0 && clauses[yes].Trim().Length == 0))) yes++;
        return yes == 0 ? (false, text) : (true, string.Concat(clauses.Skip(yes)));
    }

    /// <summary>
    /// A message of this run (its first, or one sent while it works). Returns what to tell the model when it is
    /// Klives's yes to the action in <paramref name="held"/>; what the yes doesn't cover is asked for as usual.
    /// </summary>
    public string? Hear(string? sender, string message, HeldAction? held, bool first = false)
    {
        bool his = isKlives(sender);
        lock (gate)
        {
            if (!his) return null;
            klivesIsHere = true;
            var (approves, rest) = held == null ? (false, message) : ReadYes(message);
            // "yes, delete it" approves the held delete; read as a request it would allow every other one too.
            if (first) request = rest;
            else request += "\n" + rest;
            if (!approves || held == null) return null;
            if (held.Tool == null)
            {
                if (!WordsFor.ContainsKey(held.Reason)) return null;   // a code or a human check: his answer is the thing itself
                approvedQuestion = held.Reason;
                return "[Klives said yes to your question. Do that action now, as one call; it is approved for that action only.]";
            }
            approvedCall = held;
            return $"[Klives approved this one call, once: {held.Tool} {(held.Args.Length <= MaxShownArgs ? held.Args : held.Args[..500] + "… (cut here)")}\n"
                + (held.Args.Length <= MaxShownArgs ? "Make exactly that call now." : $"Call {held.Tool} with {{\"approved\":true}} and no other argument to run it exactly as he approved it.") + "]";
        }
    }

    private const int MaxShownArgs = 6_000;

    // ── Calls ──

    private static readonly Dictionary<string, string> WordsFor = new(StringComparer.Ordinal)
    {
        ["delete"] = "delete it", ["spend"] = "buy it", ["message_unnamed"] = "message them",
    };

    private static string? CategoryOf(string reason) =>
        reason.Contains("delet", StringComparison.OrdinalIgnoreCase) || reason.Contains("undone", StringComparison.OrdinalIgnoreCase) ? "delete"
        : reason.Contains("money", StringComparison.OrdinalIgnoreCase) ? "spend"
        : reason.Contains("message", StringComparison.OrdinalIgnoreCase) ? "message_unnamed"
        : null;

    /// <summary>Runs one tool call under this run's authority.</summary>
    public async Task<ToolOutcome> RunAsync(string tool, string? args, Func<string, string?, Task<ToolOutcome>> run)
    {
        if (ResearchOnly && ResearchRefusal(tool, args) is { } why)
            return new ToolOutcome(false, $"Not run: {why}. This run reads papers for the Alpha Lab, so it has the web and OmniTrader's research tools only. "
                + "Carry on with those and say in your summary what you could not do.", 0);

        string? words = null;
        lock (gate)
        {
            if (approvedCall is { } approved && approved.Tool == tool && (Same(approved.Args, args) || V2Loop.Args(args)["approved"]?.ToString() is "True" or "true"))
            {
                args = approved.Args;
                approvedCall = null;
                words = string.Join("\n", WordsFor.Values);
            }
            else if (approvedKind != null && approvedKind == KindOf(tool, args)) words = approvedKindWords;
        }
        var outcome = await AsAsync(words, tool, args, run);
        if (outcome.HeldReason is not { } reason) return outcome;

        lock (gate)
        {
            // A near copy of the approved call would only ask him the same thing again.
            if (approvedCall is { } waiting && waiting.Tool == tool && !pointedAtApproval)
            {
                pointedAtApproval = true;
                return outcome with { HeldReason = null, Text = $"Not run: this isn't the exact call Klives approved. Call {tool} with {{\"approved\":true}} and no other argument to run that one." };
            }
        }

        // A held call did not run, so a yes to the agent's own question can be spent on it here.
        string? category = CategoryOf(reason);
        lock (gate)
        {
            words = null;
            if (approvedQuestion != null && approvedQuestion == category)
            {
                approvedQuestion = null;
                words = WordsFor[category];
                // The same route or operation again is the same action on the next item; a script or command is not.
                approvedKind = KindOf(tool, args);
                approvedKindWords = words;
            }
        }
        if (words != null)
        {
            outcome = await AsAsync(words, tool, args, run);
            if (outcome.HeldReason == null) return outcome;
            reason = outcome.HeldReason;
        }

        bool waits;
        lock (gate) waits = klivesIsHere && !background;
        if (waits)
        {
            hold(new HeldAction(tool, args ?? "{}", reason));
            return outcome;
        }
        return outcome with
        {
            HeldReason = null,
            Text = $"Not run: {reason}. Nobody is waiting on this run to approve it: do the rest of the request without it, and say in your summary if it still needs doing.",
        };
    }

    private async Task<ToolOutcome> AsAsync(string? words, string tool, string? args, Func<string, string?, Task<ToolOutcome>> run)
    {
        granted.Value = words;   // flows into this call only: a call the loop stopped waiting for keeps its own
        return await run(tool, args);
    }

    private static string? KindOf(string tool, string? args)
    {
        var a = V2Loop.Args(args);
        return tool switch
        {
            V2Tools.CallRoute => $"{a["method"]} {a["path"]}".Trim().ToLowerInvariant(),
            V2Tools.ServiceOp => $"{a["service"]}.{a["op"]}".Trim().ToLowerInvariant(),
            _ => null,
        };
    }

    /// <summary>The same call: equal arguments whatever their order, line endings or time limit.</summary>
    private static bool Same(string? left, string? right) => Canonical(V2Loop.Args(left)) == Canonical(V2Loop.Args(right));

    private static string Canonical(JObject args)
    {
        args.Remove("timeoutSeconds");
        return Sorted(args).ToString(Formatting.None);
    }

    private static JToken Sorted(JToken token) => token switch
    {
        JObject o => new JObject(o.Properties().OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => new JProperty(p.Name, Sorted(p.Value)))),
        JArray a => new JArray(a.Select(Sorted)),
        JValue { Type: JTokenType.String } v => new JValue(((string)v!).Replace("\r\n", "\n").Trim()),
        _ => token.DeepClone(),
    };

    // ── Research runs ──

    private static readonly HashSet<string> ResearchTools = new(StringComparer.Ordinal) { "omnitrader_research", "omnitrader_studio", "omnitrader_lab", "omnitrader_data" };

    private static string? ResearchRefusal(string tool, string? argsJson)
    {
        var a = V2Loop.Args(argsJson);
        string Arg(string name) => a[name] is { Type: JTokenType.String } value ? ((string)value!).Trim() : "";
        switch (tool)
        {
            case V2Tools.Web or V2Tools.ReadResult:
                return null;
            case V2Tools.Describe:
                return Arg("id").StartsWith("op:omnitrader_", StringComparison.OrdinalIgnoreCase) ? null : "only op:omnitrader_* can be described";
            case V2Tools.AgentTool:
                return Arg("name") == "read_knowledge_doc" && a["args"] is JObject doc && ((string?)(doc["docId"] ?? doc["id"]) ?? "").StartsWith("web:", StringComparison.OrdinalIgnoreCase)
                    ? null : "of agent_tool's helpers only read_knowledge_doc for a fetched page (\"web:\" ids) is available";
            case V2Tools.ServiceOp:
                var registry = OmniToolRegistry.Shared;
                var operation = registry.IsServiceTool(Arg("service")) ? registry.FindOnTool(Arg("service"), Arg("op")) : registry.FindOnService(Arg("service"), Arg("op"));
                if (operation == null) return "that operation does not exist";
                return ResearchTools.Contains(operation.ToolName) && !operation.Destructive && !(operation.Mutating && operation.ToolName == "omnitrader_data")
                    ? null : $"{operation.ToolName} op={operation.Op} is not available";
            default:
                return $"{tool} is not available";
        }
    }
}
