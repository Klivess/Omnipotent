using System.Text.RegularExpressions;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>
/// Whether a text tells KliveAgent to do something, for <see cref="ActionPolicy"/>'s verbs.
///
/// Each sentence is read clause by clause. How a clause opens decides what the clauses joined to it mean: after a
/// question ("should I keep the ETH and sell the BTC"), a ban ("don't buy, sell or trade") or something to look into
/// ("backtest this: buy the open, sell the close") they ask for nothing, and after a condition ("if it drops below 90k
/// buy £50") the instruction may follow without a comma. For what Klives types; a scheduled instruction is read by
/// <see cref="ScheduledRequestReader"/>.
/// </summary>
internal static class InstructionReader
{
    private const RegexOptions Words = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    // Text he pasted or quoted is not him asking: fenced blocks, ">" lines and quoted passages.
    private static readonly Regex Quoted = new(@"```[\s\S]*?(?:```|\z)|^[ \t]*>.*$|""[^""\n]*""|“[^”\n]*”", Words | RegexOptions.Multiline);
    // Not after a list number ("1. delete the logs").
    private static readonly Regex SentenceBreak = new(@"(?<=[.!?;][)\]'*]*)(?<!^[ \t]*\d+\.)[ \t]+|[\n\r]+", Words | RegexOptions.Multiline);
    private static readonly Regex Bullet = new(@"^(?:[-*•]|\d+[.)])\s+", Words);
    private static readonly Regex ClauseBreak = new(@"(?<!(?<![a-z])[a-z]):+(?=\s|$)|[,&]+|\s[-–—]\s|\b(?:and|then|but|also|so|after that|because)\b", Words);

    private const string Time = @"(?:\d{1,2}(?::\d\d)?\s*(?:am|pm)?|noon|midnight|midday)";
    private static readonly Regex LeadIn = new(
        // politeness and phrasing
        @"^(?:(?:please|pls|plz|kindly|now|just|also|then|so|first|next|finally|actually|instead|immediately|quickly|permanently|completely|fully|ok(?:ay)?|yes|yeah|yep|sure|alright|right|hey|hi|dude|bro|mate|man|kliveagent"
        + @"|go ahead|go|you can|you may|you should|you must|you need to|you have to|feel free to|why don'?t you|see if you can|if you can|(?:can|could|would|will) (?:you|u)"
        + @"|i(?:'d| would)? (?:want|need|like) (?:you )?to|i said(?: to)?|i told you to|let'?s|help me(?: to)?|try to|try and|make sure (?:to|you)|remember to|(?:don'?t|do not|never) (?:forget|hesitate) to|be sure to|(?:it'?s )?time to|need to"
        // a request passed on, as the agent writes them down for a scheduled run
        + @"|klives(?: has|'s)? (?:wants?|wanted|asked|told|needs?|instructed|expects?|would like|said)(?: for)? (?:you |me |kliveagent |the agent )?to|he(?: has|'s)? (?:wants?|wanted|asked|told|needs?|would like) you to"
        + @"|(?:as|per) klives(?:'s?)? (?:asked|requested|wanted|instructed|requests?|instructions?|orders?)|(?:your|the) (?:task|job|goal) is to)\b"
        // when
        + @"|(?:every|each) (?:other )?(?:\d+ )?\w+(?: at \S+)?|(?:at|by|before|after|around) " + Time + @"\b|in (?:\d+|an?|half an|a few|a couple of) \w+|in the (?:morning|afternoon|evening)\b"
        + @"|(?:tomorrow|today|tonight)(?: (?:morning|afternoon|evening|night))?(?: at \S+)?|(?:first thing|later)(?: (?:today|tomorrow|tonight|on))?\b|(?:this|next) (?:morning|afternoon|evening|week|weekend|month)\b"
        + @"|(?:(?:on|this|next) )?(?:mon|tues|wednes|thurs|fri|satur|sun)days?\b(?: (?:morning|afternoon|evening|night))?(?: at \S+)?"
        + @"|at the (?:end|start) of (?:the|each|every) \w+|once (?:a|per) (?:minute|hour|day|night|week|month|year)|(?:daily|hourly|weekly|nightly)\b"
        // with what
        + @"|(?:use|using|open|go to|log ?in(?:to)?|run|via)\b.{1,80}?\bto\b)[\s,]*", Words);

