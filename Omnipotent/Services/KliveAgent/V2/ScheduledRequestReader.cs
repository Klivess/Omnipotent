using System.Text.RegularExpressions;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>
/// What a scheduled instruction may do when it fires. KliveAgent writes these down in its own words and nobody is there
/// when they run, so a phrase misread as "not asked" is work that silently never happens; whether Klives asked for it is
/// checked when the task is scheduled. So, unlike <see cref="InstructionReader"/>, the action's verb counts anywhere in a
/// sentence and in any form ("place a buy", "wants them deleted"), unless that verb is banned ("don't buy, sell or
/// trade") or the sentence is a question.
/// </summary>
internal static class ScheduledRequestReader
{
    private const RegexOptions Words = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    // KliveAgentScheduler.ComposeFireMessage's words around the instruction.
    private static readonly Regex Preface = new(@"^\s*⏰[^\n]*\n[^\n]*?\(it is delivered to Klives\):", Words);
    // "remind Klives to pay the rent" is a message; the paying is his.
    private static readonly Regex HisToDo = new(@"(\bremind(?:ing)?\s+(?:\S+\s+){1,3}?(?:to|that|about)\b)[^,;.\n]*?(?=[,;.\n]|\b(?:and|then)\b|$)", Words);

    // ── The verbs ──

    // Before or after a word that is a verb and a noun: what makes it the noun ("the last order", "order history").
    private const string NotTheNoun = @"(?<!\b(?:the|an?|any|my|his|her|their|your|our|its|each|every|no|per|in|for|check|read)\s+(?:(?:new|open|latest|last|first|next|old|pending|market|limit|stop|unread|incoming|recent|single|big|small|test|previous|same)\s+)*)\b";
    private const string NotAnOrder = @"(?!-\w|\s+(?:history|counts?|status(?:es)?|flow|volumes?|book|ids?|numbers?|types?|lock|pnl|performance|stats|statistics|results?|outcomes?|logs?|sizes?|signals?|is|are|was|were|has|have|had|fills?|filled|by|them by|it by)\b)";
    private const string NotAPost = @"(?!-\w|\s+(?:history|counts?|queue|ids?|is|are|was|were|has|have|had|from|comes?|arrives?)\b(?!.*\b(?:to|in|on)\b))";
    private const string NotFiles = @"(?!\s+(?:the |my |these |those |all |any |old )*(?:files?|photos?|folders?|images?|videos?|data|logs?|recordings?|backups?)\b)";
    private const string Channel = @"\b(?:discord|e-?mail|dm|telegram|whatsapp|sms|text|klivechat)\b";
    // "should be deleted", "wants the old ones deleted", "make sure it is deleted"; not "how many were deleted".
    private const string Passive = @"(?<=\b(?:be(?:\s+\w+ly)?\s+|(?:gets?|getting|have|having|wants?|wanted|needs?|needed|requests?|requested|asked for|likes?|expects?|see)\b[^,;]{0,60}?\s|(?:make sure|ensure|see that)\b[^,;]{1,80}?\b(?:is|are)\s+)(?<!\b(?:was|were|been|has|have|had|already|the)\s+))";

    private static readonly Regex Delete = new(
        @"\b(?:delet|remov|wip|purg|eras|prun|revok|nuk|truncat)(?:e|es|ing)\b|\b(?:uninstall|destroy)(?:s|ing)?\b|" + NotTheNoun + @"(?:trash|reset)(?:t?ing)?\b"
        + @"|(?<!\b(?:is|are|was|were|be|looks?|comes? back|came back)\s+)\bclean(?:s|ing)?(?:[ -]?(?:up|out))?\b"
        + @"|(?<!\b(?:is|are|was|were|be|an?|very|not|it|all)\s+)\bclear(?:s|ing)?\b(?!\s+(?:explanation|answer|summary|picture|up (?:what|why|how)|enough|that|and concise)\b)"
        + @"|(?<!\b(?:an?|any|the|big|price|sharp|further)\s+)\bdrop(?:ping)?\b(?!\s+(?:\S+\s+an?\s+(?:message|note|line|dm|e-?mail)\b|me|us|below|under|to|in|by|of|rate|rates|off|from|more|another|[£$€\d]))"
        + @"|\b(?:get|getting) rid of\b|\bfree(?:ing)?\s+(?:up\b|(?:some|more|at least|\d)[^,;]{0,30}?(?:\bup\b|\bspace\b|[GMT]B\b))|\bempty(?:ing)?\s+(?:the|my|all|out|it|that|this|its|any)\b"
        + @"|\b(?:run|do|perform|start|carry out|trigger)\b[^,;]{0,30}\b(?:deletion|removal|purge|wipe)\b"
        + "|" + Passive + @"(?:deleted|removed|wiped|purged|erased|pruned|revoked|nuked|truncated|uninstalled|destroyed|trashed|reset|cleaned|cleared|emptied|dropped)\b", Words);

