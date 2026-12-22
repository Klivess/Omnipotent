using System.Text.RegularExpressions;
using Omnipotent.Services.KliveAgent.Models;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>The kinds of action <see cref="ActionPolicy"/> runs only for someone who asked for them. Cancel is
/// removing one of the agent's own scheduled tasks or memories; Approve is answering what another service holds for Klives.</summary>
[Flags]
public enum ActionKinds { None = 0, Delete = 1, Money = 2, Message = 4, Cancel = 8, Approve = 16, All = Delete | Money | Message | Cancel | Approve }

/// <summary>
/// The kinds of action a text names. Loose on purpose: a word anywhere counts, because the only texts read are ones
/// Klives typed himself (<see cref="Typed"/>) and tasks saved before tasks stored their permission. Every other run is
/// allowed what the run or task behind it was given, whatever its text says, so this never has to understand a sentence.
/// </summary>
internal static class ActionWords
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    // How arming, promoting, connecting and cutting risk are asked for: OmniTrader's routes for them count as money.
    private const string LiveMoney = @"arm|arming|promot\w*|go(?:es)? live|(?:put|take|make|set|run)\b.{1,60}\blive|kill ?switch|safe mode|risk limits?"
        + @"|(?:clos|reduc|cut|flatten)\w*\b.{0,40}\b(?:positions?|exposure|risk)|connect\w*\b.{0,40}\b(?:venue|exchange|broker)";

    // "mail it", "mail Sam the report", not the mail that came in.
    private const string MailsIt = @"(?<!\b(?:my|the|your|his|her|new|any|all|e) )(?:mail (?:it|them|him|her|me|us|this|that|the|an?|(?!from|in|for|and|or|on|at|to|is|which|with|about|every|each)\w+ (?:an?|the|my|about|when|if))|mailing)";

    private static readonly (ActionKinds Kind, Regex Words)[] Kinds =
    {
        (ActionKinds.Delete, new(@"\b(delet\w*|remov\w*|clear\w*|clean\w*|wip\w*|purg\w*|uninstall\w*|eras\w*|free up|get rid of|trash\w*|drop|reset\w*|revok\w*|destroy\w*|prun\w*|truncat\w*|rotat\w*|keep only|keep (?:just )?the (?:last|latest|newest) \d+)\b", Options)),
        (ActionKinds.Money, new(@"\b(buy\w*|sell\w*|purchas\w*|pay\w*|order\w*|trade\w*|book\w*|checkout|deposit\w*|withdraw\w*|transfer\w*|spend\w*|relist\w*|list (it|them|the)|listing|list-item|rebalanc\w*|snip(?:e|es|ing)|close out|liquidat\w*|invest(?:s|ing)?|top up|fund(?:s|ing)?|" + LiveMoney + @")\b", Options)),
        (ActionKinds.Message, new(@"\b(send\w*|messag\w*|dm\w*|reply\w*|respond\w*|tell\w*|ping\w*|post\w*|say\w*|announc\w*|email\w*|text\w*|notify\w*|react\w*|broadcast\w*|write to|contact\w*|publish\w*|tweet\w*|" + MailsIt + @")\b", Options)),
        (ActionKinds.Cancel, new(@"\b(cancel\w*|unschedul\w*|reschedul\w*|forget\w*|stop\w*|mov\w*|chang\w*|replac\w*|updat\w*|correct\w*|postpon\w*|tid(y|ied|ying))\b", Options)),
        (ActionKinds.Approve, new(@"\b(approv(?:e|es|ed|ing)|accept(?:s|ed|ing)?|sign(?:s|ed|ing)?[ -]?off|green[ -]?light\w*|resolv\w*)\b", Options)),
    };

    // "don't X", up to the end of its clause; a list ("don't buy, sell or trade") is one clause. "Don't forget to" and
    // "if they don't reply, …" are not bans.
    private static readonly Regex Banned = new(
        @"(?<!\bif\s+\w+\s+)\b(?:don'?t|do not|without)\b(?!\s+(?:forget|hesitate)\b)(?:\s+also\b)?"
        + @"(?:(?![.;:!?\n]|\s[-–—]\s|\b(?:but|then|and|so|also|just|instead|please)\b|,(?!\s*(?:\w+\s*,\s*){0,6}(?:\w+\s+)?(?:or|nor)\b)).)*", Options);

    private static readonly Regex Question = new(
        @"^\W*(?:(?:hey|hi|ok(?:ay)?|so|and|but|also|well|please|mate|bro|dude|kliveagent)\b\W*)*"
        + @"(?:how|what|which|why|who|is|are|did|show|tell me|when(?:'s|\s+(?:is|are|was|were|did|do|does|will|can|should)))\b", Options);
    private static readonly Regex Sentences = new(@"(?<=[.?!;])\s+|\n+", Options);
    private static readonly Regex Joins = new(@"[,;:]\s|\s[-–—]\s|\b(?:and|then|but|so|also|please)\b", Options);
    private static readonly Regex Condition = new(@"^\W*(?:if|once|when|after|as soon as|can you|could you|would you|will you|go ahead|you can|i want|just|now)\b", Options);
    private static readonly Regex Inflected = new(@"^\w+(?:s|ing|ed)\b", Options);

    /// <summary>Every kind the text names.</summary>
    public static ActionKinds In(string? text)
    {
        var found = ActionKinds.None;
        foreach (var (kind, words) in Kinds)
            if (words.IsMatch(text ?? "")) found |= kind;
        return found;
    }

    /// <summary>What a message Klives typed asks for: every kind it names, except after "don't" or "without", and except
    /// in a question, where only a further clause that gives an order counts ("what's it worth? sell it").</summary>
    public static ActionKinds Typed(string? message)
    {
        string text = Banned.Replace((message ?? "").Replace('’', '\''), " ");
        if (!Question.IsMatch(text)) return In(text);
        var asked = ActionKinds.None;
        foreach (string sentence in Sentences.Split(text))
        {
            bool question = Question.IsMatch(sentence);
            if (!question && !sentence.TrimEnd().EndsWith('?')) asked |= In(sentence);
            else foreach (string clause in Joins.Split(sentence).Skip(question ? 1 : 0).Where(GivesAnOrder)) asked |= In(clause);
        }
        return asked;
    }

    /// <summary>The kinds a message says not to do ("don't delete anything").</summary>
    public static ActionKinds Banning(string? message) =>
        In(string.Join('\n', Banned.Matches((message ?? "").Replace('’', '\'')).Select(m => m.Value)));

    /// <summary>What the question a reply ends with proposes. Only that: the rest of the reply may quote what the run read.</summary>
    public static ActionKinds Proposed(string? reply)
    {
        var closing = Sentences.Split((reply ?? "").Trim()).Reverse().Select(s => s.TrimEnd(' ', '*', '_', '"', ')')).SkipWhile(s => s.Length == 0).TakeWhile(s => s.EndsWith('?'));
        return In(string.Join('\n', closing));
    }

    /// <summary>Whether a clause opens with a condition or with one of the verbs in its plain form: "sell it", not "sells well".</summary>
    private static bool GivesAnOrder(string clause) => Condition.IsMatch(clause)
        || Kinds.Any(k => k.Words.Match(clause) is { Success: true } verb && clause[..verb.Index].Trim().Length == 0 && !Inflected.IsMatch(verb.Value));
}