    // Asked of KliveAgent whatever came before it in the sentence.
    private static readonly Regex AskedAnew = new(@"^(?:please|pls|plz|kindly|(?:can|could|would|will) (?:you|u)|i(?:'d| would)? (?:want|need|like) you to|go ahead)\s+\w", Words);
    private static readonly Regex Contrast = new(@"^(?:just|instead|only)\b|\binstead$", Words);

    private const string Him = "(?:i|we|you|u|they|he|she|it|there|any\\w*|people|these|those)";
    private static readonly Regex Question = new(
        @"^(?:(?:how|what|who|whom|whose|which|where)(?:'?s|'?re)?|why(?! don'?t (?:you|we)\b)|(?:is|are|was|were|did|does|has|had|am)(?:n'?t)?|when(?:'s| (?:is|are|was|were|do|does|did|will|would|should|can|could|has|have))"
        + @"|(?:do|have|will|would|can|could)(?:n'?t)? (?!you\b|u\b)" + Him + @"|(?:do|have) (?:you|u)|(?:should|shall|may|might)(?:n'?t)? (?:i|we|you|they|he|she)"
        + @"|i(?:'m| am)? (?:wonder(?:ing)?|not sure|want to know|don'?t know)|wondering|any idea)\b", Words);
    // These also open an instruction ("do the backup", "have a look at the logs") or a condition ("should it drop").
    private static readonly Regex QuestionIfAsked = new(@"^(?:do|have(?! an? )|will|would|can|could|should|shall|may|might)(?:n'?t)?\b(?! (?:you|u)\b)", Words);
    private static readonly Regex AsksForAnAnswer = new(
        @"^(?:tell|show|teach|give|remind) (?:me|us)\b.*?\b(?:how (?:to|(?:i|we|you|they|people|one|he|she)\b)|whether|why|what happens|if (?:i|we)\b)"
        + @"|^(?:explain|describe|help me understand)\b.*?\b(?:how|whether|why|what happens|if)\b"
        // "check whether it is up and message Sam" is work to do, "check how to export it and delete it" a question
        + @"|^(?:find out|check|look up|see|work out)\b.*?\b(?:how (?:to|(?:i|we|you|they|people|one) (?:can|could|should|would|might))|whether (?:to|i|we)|what happens|if (?:i|we) should)\b", Words);