    private static readonly Regex Spend = new(
        @"\b(?:buy|sell)(?:s|ing)?\b(?!-\w|\s+(?:signals?|pressure|side|volumes?|walls?|zones?|ratings?)\b)"
        + "|" + NotTheNoun + @"(?:order|trade|(?<!\border )book|deposit|purchase)\b" + NotAnOrder + "|" + NotTheNoun + @"transfer(?:ring)?\b" + NotFiles + NotAnOrder
        + @"|\b(?:ordering|purchasing|depositing|booking|withdraw(?:s|ing)?|relist(?:s|ing)?|liquidat(?:e|es|ing)|rebalanc(?:e|es|ing)|invest(?:ing)?|dca)\b|\btrading\s+(?:[£$€\d]|(?:btc|eth|sol|into|out of|between)\b)"
        + @"|\bconvert(?:ing)?\b[^,;]{0,30}?(?:[£$€]\s?\d|\b(?:btc|eth|sol|usd[ct]?|gbp|eur)\b)|\bpay(?:s|ing)?\b(?!\s+attention)|\b(?:make|do|process|submit|complete|authori[sz]e|settle)\b[^,;]{0,40}\bpayments?\b"
        + @"|\bspend(?:ing)?\s+(?!(?:some |more |a few |an? |the )*(?:time|hours?|minutes?|days?|effort))(?:[£$€\d]|(?:up to|no more|at most|the|it|all|half|some|about|around|a)\b)"
        + @"|\blist(?:ing|ed)?\b(?:\s+it\b|.{1,60}?(?:\bfor sale\b|\bat [£$€]?\d|\bon (?:the )?(?:steam|market|community market|csfloat|skinport|ebay|buff)\b))"
        + @"|\bcheck(?:ing)? out(?=\s+(?:the |my |your )?(?:cart|basket)|\s*$)|\bcheckout\b(?!\s+(?:the |a )?(?:branch|master|main|-))"
        + @"|\b(?:plac(?:e|ing)|submit(?:ting)?|put(?:ting)? in|cancel(?:l?ing)?|reject(?:ing)?|propos(?:e|ing)|approv(?:e|ing)|execut(?:e|ing)|mak(?:e|ing)|complet(?:e|ing)|enter(?:ing)?|open(?:ing)? an?)\b[^,;]{1,40}?\b(?:orders?|trades?|bids?|purchases?|deposits?|withdrawals?)\b"
        + @"|\b(?:halt|stop|paus|resum|start|keep)(?:e|p?ing)?\s+(?:all |the |live )*trading\b"
        + @"|\b(?:hit|pull|trip|engage|release|reset|turn (?:on|off)|enable|disable|switch (?:on|off)|set|raise|lower|change|increase|reduce|cut|trim|enter|leave|exit)(?:t?ing)?\b.{0,40}\b(?:kill ?switch|safe mode|risk limits?|exposure|positions?)\b"
        + @"|\b(?:clos(?:e|ing)\b.{0,40}|open(?:ing)?\s+(?:an?|the)\s.{0,30})\bpositions?\b|\bpositions?\b.{0,40}\bclosed\b|\btak(?:e|ing) profits?\b|\bgo(?:ing)? (?:long|short)\b"
        + @"|\bconnect(?:ing)?\b.{0,40}\b(?:venue|exchange|broker)\b|\barm(?:ing)?\s+(?:the|it|this|that|my|all|\S+\s+(?:deployment|strategy))\b|\bpromot(?:e|es|ing)\b"
        + @"|\b(?:go|(?:deploy|put|take|make|start|turn|set|run)\b.{1,60}?)\s+live\b(?=\s*$|\s*[,;]|\s+(?:trading|mode|now|again|on|if|when|once|with)\b)"
        + "|" + Passive + @"(?:bought|sold|paid|purchased|ordered|traded|transferred|deposited|withdrawn|liquidated|relisted|placed|cancel?led|armed|promoted)\b", Words);

