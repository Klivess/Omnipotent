using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.ServiceTools;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>What waits for Klives's yes: the exact call the policy held, or (no tool) a question the agent asked
/// him, whose reason is one of <see cref="ActionPolicy.AskReasons"/> and whose args name the action where known.</summary>
internal sealed record HeldAction(string? Tool, string Args, string Reason)
{
    /// <summary>The held action as the engine hearing his answer can use it: the exact call where that engine has the tool
    /// (the two have different ones), else a question about its kind that names the call.</summary>
    public HeldAction For(bool v2)
    {
        bool v2sTool = V2Tools.Definitions.Any(t => t.function.name == Tool);
        return Tool == null || v2sTool == v2 && (v2 || Args.Length <= V2RunAuthority.MaxShownArgs) ? this : AsQuestion();
    }

    private HeldAction AsQuestion() => new(null, $"{Tool} {(Args.Length <= 500 ? Args : Args[..500] + "… (cut here)")}", V2RunAuthority.CategoryOf(Reason) ?? Reason);
}

/// <summary>
/// What a run may do, and what a "yes" allows.
///
/// It goes by where the request came from. What Klives types in this run counts (<see cref="ActionWords.Typed"/>), older
/// messages, other people, services and anything fetched do not. A fired scheduled task may do what was stored on it when
/// it was made (<see cref="TaskGrants"/>), and its text is not read. A task a run schedules gets <see cref="TaskGrant"/>.
///
/// A yes to a held action allows that one call once, not its whole category for the rest of the run. In a run
/// nobody is waiting on, an action that was not asked for is skipped, the run carries on, and Klives gets one
/// notice afterwards of what was skipped.
/// </summary>
internal sealed class V2RunAuthority
{
    internal const string AlphaLab = "OmniTrader Alpha Lab";
    private const string Continuation = "System";

    private readonly Func<string?, bool> isKlives;
    private readonly Action<HeldAction> hold;
    private readonly bool background, firedTask;
    private readonly object gate = new();
    private readonly AsyncLocal<ActionKinds> granted = new();
    private readonly List<string> skipped = new();
    private readonly string about;
    private ActionKinds allowed;
    private bool klivesIsHere, klivesStarted, signsOff;
    private volatile bool readOutside;
    private ActionKinds recentWords;
    private HeldAction? approvedCall;
    private bool pointedAtApproval;
    private string? approvedQuestion, approvedKind;
    private ActionKinds approvedKindAllows;
    private HeldAction? heldNow;