    // Something to look into: the rule, plan or advice joined to it is what it is about, not an order. "Then", "please",
    // "so" or a new sentence starts one.
    private const string Idea = @"(?:strateg(?:y|ies)|rules?|plans?|options?|ideas?|scenarios?|setups?|systems?|algo(?:rithm)?s?|signals?|approach(?:es)?|theory|thesis|logic|hypothes[ie]s)";
    private static readonly Regex Advice = new(
        @"^(?:recommend|suggest|advise)\b.*\b(?:what|which|whether|when|where|how)\b"
        + @"|^(?:tell|show|give|remind|advise|let) (?:me|us)\b.*?\b(?:when|what|which|where|who|how (?:much|many))\b.*?(?:\b(?:to|should|would|could|can(?! (?:find|see|get|tell)\b)|will|might|may|must)\b|\b(?:i|you|we|he|she|they)'d\b)"
        // someone else's words, and plans he is only stating
        + @"|^(?!(?:i|klives|you)\b)(?:[\w'.]+ ){1,4}?(?:(?:told|tells|telling|asked|advised|advises|urged) (?:me|us)|(?:says?|said|thinks?|reckons?|recommends?|recommended|suggests?|suggested|advises?|advised|claims?))(?: that)? (?:to|(?:i|we|you|one|people) (?:should|must|ought|need|have))\b"
        + @"|^(?:(?:some|most|many|other|a lot of) )?(?:people|traders|analysts|experts|influencers|reddit|twitter) (?:always |often |usually |all |keep )?(?:say(?:s|ing)?|said|recommend(?:s|ed)?|suggest(?:s|ed)?|reckon|think)\b"
        + @"|^(?:my|our|his|her|their|the|one|sam'?s)\b(?: \w+)? (?:plan|idea|strategy|thought|thinking|intention|aim|advice|suggestion|tip|recommendation)\b.{0,30}?(?:'s|\b(?:is|was|would be))(?: \w+)?? (?:to|that|for|we|i|hold|keep|buy|sell|\w+ing)\b|^(?:my|our) goal is to\b"
        + @"|^i(?:'m| am| was|'ve been| have been) (?:planning|intending|thinking|considering|tempted)\b|^i (?:plan|intend) (?:to|on)\b|^i(?:'m| am| was) going to (?=(?:hold|keep|buy|sell|trade|move|delete|remove|clear|wipe|send|message|email|post|tell)\b)", Words);
    // For money only: "backtest it and email Sam the result" does ask for the email.
    private static readonly Regex TriesAnIdea = new(@"^(?:back-?test|simulate|paper.?trade|recommend|suggest|advise|(?:run|do) (?:an? )?(?:\w+ )?(?:back-?test|simulation))\b|^(?:analy[sz]e|evaluate|assess|compare|review|critique|rate|consider|look at)\b.*\b" + Idea + @"\b", Words);
    // Work he may well want acted on ("review the logs and delete the old ones"): only for money does it cover what follows.
    private static readonly Regex Study = new(@"^(?:analy[sz]e|evaluate|assess|compare|review|critique)\b|^(?:tell|show|give|remind|advise|let) (?:me|us)\b.*?\b(?:when|what|which|where|who|how (?:much|many))\b", Words);
    private static readonly Regex IdeaBeforeColon = new(@"\b(?:" + Idea + @"|back-?tests?|simulations?|thoughts|opinions?|feedback)\b", Words);
    private static readonly Regex ChoiceBeforeColon = new(@"\b(?:options?|ideas?|suggestions?)\b", Words);
    private static readonly Regex WhatItFound = new(@"^\S+(?: (?:up|out|rid of))? (?:it|them|those|these|that|this|all|everything|any\w*|(?:the |all )*(?:\w+ ){0,2}(?:ones?|rest|others?))\b", Words);
    private static readonly Regex Amount = new(@"[£$€]\s?\d|\b\d[\d.,]*k?\s*(?:btc|eth|sol|shares?|coins?|units?|pounds?|quid|gbp|usd|dollars?|of)\b", Words);
    private static readonly Regex RuleStep = new(@"\b(?:when|whenever|if|once|at (?:the )?(?:open|close))\b", Words);
    private static readonly Regex Writes = new(@"^write\b", Words);
    private static readonly Regex Unsent = new(@"(?:\b(?:don'?t|do not|never|without|not)\s+(?:\w+\s+){0,2}?(?:send|sent|sending|post|posting|deliver)|\bbefore (?:you )?send(?:ing)?|\bhold off|\bfor me to (?:check|review|approve|send|read)|\b(?:let|show) me\b[^.\n]*\bfirst)\b", Words);
    private static readonly Regex Or = new(@"\bor\b", Words);

    private static readonly Regex BanOpens = new(
        @"^(?:(?:don'?t|do not|never)(?! (?:(?:forget|hesitate) to|wait|worry|ask me|bother asking)\b)|not|avoid|refrain|neither|nobody|under no circumstances|without(?! (?:asking|waiting|checking|needing|confirm\w*|permission|approval|delay|hesitation)\b)"
        + @"|no(?!\s*$| (?:need|problem|worries|matter|longer|rush)\b))\b", Words);
    private static readonly Regex Bans = new(
        @"\b(?:(?:you|we|it|they|nobody|no ?one) (?:(?:must|should|may|can|are|were)(?: not|n'?t)|cannot|are never)|(?:don'?t|do not|didn'?t|did not|doesn'?t|never) (?:want|need|ask(?:ed)?|tell|told|allow(?:ed)?|let)(?: for)? (?:you|it|him|them|any(?:one|body|thing))"
        + @"|not (?:asking|telling|allowed|supposed|permitted|authori[sz]ed)|(?:nobody|no ?one) (?:may|can|should|must)|make sure (?:not|nothing|nobody|no ?one)|without (?:trying|being|having) \w+)\b", Words);