    private static readonly Regex Message = new(
        @"\bsend(?:s|ing)?\b|" + NotTheNoun + @"(?:message|dm|ping|post|e-?mail|mail|contact|tweet)\b" + NotAPost + "|" + NotTheNoun + @"text\b(?!\s+(?:in|on|files?|of|from|is|was)\b)"
        + @"|\b(?:messaging|dm'?ing|pinging|posting|e-?mailing|mailing|contacting|texting|tweeting)\b"
        + "|" + NotTheNoun + @"(?:reply|respond)(?:ing)?\b(?!\s+(?:with|in|only|just|briefly|using|as)\b(?!.*\bto (?!me\b|do\b)))" + NotAPost
        + @"|\b(?:tell|remind)(?:s|ing)?\s+(?!(?:me|us|yourself)\b(?!.*" + Channel + @"))|\blet(?:ting)?\s+(?!(?:me|us)\b(?!.*" + Channel + @"))\w+(?:\s+\w+)?\s+know\b"
        + @"|\bask(?:ing)?\s+(?!(?:me|us|yourself|klives|him|anyone|for|permission|approval|first|again|before|whether|if|to|and|or|questions?)\b)\w"
        + @"|(?<!\b(?:logs?|it|they|people|would|does|to|i|you|will)\s+)\bsay\b(?!\s+(?:what|why|how|if|whether|which|when)\b)"
        + @"|\b(?:announc(?:e|es|ing)|notif(?:y|ies|ying)|inform(?:s|ing)?|react(?:ing)?|broadcast(?:ing)?|publish(?:es|ing)?)\b|\bshar(?:e|ing)\b(?!\s+(?:prices?|counts?|of)\b)|(?<!\b(?:mov(?:e|ing)|go(?:ing)?|look(?:ing)?|fast|step)\s+)\bforward(?:ing)?\b"
        + @"|\balert(?:ing)?\s+(?:him|her|them|everyone|klives|sam|the (?:team|group|channel|server))\b|\breach(?:ing)? out to\b|\bheads[- ]up\b|\bdrop(?:ping)?\s+\S+\s+an?\s+(?:message|note|line|dm|e-?mail)\b"
        + @"|\bwrit(?:e|ing)\s+to\s+(?!(?:the |a |an |my )?(?:files?|disk|logs?|folder|database|db|json|csv|klivecloud)\b)|\bwrite\b.{0,60}\b(?:e-?mail|message|dm|reply)\b.{0,40}\bto\b"
        + "|" + Passive + @"(?:sent|messaged|posted|e-?mailed|mailed|notified|told|informed|announced|published|shared|forwarded|texted|contacted|pinged|reminded)\b", Words);

    // ── Bans ──

    private const string AnyVerb = @"(?:(?:delet|remov|wip|purg|eras|plac|mov|renam|chang|clos|writ|creat|updat|shar|trad|messag|purchas|liquidat|archiv|promot|restor)(?:e|es|ed|ing)"
        + @"|(?:buy|sell|order|cancel|deposit|withdraw|transfer|spend|pay|clear|clean|drop|reset|uninstall|destroy|send|e-?mail|mail|post|dm|ping|text|repl[yi]|respond|contact|notif[yi]|tell|publish|forward|edit|modify|touch|open|copy|alter|restart|stop|start|run|overwrite|arm|react|announce)(?:e?s|e?d|[pt]?ing)?)";
    private static readonly Regex Bans = new(
        @"\b(?:don'?t|do not|never|(?:must|should|may|shall)(?:\s+not|n'?t)|(?<!\b(?:if|when|whenever|unless|once)\b[^,;]*)(?:cannot|can'?t|(?:can|could|will|would) not|won'?t)"
        + @"|(?:doesn'?t|does not|didn'?t|did not)\s+(?:want|allow|like)|not\s+(?:to|(?:allowed|permitted|supposed|authori[sz]ed)\s+to)|(?:to|and|but)\s+not|avoid|refrain from|under no circumstances|(?:without|no)(?=\s+\w+ing\b)"
        + @"|(?:no|nothing|none|nobody)\b[^,;]{0,40}?\b(?:should|must|may|can|is to|are to)|stop(?=\s+(?:buying|selling|deleting|removing|posting|sending|messaging|emailing|pinging)\b))(?=$|[\s:,.])", Words);
    // A ban on asking, waiting or forgetting is a push to act, not a ban on the action.
    private static readonly Regex NotABan = new(
        @"^(?:(?:ever|even|need|have|want|bother|try|to|be|being|get|getting|any|further)\s+)*(?:(?:just|only|simply|wait|hesitat|forget|worry|delay|hold (?:back|off)|stop|skip|miss|fail|panic|requir|seek|request|prompt|interrupt|disturb|second-guess|overthink|afraid|shy|approval|permission|confirmation)\w*"
        + @"|check(?:ing)?\s+(?:with|in|back)|confirm(?:ing)?(?=\s*(?:$|[,;]|(?:with|first|before|again)\b))|ask(?:ed|ing)?(?=\s*(?:$|[,;]|(?:me|us|klives|him|anyone|for|permission|approval|first|again|before|whether|if|and|just|the user|to)\b)))", Words);
    private static readonly Regex BanAside = new(@"^\s*(?:,?\s*(?:under any circumstances|at any (?:time|point)|ever|please)\s*,?\s*)?", Words);
    private static readonly Regex BanEnds = new(@"\b(?:but|just|instead|only|then|however|except|unless|otherwise|if|when(?:ever)?|once|until|because)\b|;|(?<!\b[a-z]):(?=\s|$)|\s[-–—]\s|[()]", Words);
    private static readonly Regex BansTheList = new(@"^\s*(?:do\s*)?$|\b(?:these|following|any of|things|actions)\b", Words);
    private static readonly Regex OrVerb = new(@"\b(?:or|nor)\s+(?:(?:to|even|otherwise|ever)\s+)?" + AnyVerb + @"\b", Words);
    private static readonly Regex BareVerb = new(@"^\s*" + AnyVerb + @"\s*$", Words);
    private static readonly Regex GoesOn = new(@"^\s*(?:and|&)\s|\bany(?:thing|one|body)\b", Words);