/// <summary>What a scheduled task may do when it fires: decided when it is made, by who made it, and stored on it.</summary>
internal static class TaskGrants
{
    /// <param name="allowed">What the run that schedules it may do itself.</param>
    /// <param name="klivesWroteIt">Klives made the task himself, so its own words are his request.</param>
    public static void Give(AgentScheduledTask task, ActionKinds allowed, bool klivesWroteIt)
    {
        if (klivesWroteIt) allowed |= ActionWords.In(task.Instruction);
        task.WrittenByKlives = klivesWroteIt;
        task.AllowedActions = Enum.GetValues<ActionKinds>().Where(k => k is not (ActionKinds.None or ActionKinds.All) && allowed.HasFlag(k)).Select(k => k.ToString().ToLowerInvariant()).ToList();
    }

    /// <summary>What the agent is told when it schedules a task, so it can tell Klives now rather than when it fires.</summary>
    public static string Describe(AgentScheduledTask task)
    {
        var allowed = Of(task);
        var missing = new[] { (ActionKinds.Delete, "delete data"), (ActionKinds.Money, "spend or move money"), (ActionKinds.Message, "message anyone but Klives"), (ActionKinds.Approve, "approve what waits for Klives") }
            .Where(k => !allowed.HasFlag(k.Item1)).Select(k => k.Item2).ToList();
        return missing.Count == 0 ? "" : $" It will not {string.Join(" or ", missing)}, because this run's request didn't ask for that; if the task needs that, say so in your answer (don't stop to ask).";
    }

    /// <summary>A task saved before tasks stored this keeps the permission its words gave it then.</summary>
    public static bool Predates(AgentScheduledTask task) => task.AllowedActions == null;

    public static ActionKinds Of(AgentScheduledTask task) => Predates(task)
        ? ActionWords.In(task.Instruction) | ActionKinds.Cancel
        : task.AllowedActions!.Aggregate(ActionKinds.None, (all, name) => Enum.TryParse(name, true, out ActionKinds kind) ? all | kind : all);
}