    private static readonly Regex ConditionOpens = new(@"^(?:if|when(?:ever)?|once|after|as soon as|unless|until|in case|provided(?: that)?|assuming)\b(?! (?:a|per) (?:minute|hour|day|night|week|month|year)\b)", Words);
    // The condition is whole before the instruction starts: it has its own verb, is a short form ("if possible"), or
    // names a time ("after the export").
    private static readonly Regex WholeCondition = new(
        @"\b(?:is|are|was|were|has|have|had|gets?|got|goes|comes?|came)\b|'(?:s|re|ve)\b|\w+n't\b|^(?:not|if not)$|[<>≤≥=]\s*\S"
        + @"|^(?:i|you|we|they|he|she|it|(?:some|any|no|every) ?(?:one|body|thing))\s+\w"
        + @"|^(?:below|above|over|under|done|ready|possible|needed|necessary|required|successful|true|empty|full|available|complete|\w+ed)\b"
        + @"|^(?:(?:the|an?|my|your|his|her|our|their|any|all|this|that|its)\s+)?\S+\s+(?:\S+\s+)*?\w+(?:ed|[^s\W]s)\b", Words);
    private static readonly Regex AfterAnEvent = new(@"^(?:\S+\s+){0,3}(?:\S*[^s\s]|(?:sec(?:ond)?|min(?:ute)?|hour|hr|day|week|month)s)$", Words);
    // Words an instruction never directly follows: a subject, an article, a preposition or an auxiliary.
    private static readonly Regex NotBeforeAnInstruction = new(
        @"(?:^|\s)(?:to|i|you|we|they|who|that|which|can|could|will|would|should|may|might|must|do|does|did|not|never|cannot|\w+n'?t|\w+'(?:ll|d|s|re|ve)|the|an?|my|your|his|her|our|their|its|this|these|those"
        + @"|of|for|by|from|with|at|(?<!\b(?:comes?|came|goes|gets?|is|are|turned|switched) )(?:in|on)|or|any|some|no|new|last|first|next|open|later|also|ever|already|still|even|actually|really|always|usually|often"
        + @"|is|are|was|were|has|have|had|gets?|got|be|been|being|sends?|sent|receives?|says?|said|call(?:ed)?|word|limit|market|buy|sell|stop|people|users|customers|traders|buyers|sellers|bots)$", Words);
    private static readonly Regex Aside = new(@"^(?:(?:please|just|immediately|you (?:should|must|can|may|need to|have to)|(?:can|could|will|would) (?:you|u))\s+)+", Words);
    private static readonly Regex BanInside = new(@"(?<!\b(?:i|you|we|they)\s)\b(?:don'?t|do not|never)\b", Words);

    // "a bot that can buy" / "tell me what to sell": a verb with no object shares the one joined to it.
    private static readonly Regex EndsInAVerb = new(
        @"(?:^|\s)(?:(?:to|that|who|can|could|will|would|should|may|might|must|i|we|you|they|\w+n'?t|not|never|people|users|traders|bots|or) (?:buy|sell|delete|remove|send|wipe|erase|spend|withdraw|purchase|pay)"
        + @"|(?:can|could|will|would|should|may|might|must|i|we|they|\w+n'?t|not|never|or) (?:trade|order|email|message|post|text|ping|share|clear|reply|forward))$"
        + @"|\s(?:that|who|which) (?:buy|sell|trade|delete|remove|send|wipe|erase|withdraw|purchase|pay)\b", Words);
    private static readonly Regex OnTheSameThing = new(@"^\S+(?: (?:up|out|rid of))? (?:it|them|those|these|that|this|him|her|all|everything|everyone)\b", Words);
    // "the job will copy the files" goes on after "and" with the same subject.
    private static readonly Regex Describes = new(@"^(?:the|an?|my|your|our|his|her|their|it|he|she|they|we|this|that|these|those|i)\b.*?\b(?:will|would|can|could|should|might|may|must|does|did)(?:n'?t| not)? (?!be\b|have\b)\w", Words);