    // ── Questions ──

    private static readonly Regex QuestionWord = new(@"^\s*(?:how|why|who|what|which)\b", Words);
    private static readonly Regex QuestionEnds = new(@"[,;]|(?<!\b[a-z]):(?=\s)|\s[-–—]\s|\bthen\b", Words);
    private static readonly Regex Requests = new(@"\b(?:(?:can|could|would|will) (?:you|u)|please)\b", Words);

    /// <summary>Which of the held kinds of action the instruction tells the run to take.</summary>
    internal static (bool Delete, bool Spend, bool Message) Read(string? instruction)
    {
        bool delete = false, spend = false, message = false;
        string text = HisToDo.Replace(InstructionReader.WithoutQuotes(Preface.Replace(instruction ?? "", ""), keepKlivesWords: true), "$1");
        bool bannedList = false;
        foreach (string line in InstructionReader.Sentences(text))
        {
            string sentence = line.Trim();
            if (sentence.Length == 0) continue;
            int bullet = InstructionReader.BulletLength(sentence);
            if (bullet == 0) bannedList = false;
            if (bannedList) continue;
            sentence = sentence[bullet..];

            int from = 0;
            if (sentence.TrimEnd(' ', ')', '\'', '*').EndsWith('?'))
            {
                if (!Requests.IsMatch(sentence)) continue;
            }
            else if (QuestionWord.IsMatch(sentence))
            {
                var end = QuestionEnds.Match(sentence);
                from = end.Success ? end.Index : sentence.Length;
            }
            var banned = BannedIn(sentence, out bannedList);
            bool Asks(Regex verb) => verb.Matches(sentence, from).Any(m => !banned.Any(b => m.Index >= b.From && m.Index < b.To));
            delete |= Asks(Delete);
            spend |= Asks(Spend);
            message |= Asks(Message);
        }
        return (delete, spend, message);
    }

    /// <summary>The stretches of a sentence a ban covers, and whether it goes on to the list under it ("Do not:").</summary>
    private static List<(int From, int To)> BannedIn(string sentence, out bool list)
    {
        list = false;
        var banned = new List<(int, int)>();
        foreach (Match ban in Bans.Matches(sentence))
        {
            int from = ban.Index + ban.Length;
            from += BanAside.Match(sentence[from..]).Length;
            string rest = sentence[from..];
            if (NotABan.IsMatch(rest)) continue;
            var end = BanEnds.Match(rest);
            string scope = end.Success ? rest[..end.Index] : rest;
            if (end.Success && end.Value == ":" && BansTheList.IsMatch(scope))
            {
                list = rest[(end.Index + 1)..].Trim(' ', '*').Length == 0;
                banned.Add((from, sentence.Length));
                continue;
            }
            banned.Add((from, from + ReachOf(scope)));
        }
        return banned;
    }

    /// <summary>How far a ban reaches: over a list ("rename, delete or move anything"), else to its first comma
    /// ("don't touch the ETH, sell the BTC").</summary>
    private static int ReachOf(string scope)
    {
        int CommaAfter(int at) => scope.IndexOf(',', at) is var comma && comma < 0 ? scope.Length : comma;
        if (OrVerb.Matches(scope).LastOrDefault() is { } last) return CommaAfter(last.Index + last.Length);
        int from = 0, to = CommaAfter(0);
        while (to < scope.Length)
        {
            int next = CommaAfter(to + 1);
            string piece = scope[(to + 1)..next];
            if (!GoesOn.IsMatch(piece) && !BareVerb.IsMatch(piece)) break;
            if (!BareVerb.IsMatch(Regex.Replace(scope[from..to], @"^\s*and\s", "")) && !Regex.IsMatch(piece, @"\bany(?:thing|one|body)\b", RegexOptions.IgnoreCase)) break;
            from = to + 1;
            to = next;
        }
        return to;
    }
}
