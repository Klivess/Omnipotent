using System.Text.RegularExpressions;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>What an instruction tells the agent to do that needs Klives's word.</summary>
[Flags]
internal enum InstructedActions { None = 0, Delete = 1, Spend = 2, Message = 4 }

/// <summary>
/// Reads the actions a scheduled instruction carries. ActionPolicy's goal patterns are loose because a match there
/// allows; here a match stops the task being scheduled, so only a verb used as an order counts ("delete the X folder",
/// "buy 10 shares", "post this to Discord"). Nouns ("list the open trades", "a clear summary"), what a check or a
/// report is about, and what Klives is only told or reminded of do not.
/// </summary>
internal static class V2ScheduledInstruction
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    private const string OneMore = @"(?:the\s+(?:team|others?|rest|channel|group|server)\b|everyone\b|(?-i:[A-Z])|\S+@)";
    /// <summary>Klives himself. "Klives's" is something of his, unless it is where he is reached, and "Klives and Bob" is not only him.</summary>
    private const string Klives = @"(?:(?:klives|me|him)\b(?!['’]s|\s+(?:and|&)\s+" + OneMore + @")|klives['’]s\s+(?:dms?|phone|inbox|e-?mail|mailbox|private)\b)";

    /// <summary>Not after a word that makes the verb a noun ("a clear summary") or somebody else's ("users post").</summary>
    private const string Order =
        @"(?<!\b(?:the|an?|this|that|these|those|his|her|their|its|my|our|your|any|no|every|each|some|all|new|old|open|recent|latest|last|next|of|for|with|per|from|in|on|at|about|whether|if|who|which|they|we|he|she|i|users|people|did|does|can|could|would|may|might|how|what|why|klives|limit|market|stop|draft)\s+)(?<![\w\-/.#@_])";

    private const string Object = @"\s+(?!(?:and|or|if|when|is|are|was|were|has|have|counts?|by|date|of|in|on|at)\b)[\w£$€@#""'‘“*(\[{~/\\]";

    private static readonly Regex Deletes = new(Order + "(?:"
        + "(?:delete|remove|wipe|purge|erase|uninstall|trash|destroy)" + Object
        + @"|(?:clear|clean|empty|drop(?!\s+an?\s+(?:\w+\s+)?(?:note|line|message)\b))\s+(?:the|an?|all|any|every|my|his|her|our|their|this|that|these|those|its|it|them|old|unused|out|up)\b"
        + @"|get\s+rid\s+of\s+\w|free\s+up\s+\w"
        + @"|(?<=\b(?:by|start|finish|continue|keep|resume)\s+)(?:deleting|removing|wiping|purging|erasing|clearing)" + Object
        + ")", Options);

    private static readonly Regex Spends = new(Order + "(?:"
        + @"(?:buy|purchase|sell|pay|withdraw|relist|donate|bet)(?!\s+(?:orders?|signals?|side|prices?|walls?|volume|pressure|ratings?|limits?|trades?|transactions?|history|attention)\b)" + Object
        + @"|(?:transfer|deposit|invest)(?!\s+(?:\S+\s+){0,3}(?:files?|folders?|data|logs?|backups?|photos?|images?|videos?|documents?)\b)" + Object
        + @"|spend\s+(?:up\s+to\s+)?(?:[£$€]|\d[\d.,]*\s*(?:usd|gbp|eur|pounds?|dollars?|euros?|btc|eth|credits?|robux)\b|(?:the|his|my)\s+(?:money|budget|balance|funds|cash)\b)"
        + @"|(?:order|trade|book)\s+(?!(?:\S+\s+){1,3}by\b)(?:the|an?|some|more|another|\d|[£$€])"
        + @"|place\s+(?:\S+\s+){0,4}?(?:orders?|trades?|bets?|bids?)\b"
        + @"|(?:close|exit)\s+(?:the|an?|all|any|his|my|our|every)\s+(?:\S+\s+){0,3}?positions?\b(?!\s+(?:page|tab|list|view|report|table)\b)"
        + @"|check\s*out\s+(?:the\s+|his\s+)?(?:basket|cart|order)\b"
        + @"|list\s+(?:\S+\s+){1,5}?for\s+sale\b"
        + ")", Options);

    // Somewhere text is kept or a program is reached, rather than a person or a channel.
    private const string NotStorage = @"(?!(?:server|api|endpoint|route|model|llm)\b|(?:\S+\s+)?(?:files?|folders?|logs?|disk|drives?|databases?|memory|nas|queue|tables?|sheets?|spreadsheets?|reports?)\b)";
    private const string Place = @"(?:discord|telegram|whatsapp|slack|twitter|tumblr|instagram|reddit|youtube|facebook)\b";
    private const string Someone = "(?!" + Klives + @")(?:[@#]\w|\S+@\S+|" + Place + @"|(?:them|her|everyone|everybody|anyone|someone|whoever)\b"
        + @"|(?:the|an?|all|any|every|each|his|her|my|our|their|new|unread)\s+" + NotStorage + @"\w|(?-i:[A-Z][\w\-]+)\b(?!['’]s\b))";
    /// <summary>A lower-case name, told by what follows it: "email bob the invoice".</summary>
    private const string LowerName = @"(?!" + Klives + @")(?!(?:the|an?|all|any|if|and|or|when|whether|which|how|what|why|who|is|are|was|to|at|on|in|with|via|by|for|from|only|once|as|about|using|through)\b)[a-z]+\s+(?:the|an?|about|that|saying|asking|his|her|my)\b";
    private const string NotToKlives = @"(?!(?:\s+(?!(?:that|which|you|he|to)\b)\S+){0,8}?\s+(?:to|for)\s+" + Klives + ")";

    private static readonly Regex Messages = new(Order + "(?:"
        + "(?:e-?mail|message|dm|text|tell|notify|contact|inform|alert)" + NotToKlives + @"\s+(?:" + Someone + "|" + LowerName + ")"
        + @"|ping\s+(?!" + Klives + @")(?:@\w|(?:everyone|them)\b|the\s+(?:team|channel|group)\b|(?-i:[A-Z][a-z]+)\b)"
        + @"|reply\s+to\s+(?!" + Klives + @"|(?:and|or)\b)\S"
        + @"|write\s+to\s+" + Someone
        + @"|(?:respond|react)\s+to\s+(?!" + Klives + @")(?:[@]\w|(?:them|her|everyone)\b|(?-i:[A-Z][a-z]+)\b|(?:\S+\s+){0,4}?(?:e-?mails?|mail|messages?|dms?|comments?|posts?|reviews?|questions?|mentions?|invites?|chats?|threads?)\b)"
        + @"|comment\s+on\s+\w|leave\s+(?:an?\s+)?(?:\w+\s+)?(?:comment|review|reply)\b"
        + @"|(?:post|tweet|announce|broadcast)(?!\s+" + Klives + @"|(?:\s+to)?\s+/)" + NotToKlives + "(?:" + Object + @"|\s+(?:in|on)\s+(?:the\s+|our\s+|his\s+)?(?:\S+\s+)?(?:" + Place + @"|(?:channel|chat|group)\b))"
        + @"|(?:send|forward|share)" + NotToKlives + @"\s+(?:(?:them|her|everyone|everybody)\b|\S+@\S+|(?!" + Klives + @")(?-i:[A-Z][a-z]+)\s+(?:the|an?|his|her|my|this|that|it)\b|" + LowerName + ")"
        + @"|(?:send|forward|share)" + NotToKlives + @"\s+(?!" + Klives + @")(?:\S+\s+){0,12}?(?<!\b(?:changes?|updates?|edits?|related|due|compared|according|up|visits?|access)\s+)(?:to|with)\s+" + Someone
        + @"|(?:send|say|write)" + NotToKlives + @"\s+(?!" + Klives + @"|(?:if|whether|which|how|what|when|why|who|that|so)\b)(?:\S+\s+){0,12}?(?:to|in|on)\s+(?:(?:the|our|his|an?|#\S+)\s+)?(?:\S+\s+)?(?:" + Place + @"|(?:channel|chat|group)\b)"
        + @"|send" + NotToKlives + @"\s+(?:an?|the|another)\s+(?:\w+\s+)?(?:e-?mails?|dms?|tweets?|reply|replies|invites?|invitations?|texts?|sms)\b"
        + ")", Options);

    private const string TellVerbs = "remind|tell|ask|nudge|prompt|warn|advise";
    private static readonly Regex TellsKlivesColon = new(@"\b(" + TellVerbs + @")\s+(klives|me|him)\s*:", Options);
    private static readonly Regex Sentences = new(@"[.!?;](?=\s|$)|[\r\n]+", Options);
    private static readonly Regex Segments = new(@"[,:](?=\s)|\s[-–—]\s|\b(?:then|also|afterwards|but|so\s+as\s+to|in\s+order\s+to)\b", Options);
    private static readonly Regex Ands = new(@"\s(?:and|&)\s+(?!(?<=\b(?:klives|me|him)\s+(?:and|&)\s+)" + OneMore + @"|(?:whether|what|how|which|why|who|where)\b)", Options);

    /// <summary>Klives is told, asked or reminded: the rest of the clause is what he hears, not what the agent does.</summary>
    private static readonly Regex TellsKlives = new(@"\b(?:" + TellVerbs + @"|alert|notify|inform|let|message|ping|e-?mail|dm|text|notify_klives)\s+" + Klives, Options);
    private static readonly Regex TellsKlivesTo = new(@"\b(?:" + TellVerbs + @")\s+" + Klives + @"\s+(?:that\s+)?(?:to|he\s+(?:should|must|needs|has|wants|still)|it['’]?s\s+time)\b", Options);
    /// <summary>A check or a report earlier in the clause: a verb after it says what is checked or reported.</summary>
    private static readonly Regex Reports = new(@"(?<!\b(?:the|an?|this|that|his|its|if|when|once|after|every|each|last|next)\s+)\b(?:check|recheck|see\s+(?:if|whether|how|what|which)|find|look\s+(?:at|for|into|up|whether|if)|list|report|summari[sz]e|monitor|watch|verify|count|compare|note|confirm|review|read|decide|work\s+out|track|keep\s+an\s+eye|wait\s+for)\b", Options);
    private static readonly Regex Negated = new(@"\b(?:do\s+not|don['’]?t|never|must\s+not|mustn['’]?t|should\s+not|shouldn['’]?t|not\s+to)\s+(?!(?:hesitate|wait|forget|fail|delay)\b)(?:\S+\s+){0,5}?$", Options);

    internal static InstructedActions Read(string? instruction)
    {
        var found = InstructedActions.None;
        // "remind Klives: pay the bill" is "remind Klives to pay the bill".
        foreach (string sentence in Sentences.Split(TellsKlivesColon.Replace(instruction ?? "", "$1 $2 to")))
            foreach (string segment in Segments.Split(sentence))
                foreach (string clause in Ands.Split(segment))
                {
                    if (Orders(Deletes, clause)) found |= InstructedActions.Delete;
                    if (Orders(Spends, clause)) found |= InstructedActions.Spend;
                    if (Orders(Messages, clause)) found |= InstructedActions.Message;
                    // "remind Klives to pay the bill and delete the backups": both are his to do.
                    if (TellsKlivesTo.IsMatch(clause)) break;
                }
        return found;
    }

    private static bool Orders(Regex action, string clause)
    {
        foreach (Match match in action.Matches(clause))
        {
            string before = clause[..match.Index];
            if (!TellsKlives.IsMatch(before) && !Reports.IsMatch(before) && !Negated.IsMatch(before)) return true;
        }
        return false;
    }
}