    private enum Joined { Nothing, Question, Ban, Condition, Verb, Subject, Advice, Study, Rule }

    private static readonly Regex KlivesQuoted = new(@"\bklives(?:'s?)?(?: \w+)? (?:said|says|asked|wrote|told|wants?|requested|request|instructions?|words|message)\b[^""“\n]{0,40}$", Words);
    private static readonly Regex BlankLine = new(@"\n[ \t]*\n", RegexOptions.Compiled);
    private const string Blank = "¶";

    /// <summary>The text without what it quotes. <paramref name="keepKlivesWords"/> keeps a passage given as his words.</summary>
    internal static string WithoutQuotes(string text, bool keepKlivesWords = false)
    {
        text = text.Replace('’', '\'').Replace("\r\n", "\n");
        return Quoted.Replace(text, m => keepKlivesWords && m.Value[0] is '"' or '“' && KlivesQuoted.IsMatch(text[..m.Index]) ? m.Value.Trim('"', '“', '”') : " x ");
    }

    internal static string[] Sentences(string text) => SentenceBreak.Split(text);
    internal static int BulletLength(string sentence) => Bullet.Match(sentence).Length;

    /// <summary>Whether a clause of the text tells KliveAgent to do the thing, rather than mentioning it.
    /// <paramref name="money"/>: the verb buys, sells or arms.</summary>
    internal static bool AsksFor(Regex verb, string? goal, bool money = false)
    {
        if (string.IsNullOrWhiteSpace(goal)) return false;
        string text = WithoutQuotes(goal);
        bool unsent = Unsent.IsMatch(text);
        var overList = Joined.Nothing;   // "Never do these:" and "Should I:" speak for the list under them
        bool headed = false, justHeaded = false;   // a rule given line by line: "Backtest this:" and its steps
        foreach (string line in Sentences(BlankLine.Replace(text, "\n" + Blank + "\n")))
        {
            string sentence = line.Trim();
            if (sentence.Length == 0) continue;
            if (sentence == Blank)
            {
                if (overList == Joined.Rule && !justHeaded) (overList, headed) = (Joined.Nothing, false);
                continue;
            }
            int bullet = BulletLength(sentence);
            if (bullet == 0 && !(overList == Joined.Rule && (headed || (RuleStep.IsMatch(sentence) && !Amount.IsMatch(sentence))))) overList = Joined.Nothing;
            var open = overList;
            bool heads = sentence.TrimEnd('*').EndsWith(':');
            if (AsksIn(verb, sentence[bullet..], money, unsent, ref open)) return true;
            if ((heads && open is Joined.Question or Joined.Ban) || open == Joined.Rule) overList = open;
            headed = open == Joined.Rule && (heads || headed);
            justHeaded = heads;
        }
        return false;
    }

    private static bool AsksIn(Regex verb, string sentence, bool money, bool unsent, ref Joined open)
    {
        bool asked = sentence.TrimEnd(' ', ')', ']', '\'', '*').EndsWith('?');
        bool either = asked && Or.IsMatch(sentence);   // "sell the ETH or keep it?"
        sentence = sentence.TrimEnd(' ', '.', '!', '?', ';', ')', ']', '\'', '*');
        string joint = "";
        int from = 0;
        foreach (var (end, next, text) in ClauseBreak.Matches(sentence).Select(m => (m.Index, m.Index + m.Length, m.Value)).Append((sentence.Length, sentence.Length, "")))
        {
            string clause = Regex.Replace(sentence[from..end], @"\s+", " ").Trim(' ', '*', '(', ')', '[', ']', '\'', '-', '•');
            if (clause.Length > 0)
            {
                if (AsksInClause(verb, clause, joint.ToLowerInvariant(), asked, either, money, unsent, ref open)) return true;
                if (text.StartsWith(':') && (open is Joined.Advice or Joined.Study || (open is Joined.Nothing or Joined.Verb or Joined.Subject && (money ? IdeaBeforeColon : ChoiceBeforeColon).IsMatch(clause)))) open = Joined.Rule;
                joint = "";
            }
            joint += " " + text.Trim();
            from = next;
        }
        return false;
    }

