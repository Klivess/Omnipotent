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

    /// <summary>A word that is not an amount, a currency or an account.</summary>
    private const string NotMoney = @"(?!\S*[£$€]|(?:money|funds|cash|balance|usd|gbp|eur|pounds?|dollars?|euros?|btc|eth|accounts?|to|from|and)\b)";

    private static readonly Regex Deletes = new(Order + "(?:"
        + @"(?!remove\s+(?:the\s+|any\s+|all\s+)?(?:\w+\s+)?(?:duplicates?|outliers?|blanks?|rows?)\s+from\s+(?:the|your|its|these|those)\s+(?:results?|list|table|report|summary|output)\b(?!\s+(?:in|on)\b))"
        + "(?:delete|remove|wipe|purge|erase|uninstall|trash|destroy)" + Object
        + @"|(?:clear|clean|empty|drop(?!\s+an?\s+(?:\w+\s+)?(?:note|line|message)\b))\s+(?:the|an?|all|any|every|my|his|her|our|their|this|that|these|those|its|it|them|old|unused|out|up)\b"
        + @"|get\s+rid\s+of\s+\w|free\s+up\s+\w"
        + @"|(?<=\b(?:by|start|finish|continue|keep|resume)\s+)(?:deleting|removing|wiping|purging|erasing|clearing)" + Object
        + ")", Options);

    private static readonly Regex Spends = new(Order + "(?:"
        + @"(?:buy|purchase|sell|pay|withdraw|relist|donate|bet)(?!\s+(?:orders?|signals?|side|prices?|walls?|volume|pressure|ratings?|limits?|trades?|transactions?|history|attention)\b)" + Object
        + @"|(?:transfer|deposit|invest)(?!\s+(?:\S+\s+){0,3}(?:files?|folders?|data|logs?|backups?|photos?|images?|videos?|documents?)\b)"
        + @"(?!(?:\s+" + NotMoney + @"\S+){0,2}\s+(?:results?|rows?|values?|figures?|numbers)\b)(?!(?:\s+" + NotMoney + @"\S+){1,6}?\s+into\s+(?:an?|the|his)\s+(?:\w+\s+)?(?:tables?|sheets?|spreadsheets?|files?|reports?)\b)" + Object
        + @"|wire\s+(?:[£$€]|\d[\d.,]*k?\s*(?:usd|gbp|eur|pounds?|quid|dollars?|euros?|btc|eth|to)\b|(?:(?:the|some|all|his|my|our|any)\s+)*(?:money|funds|cash|balance|payment|deposit|rent)\b)"
        + @"|spend\s+(?:up\s+to\s+)?(?:[£$€]|\d[\d.,]*\s*(?:usd|gbp|eur|pounds?|dollars?|euros?|btc|eth|credits?|robux)\b|(?:the|his|my)\s+(?:money|budget|balance|funds|cash)\b)"
        + @"|(?:order|trade|book)\s+(?!(?:\S+\s+){1,3}by\b)(?:the|an?|some|more|another|\d|[£$€])"
        + @"|place\s+(?:\S+\s+){0,4}?(?:orders?|trades?|bets?|bids?)\b"
        + @"|(?:close|exit)\s+(?:the|an?|all|any|his|my|our|every)\s+(?:\S+\s+){0,3}?positions?\b(?!\s+(?:page|tab|list|view|report|table)\b)"
        + @"|check\s*out\s+(?:the\s+|his\s+)?(?:basket|cart|order)\b"
        + @"|list\s+(?:\S+\s+){1,5}?for\s+sale\b"
        + ")", Options);

    private const string Place = @"(?:discord|telegram|whatsapp|slack|twitter|tumblr|instagram|reddit|youtube|facebook)\b";
    // Somewhere text is kept or a program is reached, rather than a person or a channel.
    private const string Program = @"(?:server|api|endpoint|route|model|llm)\b";
    private const string Kept = @"(?:files?|folders?|logs?|disk|drives?|databases?|memory|nas|queue|tables?|sheets?|spreadsheets?|reports?)\b";
    private const string NotStorage = "(?!" + Program + @"|(?:\S+\s+)?" + Kept + ")";
    /// <summary>One word of a name, not the start of the next phrase.</summary>
    private const string Word = @"(?:(?!" + Place + @"|(?:and|or|with|without|about|regarding|from|for|of|in|on|at|to|into|by|via|as|if|when|once|before|after|until|then|that|who|which|using|saying|asking|the|an?|his|her|my|our|their)\b)[\w\-/]+\s+)";
    /// <summary>The same with up to three words before it, for what follows "to": "the OmniTrader health endpoint".
    /// A server is one of his only when it isn't named as people's: "the gaming server" is a chat.</summary>
    private const string Destination = "(?:" + Program + "|" + Word + "{0,3}(?:" + Kept + @"|(?:api|endpoint|route)\b)|(?:(?!(?:team|gaming|games?|minecraft|friends?|community|guild|public|main|family|chat|voice|announcements?)\b)" + Word + @"){1,3}server\b)"
        + @"(?!\s+(?:team|group|channel|chat|owners?|admins?|managers?|people|members?|users?|department)\b)";

    private static string SomeoneExcept(string storage) => "(?!" + Klives + @")(?:[@#]\w|\S+@\S+|" + Place + @"|(?:them|her|everyone|everybody|anyone|someone|whoever)\b"
        + @"|(?:the|an?|all|any|every|each|his|her|my|our|their|new|unread)\s+" + storage + @"\w|" + storage + @"(?-i:[A-Z][\w\-]+)\b(?!['’]s\b))";
    private static readonly string Someone = SomeoneExcept(NotStorage);
    /// <summary>The one a thing goes to: "email it to Bob", not "a request to the health route".</summary>
    private static readonly string Recipient = SomeoneExcept("(?!" + Destination + ")");
    /// <summary>Not the "to" of "changes to" or "compared to".</summary>
    private const string Towards = @"(?<!\b(?:changes?|updates?|edits?|related|due|compared|according|up|visits?|access)\s+)";
    /// <summary>A call to a program, whatever it is aimed at: "a GET request", "a query to OmniTrader".</summary>
    private const string NotARequest = @"(?!\s+(?:(?:an?|the|another)\s+)?(?:(?:GET|POST|PUT|PATCH|DELETE|HEAD|HTTPS?|API)\s+(?:requests?|calls?|quer(?:y|ies))\b|(?:requests?|calls?|quer(?:y|ies))\s+to\s+(?-i:Omni\w+|Klive[A-Z]\w+)))";

    /// <summary>A lower-case name, told by what follows it: "email bob the invoice".</summary>
    private const string LowerName = @"(?!" + Klives + @")(?!(?:the|an?|all|any|if|and|or|when|whether|which|how|what|why|who|is|are|was|to|at|on|in|with|via|by|for|from|only|once|as|about|using|through)\b)[a-z]+\s+(?:the|an?|about|that|saying|asking|his|her|my)\b";
    private const string NotToKlives = @"(?!(?:\s+(?:to\s+(?:the|an?|his)\s+(?:\w+\s+)?" + Kept + @"|(?!(?:that|which|you|he|to)\b)\S+)){0,8}?\s+(?:to|for)\s+" + Klives + ")";

    private static readonly Regex Messages = new(Order + "(?:"
        + "(?:e-?mail|message|dm|text|tell|notify|contact|inform|alert)" + NotToKlives + @"\s+(?:" + Someone + "|" + LowerName + ")"
        + @"|ping\s+(?!" + Klives + @")(?:@\w|(?:everyone|them)\b|the\s+(?:team|channel|group)\b|(?-i:[A-Z][a-z]+)\b)"
        + "|(?:e-?mail|message|dm|text)" + NotToKlives + @"\s+(?!" + Klives + @")(?:\S+\s+){0,12}?" + Towards + @"to\s+" + Recipient
        + @"|reply\s+to\s+(?!" + Klives + @"|(?:and|or)\b)\S"
        + "|(?:reply|respond)" + NotToKlives + @"\s+(?!to\b|" + Klives + @")(?:\S+\s+){1,12}?" + Towards + @"(?<!\b(?:links?|answers?|paths?|solutions?)\s+)to\s+" + Recipient
        + @"|write\s+to\s+" + Someone
        + @"|(?:respond|react)\s+to\s+(?!" + Klives + @")(?:[@]\w|(?:them|her|everyone)\b|(?-i:[A-Z][a-z]+)\b|(?:\S+\s+){0,4}?(?:e-?mails?|mail|messages?|dms?|comments?|posts?|reviews?|questions?|mentions?|invites?|chats?|threads?)\b)"
        + @"|comment\s+on\s+\w|leave\s+(?:an?\s+)?(?:\w+\s+)?(?:comment|review|reply)\b"
        + @"|(?:post|tweet|announce|broadcast)(?!\s+" + Klives + @"|(?:\s+to)?\s+/|\s+[""'`]?(?:https?://|(?:path|route|endpoint|url)\b))" + NotToKlives
        + @"(?!(?:\s+(?!and\b)\S+){0,8}?\s+(?:to|into)\s+(?:(?:the|an?|his|its|my|our)\s+)?(?:(?!server\b)" + Destination + @"|/\w)(?!.*\b(?:" + Place + @"|channel\b)))"
        + "(?:" + Object + @"|\s+(?:in|on)\s+(?:the\s+|our\s+|his\s+)?(?:\S+\s+)?(?:" + Place + @"|(?:channel|chat|group)\b))"
        + @"|(?:send|forward|share)" + NotToKlives + @"\s+(?:(?:them|her|everyone|everybody)\b|\S+@\S+|(?!" + Klives + @")(?-i:[A-Z][a-z]+)\s+(?:the|an?|his|her|my|this|that|it)\b|" + LowerName + ")"
        + "|(?:send|forward|share)" + NotToKlives + NotARequest + @"\s+(?!" + Klives + @")(?:\S+\s+){0,12}?" + Towards + @"(?:to|with)\s+" + Recipient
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

    // ── Routes and service operations named in the text ──

    private const string RoutePath = @"(?<path>(?:https?://[^\s/""'`<>]+)?/[A-Za-z0-9][\w\-./~%{}]*)";
    /// <summary>"POST /x", "a POST request to the route /x", "method POST path /x", {"method":"POST","path":"/x"}.</summary>
    private static readonly Regex MethodThenPath = new(@"\b(?<method>GET|HEAD|POST|PUT|PATCH|DELETE)\b[""'`]?(?:\s+(?:request|call))?(?:\s+(?:to|on|at|against))?(?:\s+the)?"
        + @"(?:\s*,?\s*(?:and\s+)?[""'`\-]*(?:route|endpoint|path|ur[li])\b[""'`]?\s*[:=]?)?\s*[""'`(]*" + RoutePath, Options);
    /// <summary>"/x (POST)", {"path":"/x","method":"POST"}, or a path alone. A method that has a path of its own after it is not this one's.</summary>
    private static readonly Regex PathThenMethod = new(@"(?<![\w/:.\\])" + RoutePath
        + @"(?:[""'`]?\s*[,(]?\s*(?:(?:with|using|via|by|as)\s+(?:an?\s+|the\s+)?)?[""'`\-]*(?:method\b[""'`]?\s*[:=]?\s*[""'`]?)?(?<method>(?-i:GET|HEAD|POST|PUT|PATCH|DELETE)|(?<=method\W+)[a-z]+)\b(?!\s+(?:to\s+)?[""'`]?(?:https?:/)?/))?", Options);
    /// <summary>"service_op omnitrader op=close_position", "omnitrader_lab op=backtest", "op:omnitrader_lab.backtest".</summary>
    private static readonly Regex Operation = new(
        @"\bop:(?<tool>[a-z]\w*)\.(?<op>\w+)"
        + @"|(?:\bservice_op\b[\s:,({]*(?:with\s+)?)?(?:\bservice\b[""'`]?\s*[:=]?\s*)?[""'`]?\b(?<tool>[a-z]\w*)[""'`]?\s*,?\s*(?:and\s+)?[""'`]?\bop\b[""'`]?(?:\s*[:=]\s*|\s+(?=[""'`])|(?<=\bservice_op\b.{1,80})\s+)[""'`]?(?<op>\w+)"
        + @"|\bservice_op\s+(?<tool>[a-z]\w*)[.\s/]+(?<op>\w+)", Options);

    private static readonly Regex CallsIt = new(@"(?:\b(?:call|calling|use|using|hit|hitting|invoke|invoking|run|running|execute|trigger|make|making|send|sending|issue|via|through|request|call_route|service_op|(?:post|send|submit)\b.*\bto)|(?<!\b(?:problems?|issues?|errors?|failures?|trouble|wrong)\s+)\bwith)\s+(?:(?:an?|the|call_route|service_op|route|endpoint|method|path)\s+)*$", Options);
    private static readonly Regex GivesArguments = new(@"^[""'`)]*\s*,?\s*(?:(?:with|body|json|payload|args)\b|[{\[]|\w+\s*=)", Options);
    private static readonly Regex IsTheSubject = new(@"^[""'`)]*\s+(?:(?:route|endpoint)\s+)?(?:is|are|was|were|has|had|still|keeps?|returns?|returned|responds?|responded|fails?|failed|works?|worked|succeeds?|succeeded|answers?|p\d\d|latency|errors?|failures|response\s+times?)\b", Options);
    private static readonly Regex IsReportedOn = new(@"\b(?:for|of|to|on|about|from|at|in|whether|if|how|that|the|when|often|times|routes?|endpoints?|check|recheck|monitor|watch|track|compare|count|review|report|verify|confirm)\s*$", Options);
    private static readonly Regex OwnHost = new(@"^https?://(?:localhost|127\.0\.0\.1|\[::1\]|(?:[\w\-]+\.)*klive\.dev)(?::\d+)?(?=/)", Options);

    /// <summary>What the routes and operations a text names would do, by the classes call_route and service_op go by.
    /// Named in full they are orders whatever their words, so verbs inside a path count here.</summary>
    internal static InstructedActions ReadCalls(string? instruction, OmniCatalog? catalog)
    {
        string text = instruction ?? "";
        var found = InstructedActions.None;
        var paths = new HashSet<int>();
        foreach (Match match in MethodThenPath.Matches(text))
        {
            paths.Add(match.Groups["path"].Index);
            found |= Ordered(OfRoute(match.Groups["method"].Value.ToUpperInvariant(), match.Groups["path"].Value, catalog), text, match);
        }
        foreach (Match match in PathThenMethod.Matches(text))
        {
            if (paths.Contains(match.Groups["path"].Index)) continue;
            string path = match.Groups["path"].Value;
            if (match.Groups["method"].Success)
                found |= Ordered(OfRoute(match.Groups["method"].Value.ToUpperInvariant(), path, catalog), text, match);
            else if (CallsIt.IsMatch(ClauseBefore(text, match.Index)))
                found |= Ordered(OfRoute(MethodOf(path, GivesArguments.IsMatch(text[(match.Index + match.Length)..]), catalog), path, catalog), text, match);
        }
        foreach (Match match in Operation.Matches(text))
            found |= Ordered(OfOperation(match.Groups["tool"].Value, match.Groups["op"].Value), text, match);
        return found;
    }

    private static InstructedActions Of(ActionSafety safety) => safety switch
    {
        ActionSafety.Destructive => InstructedActions.Delete,
        ActionSafety.Money => InstructedActions.Spend,
        ActionSafety.Messaging => InstructedActions.Message,
        _ => InstructedActions.None,
    };

    private static InstructedActions OfRoute(string method, string path, OmniCatalog? catalog)
    {
        path = path.TrimEnd('.');
        bool reads = method is "GET" or "HEAD";
        if (path[0] != '/')
        {
            string own = OwnHost.Replace(path, "");
            // Anything but a read of someone else's site sends them something.
            if (own.Length == path.Length) return reads ? InstructedActions.None : InstructedActions.Message;
            path = own;
        }
        if (catalog?.Route(method, path) is { } route) return route.Excluded == null ? Of(route.Safety) : InstructedActions.None;
        // Not a known route: a payment is only told from the path, so read it as one that could make it.
        return Of(RouteCatalog.Classify(method, path, Profiles.Permissions.PermissionTier.Critical, ""));
    }

    /// <summary>The method a path named without one is called with.</summary>
    private static string MethodOf(string path, bool hasArguments, OmniCatalog? catalog)
    {
        path = OwnHost.Replace(path, "").TrimEnd('.');
        string[] order = hasArguments ? new[] { "POST", "PUT", "PATCH", "DELETE", "GET" } : new[] { "GET", "POST", "PUT", "PATCH", "DELETE" };
        return order.FirstOrDefault(m => catalog?.Route(m, path) != null) ?? order[0];
    }

    private static readonly HashSet<string> ReadingWords = new(StringComparer.Ordinal)
    {
        "get", "list", "read", "show", "find", "search", "status", "view", "fetch", "count", "check", "describe", "summary", "history", "orders", "trades", "positions", "messages", "mail",
    };

    private static InstructedActions OfOperation(string tool, string op)
    {
        var registry = ServiceTools.OmniToolRegistry.Shared;
        if ((registry.IsServiceTool(tool) ? registry.FindOnTool(tool, op) : registry.FindOnService(tool, op)) is { } known)
        {
            // The class is the one whose word unlocks it.
            PolicyDecision With(string goal) => ActionPolicy.ForOperation(known.ToolName, known.Op, known.Mutating, known.Destructive, goal);
            if (With("").Verdict == PolicyVerdict.Allow) return InstructedActions.None;
            return With("delete").Verdict == PolicyVerdict.Allow ? InstructedActions.Delete
                : With("buy").Verdict == PolicyVerdict.Allow ? InstructedActions.Spend : InstructedActions.Message;
        }
        // An op nobody registered is read by its name: close_position is "close the position".
        var words = RouteCatalog.Words(op).ToList();
        if (words.Count == 0 || ReadingWords.Contains(words[0]) || ReadingWords.Contains(words[^1])) return InstructedActions.None;
        return Of(RouteCatalog.Classify("POST", "/" + op, Profiles.Permissions.PermissionTier.Critical, ""))
               | Read(words.Count == 1 ? words[0] + " it" : words[0] + " the " + string.Join(' ', words.Skip(1)));
    }

    /// <summary>The start of the clause that a match is in, without an opening quote.</summary>
    private static string ClauseBefore(string text, int index) =>
        Ands.Split(Segments.Split(Sentences.Split(text[..index].TrimEnd('"', '\'', '`', '(', '{'))[^1])[^1])[^1];

    /// <summary>The actions of a call the text orders: not one it forbids, leaves to Klives or only reports on
    /// ("check how fast POST /x is").</summary>
    private static InstructedActions Ordered(InstructedActions actions, string text, Match call)
    {
        if (actions == InstructedActions.None) return actions;
        string before = ClauseBefore(text, call.Index);
        string after = text[(call.Index + call.Length)..];
        if (Negated.IsMatch(before) || TellsKlivesTo.IsMatch(before)) return InstructedActions.None;
        bool called = CallsIt.IsMatch(before) || GivesArguments.IsMatch(after);
        if (TellsKlives.IsMatch(before)) return called ? actions & ~InstructedActions.Message : InstructedActions.None;
        bool mentioned = !called && (IsTheSubject.IsMatch(after) || Reports.IsMatch(before) && IsReportedOn.IsMatch(before));
        return mentioned ? InstructedActions.None : actions;
    }
}