    public V2RunAuthority(AgentConversation? conversation, string message, string? sender, bool background,
        Func<string?, bool> isKlives, Action<HeldAction> hold, AgentScheduledTask? task = null, bool researchOnly = false)
    {
        this.isKlives = isKlives;
        this.hold = hold;
        this.background = background;
        firedTask = task != null;
        about = task?.Instruction ?? message ?? "";
        var asked = AskedBy(conversation, message ?? "", sender);
        if (task != null) allowed = TaskGrants.Of(task);
        else foreach (var (_, text) in asked.Where(m => isKlives(m.Sender))) allowed |= ActionWords.Typed(text);
        klivesIsHere = task == null && isKlives(sender);
        klivesStarted = task == null && asked.Count > 0 && isKlives(asked[0].Sender);
        if (klivesStarted) recentWords = RecentWords(conversation, klivesIsHere ? message ?? "" : null);
        signsOff = task != null ? TaskGrants.Predates(task) : klivesStarted && !background;
        ResearchOnly = researchOnly || asked.Count > 0 && asked.All(m => string.Equals(m.Sender, AlphaLab, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A run the Alpha Lab started to read papers (<see cref="KliveAgentToolProfile.Research"/>): the web and OmniTrader's research tools, nothing that
    /// reaches the host, code, Klives's own routes, memory or another service.</summary>
    public bool ResearchOnly { get; }

    /// <summary>What the run may do.</summary>
    public ActionKinds Allowed { get { lock (gate) return allowed; } }

    /// <summary>Set once text other people may have written has reached the run (v2; a v1 run's globals know it).</summary>
    public bool ReadOutside { get => readOutside; set => readOutside = value; }

    /// <summary>
    /// What a task this run schedules may do later. Klives started the run and nothing but his words had reached it: he
    /// asked for the task, so everything. Once it has read outside text, the kinds his own recent messages name, because
    /// that text could have worded the task. A run someone else started passes on what it was given itself.
    /// </summary>
    public ActionKinds TaskGrant(bool readOutside) =>
        !klivesStarted ? Allowed : readOutside || ReadOutside ? Allowed | recentWords : ActionKinds.All;

    /// <summary>The kinds Klives's last three messages in the conversation name, with those of the question a plain yes
    /// of his answered. A later "don't" takes back what an earlier one named.</summary>
    /// <param name="now">His message this run answers, where the conversation may not hold it yet.</param>
    private ActionKinds RecentWords(AgentConversation? conversation, string? now)
    {
        var said = new List<(string Text, string? Before)>();
        string? reply = null;
        if (conversation != null)
            lock (conversation.SyncRoot)
                foreach (var m in conversation.Messages ?? new List<AgentMessage>())
                {
                    if (m.Role == AgentMessageRole.Agent) reply = m.Content;
                    else if (isKlives(m.SenderName) && !string.Equals(m.DeliveryStatus, "rejected", StringComparison.OrdinalIgnoreCase)) said.Add((m.Content ?? "", reply));
                }
        if (now != null && (said.Count == 0 || said[^1].Text != now)) said.Add((now, reply));
        var words = ActionKinds.None;
        foreach (var (text, before) in said.TakeLast(3))
            words = words & ~ActionWords.Banning(text) | ActionWords.Typed(text) | (ReadYes(text).Approves ? ActionWords.Proposed(before) : ActionKinds.None);
        return words;
    }

    /// <summary>Whether the run may answer what another service holds for Klives: he is in the run, or was in the one
    /// it continues after a restart, it was asked to, or it is a task saved before tasks stored this.</summary>
    public bool MaySignOff => signsOff || KlivesWaits || Allowed.HasFlag(ActionKinds.Approve);

    /// <summary>What a route is judged by: <see cref="AllowedNow"/>, and signing off where the run may.</summary>
    public ActionKinds PolicyKinds => MaySignOff ? AllowedNow | ActionKinds.Approve : AllowedNow;

    /// <summary>Whether Klives is waiting on this run, so that he can be asked. Otherwise what it was not given is skipped.</summary>
    public bool KlivesWaits { get { lock (gate) return klivesIsHere && !background; } }

    /// <summary>The engine's own tool for one route call, named to a script whose Route call is refused.</summary>
    public string RouteTool { get; init; } = V2Tools.CallRoute;

    /// <summary>For a script this run starts that outlives it: it may do what the run may, nobody waits on it, and what
    /// it skips is reported when it ends.</summary>
    public V2RunAuthority ForSpawnedScript(string description) =>
        new(null, description, null, background: true, isKlives, hold)
        {
            allowed = Allowed, klivesStarted = klivesStarted, recentWords = recentWords, signsOff = MaySignOff, readOutside = readOutside, RouteTool = RouteTool,
        };

    /// <summary>What the policy goes by: the same, and inside a call he said yes to, what that yes allows.</summary>
    public ActionKinds AllowedNow => Allowed | granted.Value;

    /// <summary>The messages a run answers: its own, or for a restart's continuation those of the run it continues.</summary>
    private static List<(string? Sender, string Text)> AskedBy(AgentConversation? conversation, string message, string? sender)
    {
        if (!string.Equals(sender, Continuation, StringComparison.OrdinalIgnoreCase)) return new() { (sender, message ?? "") };
        List<AgentMessage> said;
        if (conversation == null) return new();
        lock (conversation.SyncRoot)
            said = (conversation.Messages ?? new List<AgentMessage>()).Where(m => m.Role == AgentMessageRole.User).ToList();
        bool Continues(AgentMessage m) => string.Equals(m.SenderName, Continuation, StringComparison.OrdinalIgnoreCase);
        var continuations = said.Where(Continues).Select(m => m.RequestId).ToHashSet();
        var earlier = said.Where(m => !Continues(m)).ToList();
        if (earlier.Count == 0) return new();
        // What was said to a continuation that was cut off too belongs with the request before it.
        int from = earlier.Count - 1;
        while (from > 0 && earlier[from].RequestId is { Length: > 0 } id && (continuations.Contains(id) || earlier[from - 1].RequestId == id)) from--;
        return earlier.Skip(from).Select(m => ((string?)m.SenderName, m.Content ?? "")).ToList();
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
        bool his = isKlives(sender) && !(first && firedTask);   // the scheduler starts a fired task, whatever his profile is called
        lock (gate)
        {
            if (!his) return null;
            klivesIsHere = true;
            heldNow = null;   // his message answered it or dropped it
            var (approves, rest) = held == null ? (false, message) : ReadYes(message);
            // "yes, delete it" approves the held delete; read as a request it would allow every other one too.
            var asks = ActionWords.Typed(rest);
            allowed = first ? asks : allowed | asks;
            if (!approves || held == null) return null;
            if (held.Tool == null)
            {
                if (!KindsOf.ContainsKey(held.Reason)) return null;   // a code or a human check: his answer is the thing itself
                approvedQuestion = held.Reason;
                return $"[Klives said yes to your question{(held.Args.Length > 0 ? ", which was about: " + held.Args : "")}. Do that action now, as one call; it is approved for that action only.]";
            }
            approvedCall = held;
            pointedAtApproval = false;
            return $"[Klives approved this one call, once: {held.Tool} {(held.Args.Length <= MaxShownArgs ? held.Args : held.Args[..500] + "… (cut here)")}\n"
                + (held.Args.Length <= MaxShownArgs ? "Make exactly that call now." : $"Call {held.Tool} with {{\"approved\":true}} and no other argument to run it exactly as he approved it.") + "]";
        }
    }

    internal const int MaxShownArgs = 6_000;

    // ── Calls ──

    /// <summary>What a yes to each of <see cref="ActionPolicy.AskReasons"/> allows. Removing a task or memory is held as a delete.</summary>
    private static readonly Dictionary<string, ActionKinds> KindsOf = new(StringComparer.Ordinal)
    {
        ["delete"] = ActionKinds.Delete | ActionKinds.Cancel, ["spend"] = ActionKinds.Money, ["message_unnamed"] = ActionKinds.Message,
    };

    internal static string? CategoryOf(string reason) =>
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

        var approval = ActionKinds.None;
        lock (gate)
        {
            if (approvedCall is { } approved && approved.Tool == tool && (Same(approved.Args, args) || V2Loop.Args(args)["approved"]?.ToString() is "True" or "true"))
            {
                args = approved.Args;
                approvedCall = null;
                approval = ActionKinds.All;
            }
            else if (approvedKind != null && approvedKind == KindOf(tool, args)) approval = approvedKindAllows;
        }
        var outcome = await AsAsync(approval, tool, args, run);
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
            approval = ActionKinds.None;
            if (approvedQuestion != null && approvedQuestion == category)
            {
                approvedQuestion = null;
                approval = KindsOf[category!];
                // The same route or operation again is the same action on the next item; a script or command is not.
                approvedKind = KindOf(tool, args);
                approvedKindAllows = approval;
            }
        }
        if (approval != ActionKinds.None)
        {
            outcome = await AsAsync(approval, tool, args, run);
            if (outcome.HeldReason == null) return outcome;
            reason = outcome.HeldReason;
        }

        if (KlivesWaits)
        {
            hold(new HeldAction(tool, args ?? "{}", reason));
            return outcome;
        }
        return outcome with
        {
            HeldReason = null,
            Text = Skip(KliveAgentV2Engine.Describe(tool, args), reason),
        };
    }

    /// <summary>
    /// v1's check of a call Klives's request didn't ask for, in a conversation that keeps v2's holds: null when his
    /// yes covers it, else what to tell the model. Without him there to ask, the action is left out as usual.
    /// His yes to a held call covers that exact call, once. It is spent only when <paramref name="starts"/> (the
    /// call runs now), and then <see cref="InApprovedCall"/> holds for what the caller does next.
    /// </summary>
    public string? HoldForKlives(string tool, string? args, string action, string reason, bool starts = true)
    {
        string? category = CategoryOf(reason);
        lock (gate)
        {
            if (approvedCall is { } approved && approved.Tool == tool && Same(approved.Args, args))
            {
                if (!starts) return null;
                approvedCall = null;
                granted.Value = ActionKinds.All;
                return null;
            }
            if (approvedKind != null && approvedKind == KindOf(tool, args))
            {
                if (starts) granted.Value = approvedKindAllows;
                return null;
            }
            if (approvedQuestion != null && approvedQuestion == category)
            {
                if (!starts) return null;
                approvedQuestion = null;
                approvedKind = KindOf(tool, args);
                granted.Value = approvedKindAllows = KindsOf[category!];
                return null;
            }
            // Anything else would only ask him again while the call he approved waits.
            if (approvedCall is { } waiting && !pointedAtApproval && (waiting.Tool == tool || CategoryOf(waiting.Reason) == category))
            {
                pointedAtApproval = true;
                return $"Not run: this isn't the exact call Klives approved. Make that one, unchanged: {waiting.Tool} {waiting.Args}";
            }
        }
        if (!KlivesWaits) return Skip(action, reason);
        lock (gate)
        {
            // His yes goes to one call, so it must be the one the answer asks him about.
            if (heldNow is { } first && !(first.Tool == tool && Same(first.Args, args)))
                return $"Not run: {reason}. Another action already waits for Klives's yes: {first.Tool} {(first.Args.Length <= 500 ? first.Args : first.Args[..500] + "…")}. "
                    + "Ask him about that one, and say that this one is left to do after it.";
            heldNow = new HeldAction(tool, args ?? "{}", reason);
            hold(heldNow);
        }
        return $"Not run: {reason}. Do the rest of the request, then end your answer by telling Klives exactly what this would do and asking whether to go ahead. "
            + "Don't try it another way. When he says yes, make this same call.";
    }

    /// <summary>Whether the call being made is one Klives said yes to, so nothing asks him about it again.</summary>
    public bool InApprovedCall => granted.Value != ActionKinds.None;

    /// <summary>v1: a new call starts, and nothing is approved for it yet.</summary>
    public void BeginCall() => granted.Value = ActionKinds.None;

    // ── What an unattended run left out ──

    private const int MaxShownSkips = 8;

    /// <summary>Notes an action this run was not asked for and does not take, and returns what to tell the model.</summary>
    public string Skip(string action, string reason)
    {
        string line = action.ReplaceLineEndings(" ").Trim();
        line = (line.Length <= 140 ? line : line[..140] + "…") + $" ({reason})";
        lock (skipped) if (!skipped.Contains(line)) skipped.Add(line);
        return $"Not run: {reason}. This run has no permission for that and nobody is waiting on it to give it: don't try it another way, "
            + "do the rest of the request without it, and say in your summary what you left out. Klives is told about it when the run ends.";
    }

    /// <summary>The harness's answer to ask_klives about an action, when nobody is there to answer it: the run carries on
    /// without that action, or takes it when it already may. Null when he is waiting, or only he can do the thing.</summary>
    public string? AnswerForKlives(string reason, string question)
    {
        if (KlivesWaits) return null;
        if (ResearchOnly) return "Not asked: nobody is waiting on this research run. Carry on without it and say in your summary what you could not do.";
        var (kind, why) = reason switch
        {
            "delete" => (ActionKinds.Delete, "it deletes data, and the request didn't ask for that"),
            "spend" => (ActionKinds.Money, "it spends or moves money, and the request didn't ask for that"),
            "message_unnamed" => (ActionKinds.Message, "it sends a message, and the request didn't ask to message anyone"),
            _ => (ActionKinds.None, ""),
        };
        if (kind == ActionKinds.None) return null;
        return Allowed.HasFlag(kind) ? "Not asked: nobody is waiting on this run, and its request already allows that. Decide and act." : Skip("It wanted to ask: " + question, why);
    }

    /// <summary>The run's one notice to Klives of what it left out, or null when that is nothing: a run he is waiting on
    /// asks him instead of skipping.</summary>
    public string? TakeSkippedNotice()
    {
        List<string> lines;
        lock (skipped)
        {
            lines = skipped.ToList();
            skipped.Clear();
        }
        if (lines.Count == 0) return null;
        string task = about.ReplaceLineEndings(" ").Trim();
        return $"KliveAgent carried on without {(lines.Count == 1 ? "an action" : $"{lines.Count} actions")} its request had no permission for (nothing is waiting on you). It was working on: "
            + (task.Length <= 200 ? task : task[..200] + "…") + "\n" + string.Join("\n", lines.Take(MaxShownSkips).Select(l => "- " + (l.Length <= 180 ? l : l[..180] + "…")))
            + (lines.Count > MaxShownSkips ? $"\n…and {lines.Count - MaxShownSkips} more, in the run's record." : "")
            + "\nTo allow it, ask the agent yourself and name it, for example \"every Friday delete the old backups\".";
    }

    private async Task<ToolOutcome> AsAsync(ActionKinds approval, string tool, string? args, Func<string, string?, Task<ToolOutcome>> run)
    {
        granted.Value = approval;   // flows into this call only: a call the loop stopped waiting for keeps its own
        return await run(tool, args);
    }

    private static string? KindOf(string tool, string? args)
    {
        var a = V2Loop.Args(args);
        return tool switch
        {
            V2Tools.CallRoute or OmniToolCatalog.UniversalApiTool => $"{a["method"]} {a["path"]}".Trim().ToLowerInvariant(),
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

    /// <summary>Told to the model with the request of a research run.</summary>
    internal const string ResearchNote = "[Tools in this run] This is an unattended research run: web (search and fetch), service_op on omnitrader_research, "
        + "omnitrader_studio, omnitrader_lab and omnitrader_data, describe for op:omnitrader_* ids, read_result, and agent_tool read_knowledge_doc for a fetched page. "
        + "Shell, scripts, routes, the desktop, other services, memory, accounts and scheduling are not available and nobody is there to approve them; "
        + "work without them and report anything they would have been needed for.";

    private static readonly HashSet<string> ResearchOffer = new(StringComparer.Ordinal)
    {
        V2Tools.Web, V2Tools.ReadResult, V2Tools.Describe, V2Tools.AgentTool, V2Tools.ServiceOp, V2Tools.Plan, V2Tools.Step, V2Tools.Finish,
    };

    /// <summary>Whether this run's model is offered the tool. A call to one it was not offered is refused all the same.</summary>
    public bool Offers(string tool) => !ResearchOnly || ResearchOffer.Contains(tool);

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