    private static bool AsksInClause(Regex verb, string clause, string joint, bool asked, bool either, bool money, bool unsent, ref Joined open)
    {
        bool and = joint.Contains("and") || joint.Contains('&'), comma = joint.Contains(',');
        bool turns = joint.Contains("but") || joint.Contains("so") || (comma && joint.Contains("then"));
        bool anew = AskedAnew.IsMatch(clause);
        switch (open)
        {
            case Joined.Question when !anew && !(comma && ConditionOpens.IsMatch(clause)):
            case Joined.Ban when !anew && !turns && !Contrast.IsMatch(clause):
                return false;
            case Joined.Verb when !anew && !turns && (and || comma) && !OnTheSameThing.IsMatch(clause):
                return false;
            case Joined.Subject when !anew && !turns && and:
                return false;
            case Joined.Advice when !anew && !joint.Contains("then") && !joint.Contains("so"):
            case Joined.Study when !anew && !joint.Contains("then") && !joint.Contains("so") && !ConditionOpens.IsMatch(clause) && !(and && WhatItFound.IsMatch(clause)):
            case Joined.Rule when !anew && !(joint.Contains("then") && (!money || Amount.IsMatch(clause))):
                return false;
            case Joined.Condition when !anew && and && !joint.Contains("then"):
                return AsksAfterCondition(verb, clause, clause, asked, ref open);
        }
        open = Joined.Nothing;

        for (string rest = clause; rest.Length > 0;)
        {
            if (Question.IsMatch(rest) || (asked && QuestionIfAsked.IsMatch(rest)) || AsksForAnAnswer.IsMatch(rest)) { open = Joined.Question; return false; }
            if (BanOpens.IsMatch(rest)) { open = Joined.Ban; return false; }
            if (Advice.IsMatch(rest) || (money && TriesAnIdea.IsMatch(rest))) { open = Joined.Advice; return false; }
            if (verb.IsMatch(rest) && !(unsent && Writes.IsMatch(rest)))
            {
                if (!either || anew) return true;
                open = Joined.Question;
                return false;
            }
            if (money && Study.IsMatch(rest)) { open = Joined.Study; return false; }
            var head = ConditionOpens.Match(rest);
            if (head.Success && AsksAfterCondition(verb, rest[head.Length..].Trim(), rest, asked, ref open)) return true;
            var lead = LeadIn.Match(rest);
            if (!lead.Success || lead.Length == 0)
            {
                if (!head.Success)
                    open = Bans.IsMatch(rest) ? Joined.Ban : EndsInAVerb.IsMatch(rest) ? Joined.Verb : Describes.IsMatch(rest) ? Joined.Subject : Joined.Nothing;
                return false;
            }
            open = Joined.Nothing;
            rest = rest[lead.Length..].TrimStart();
        }
        return false;
    }

    /// <summary>An instruction that follows its condition with no comma: "when the export is done email Sam the link".</summary>
    private static bool AsksAfterCondition(Regex verb, string text, string clause, bool asked, ref Joined open)
    {
        var ban = BanInside.Match(text);
        if (ban.Success) text = text[..ban.Index];
        bool afterEvent = clause.StartsWith("after ", StringComparison.OrdinalIgnoreCase);
        for (int at = text.IndexOf(' ') + 1; at > 0 && at < text.Length; at = text.IndexOf(' ', at) + 1)
        {
            var aside = Aside.Match(text[at..]);
            if (!verb.IsMatch(text[(at + aside.Length)..])) continue;
            if (asked && !aside.Success) continue;   // "if it hits 40 sell it?" asks whether to
            string before = text[..at].TrimEnd();
            if ((before.Equals("not", StringComparison.OrdinalIgnoreCase) || !NotBeforeAnInstruction.IsMatch(before))
                && (WholeCondition.IsMatch(before) || (afterEvent && AfterAnEvent.IsMatch(before)))) return true;
        }
        open = ban.Success ? Joined.Ban : EndsInAVerb.IsMatch(text) ? Joined.Verb : Joined.Condition;
        return false;
    }
}
