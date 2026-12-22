using System.Text.RegularExpressions;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>Whether an action runs now, waits for Klives, or never runs.</summary>
internal enum PolicyVerdict { Allow, Hold, Refuse }

internal sealed record PolicyDecision(PolicyVerdict Verdict, string? Reason)
{
    public static readonly PolicyDecision Allowed = new(PolicyVerdict.Allow, null);
    public static PolicyDecision HoldFor(string reason) => new(PolicyVerdict.Hold, reason);
    public static PolicyDecision RefuseFor(string reason) => new(PolicyVerdict.Refuse, reason);
}

/// <summary>
/// Klives's rule (29 Nov 2026): his request is the approval. KliveAgent asks first only before deleting data,
/// spending money, or messaging someone he didn't name, and asking for one of those in the goal IS the
/// approval ("delete the temp files" deletes them). Enforced here, where actions happen, not in the prompt:
/// v1 stopped to ask about everything ("Want me to…?" ended 30 % of its replies) while its real gates
/// blocked things he had asked for.
///
/// Asking means an instruction: a clause that starts with the verb ("delete the old logs", "can you sell it"),
/// not the word anywhere ("how are my orders doing?" asks for nothing). Whose words the goal holds, and what a
/// "yes" to a held action allows, is <see cref="V2RunAuthority"/>'s part.
///
/// Hard lines that no goal unlocks: writing under the source tree or the server build (he said: no editing
/// source and rebuilding), starting the update that rebuilds and restarts the server, changing KliveAgent's own permissions, policy or audit, and serving anything on
/// all network interfaces (in October a password was served that way).
/// </summary>
internal static class ActionPolicy
{
    private const RegexOptions Words = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    // Text he pasted or quoted is not him asking: fenced blocks, ">" lines and quoted passages.
    private static readonly Regex Quoted = new(@"```[\s\S]*?(?:```|\z)|^[ \t]*>.*$|""[^""\n]*""|“[^”\n]*”", Words | RegexOptions.Multiline);
    private static readonly Regex ClauseBreak = new(@"[.!?;:]+(?=\s|$)|[\n\r,&]+|\s[-–—]\s|\b(?:and|then|but|also|so|after that|because)\b", Words);
    private static readonly Regex LeadIn = new(
        // politeness and phrasing
        @"^(?:(?:please|pls|plz|kindly|now|just|also|then|so|first|next|finally|actually|immediately|quickly|permanently|completely|fully|ok(?:ay)?|yes|yeah|yep|sure|alright|right|hey|hi|dude|bro|mate|man|kliveagent"
        + @"|go ahead|go|you can|you may|you should|you must|you need to|you have to|feel free to|why don'?t you|see if you can|if you can|(?:can|could|would|will) (?:you|u)"
        + @"|i(?:'d| would)? (?:want|need|like) (?:you )?to|i said(?: to)?|i told you to|let'?s|help me(?: to)?|try to|try and|make sure (?:to|you)|remember to|be sure to|(?:it'?s )?time to|need to)\b"
        // when
        + @"|(?:every|each) (?:other )?(?:\d+ )?\w+(?: at \S+)?|at (?:\d{1,2}(?::\d\d)?\s*(?:am|pm)?|noon|midnight)\b|in (?:\d+|an?|half an|a few|a couple of) \w+"
        + @"|(?:tomorrow|today|tonight)(?: (?:morning|afternoon|evening|night))?(?: at \S+)?|on (?:mon|tues|wednes|thurs|fri|satur|sun)days?\b|once (?:a|per) \w+|(?:daily|hourly|weekly|nightly)\b"
        // with what
        + @"|(?:use|using|open|go to|log ?in(?:to)?|run|via)\b.{1,80}?\bto\b)[\s,]*", Words);

    // After a verb that is also a noun, words that make it the noun ("order history", "sell pressure", "post count").
    private const string NotANoun = @"(?!\s+(?:history|counts?|status(?:es)?|lists?|logs?|values?|rates?|volumes?|sizes?|ids?|numbers?|stats|statistics|flow|details?|limits?|types?|signals?|orders|pressure|side|walls?"
        + @"|prices?|performance|records?|reports?|summary|summaries|ideas?|engine|is|are|was|were|has|have|had|of|from)\b(?!.*\bto\b))";
    private static readonly Regex DeleteVerb = new(
        @"^(?:(?:delete|remove|wipe|purge|uninstall|erase|destroy|revoke|get rid of|free up|nuke|prune|trash|reset|clean(?: up| out)?)\b"
        + @"|clear\b(?!\s+(?:explanation|answer|summary|up (?:what|why|how)|enough)\b)|drop\b(?!\s+(?:me|us|in|rate|off)\b)|empty (?:the|my|all|out|it|that|this)\b"
        + @"|(?:start|keep|finish) (?:deleting|removing|clearing|wiping|cleaning)\b|(?:get|i want|i need|have)\b(?!.*\bbeen\b)(?!\s+(?:you|they|we|i|it)\b).{1,60}\b(?:deleted|removed|cleared|wiped)\b)", Words);
    private static readonly Regex SpendVerb = new(
        @"^(?:(?:buy|sell|order(?!.*\bby\b)|trade|book|deposit|withdraw|purchase|relist|liquidate)\b" + NotANoun
        + @"|pay\b(?!\s+attention)|spend\b(?!\s+(?:some |more |a few |an? |the )*(?:time|hours?|minutes?|days?|effort))|transfer\b(?!\s+(?:the |my |these |those |all )*(?:files?|photos?|folders?|images?|videos?|data|logs?))" + NotANoun
        + @"|check ?out(?=\s+(?:the |my |your )?(?:cart|basket)|\s*$)|list\b.{1,60}?\b(?:for sale|at [£$€]?\d|on (?:steam|the market|csfloat|skinport|ebay|buff)\b)"
        + @"|(?:start|keep) (?:buying|selling|trading)\b|(?:place|submit|put in|cancel|reject|propose|approve)\b.{1,40}?\b(?:orders?|trades?|bids?)\b"
        + @"|(?:halt|stop|pause|resume|start) (?:all |the |live )*trading\b|(?:hit|pull|trip|engage|release|reset|turn (?:on|off)|enable|disable|switch (?:on|off)|set|raise|lower|change|increase|reduce|enter|leave|exit)\b.{0,40}\b(?:kill ?switch|safe mode|risk limits?|exposure|positions?)\b"
        + @"|close\b.{0,40}\bpositions?\b|connect\b.{0,40}\b(?:venue|exchange|broker)\b|arm\b|promote\b"
        + @"|(?:go|(?:deploy|put|take|make|start|turn|set|run)\b.{1,60}?)\s+live\b(?=\s*$|\s+(?:trading|mode|now|again|on)\b))", Words);
    private static readonly Regex MessageVerb = new(
        @"^(?:send\b(?!\s+(?:me|us)\b(?!.*\b(?:discord|e-?mail|dm|telegram|whatsapp|sms|text|message|klivechat)\b))"
        + @"|(?:message|dm|ping|post|email|e-mail|mail|contact|tweet)\b" + NotANoun + @"|text\b(?!\s+(?:in|on|files?|of|from|is|was)\b)"
        + @"|(?:reply|respond)\b(?!\s+(?:with|in|only|just|briefly|using|as)\b(?!.*\bto (?!me\b|do\b)))" + NotANoun
        + @"|tell (?!me\b|us\b)|ask (?!me\b|us\b|yourself\b)|let (?!me\b|us\b)\w+(?: \w+)? know\b|say\b(?!\s+(?:what|why|how|if|whether|which|when)\b)|remind (?!me\b|us\b)"
        + @"|(?:announce|notify|inform|react|broadcast|forward|publish|share)\b|write to (?!(?:the |a |an |my )?(?:files?|disk|logs?|folder|database|db|json|csv|klivecloud)\b)|reach out to\b"
        + @"|write\b.{0,60}\b(?:e-?mail|message|dm|reply)\b.{0,40}\bto\b|(?:start|keep) (?:sending|messaging|posting)\b|(?:get|have)\b(?!.*\bbeen\b)(?!\s+(?:you|they|we|i|it)\b).{1,60}\b(?:sent|posted)\b)", Words);

    /// <summary>Whether a clause of the goal tells KliveAgent to do the thing, rather than mentioning it.</summary>
    private static bool AsksFor(Regex verb, string? goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return false;
        foreach (string part in ClauseBreak.Split(Quoted.Replace(goal, " x ")))
        {
            string clause = part.Trim(' ', '\t', '*', '(', ')', '[', ']', '\'', '-', '•');
            while (clause.Length > 0)
            {
                if (verb.IsMatch(clause)) return true;
                var lead = LeadIn.Match(clause);
                if (!lead.Success || lead.Length == 0) break;
                clause = clause[lead.Length..].TrimStart();
            }
        }
        return false;
    }

    internal static bool AsksToDelete(string? goal) => AsksFor(DeleteVerb, goal);
    internal static bool AsksToSpend(string? goal) => AsksFor(SpendVerb, goal);
    internal static bool AsksToMessage(string? goal) => AsksFor(MessageVerb, goal);

    /// <summary>For a route call, from the route's safety class and the goal's words.</summary>
    public static PolicyDecision ForRoute(RouteEntry route, string goal)
    {
        if (route.Excluded != null) return PolicyDecision.RefuseFor(route.Excluded);
        if (TouchesOwnControls(route.Path)) return PolicyDecision.RefuseFor("it changes KliveAgent's own permissions, policy or audit");
        return route.Safety switch
        {
            ActionSafety.Destructive when !AsksToDelete(goal) => PolicyDecision.HoldFor($"{route.Id} deletes or resets data, and the request didn't ask for that"),
            ActionSafety.Money when !AsksToSpend(goal) => PolicyDecision.HoldFor($"{route.Id} spends or moves money, and the request didn't ask for that"),
            ActionSafety.Messaging when !AsksToMessage(goal) => PolicyDecision.HoldFor($"{route.Id} sends a message, and the request didn't ask to message anyone"),
            _ => PolicyDecision.Allowed,
        };
    }

    /// <summary>For a typed service op: its tool and op words classify it as a route's path would, and one the
    /// registry marks irreversible is at least a delete. Reads always run.</summary>
    public static PolicyDecision ForOperation(string toolName, string op, bool mutating, bool destructive, string goal)
    {
        if (!mutating && !destructive) return PolicyDecision.Allowed;
        goal ??= string.Empty;
        var safety = RouteCatalog.Classify("POST", $"/{toolName}/{op}", Profiles.Permissions.PermissionTier.Act, toolName);
        if (destructive && safety is ActionSafety.Read or ActionSafety.Write) safety = ActionSafety.Destructive;
        string id = $"{toolName} op={op}";
        return safety switch
        {
            ActionSafety.Destructive when !AsksToDelete(goal) => PolicyDecision.HoldFor($"{id} can't be undone, and the request didn't ask for that"),
            ActionSafety.Money when !AsksToSpend(goal) => PolicyDecision.HoldFor($"{id} spends or moves money, and the request didn't ask for that"),
            ActionSafety.Messaging when !AsksToMessage(goal) => PolicyDecision.HoldFor($"{id} sends a message, and the request didn't ask to message anyone"),
            _ => PolicyDecision.Allowed,
        };
    }

    private static bool TouchesOwnControls(string path)
    {
        string p = path.ToLowerInvariant();
        return p.StartsWith("/kmprofiles/permissions") || p.StartsWith("/kmprofiles/grants") || p.Contains("/kliveagent/policy")
               || p.StartsWith("/kliveapi/telemetry/settings") || p.Contains("/audit/clear");
    }

    private static readonly Regex ScriptDeletes = new(
        @"\b(File|Directory)\.Delete\s*\(|\.Delete(Async)?\s*\(|\bDeleteAsync\s*\(|\bRemoveAsync\s*\(|\bDROP\s+(TABLE|INDEX|DATABASE)\b|\bDELETE\s+FROM\b|\bTRUNCATE\b|\bPurge\w*\s*\(|\bWipe\w*\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ScriptSpends = new(
        @"\b(PlaceOrder|SubmitOrder|Buy|Sell|Purchase|Checkout|Withdraw|Transfer|Deposit)\w*\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    // Messaging Klives himself is no message to someone he didn't name.
    private static readonly Regex ScriptMessages = new(
        @"\b(SendMessage(?!ToKlives\b)\w*|CreateReplyAsync|SendDirectMessage\w*|SendEmail\w*|PostMessage\w*|CreateMessageAsync|SendAsync)\s*\(",
        RegexOptions.Compiled);

    // What names Omnipotent's checkout: its source and project files (relative or absolute), the server build
    // (except its data folder), git's own folder and hook settings (the next elevated deploy runs those), the
    // deploy script, and the checkout as the running server finds it.
    private static readonly Regex SourcePath = new(
        @"\bOmnipotent[\\/]+(Services|Klives Management|Service Manager|Properties|Omnipotent\.csproj)\b|\bOmnipotent\.(csproj|sln)\b|\bserverBuild\b(?![\\/]+SavedData\b)"
        + @"|\.git[\\/]|\bcore\.(hooksPath|fsmonitor|sshCommand|editor|pager)\b|\bSyncAndStartOmnipotent\b|\bDirectory\.Build\.(props|targets)\b|\bOmnipotentProcessMonitor[\\/]|\bCodebaseDirectory\b", Words);
    private const string GitWrites = @"\bgit(?:\s+-[cC]\s+(?:""[^""]*""|'[^']*'|\S+)|\s+--[\w-]+(?:=\S+)?)*\s+(?:commit|push|checkout|reset|apply|pull|merge|am|stash(?!\s+(?:list|show))|clean|restore|switch|rebase|cherry-pick|update-index|update-ref|config(?!\s+(?:--global\s+|--local\s+)?(?:--get\S*|--list|-l|get|list)\b))\b";
    private static readonly Regex WriteOperation = new(
        @"\b(WriteAll\w*|AppendAll\w*|File\.(Create|Move|Copy|Replace|Delete|Open(?!Read|Text)|SetAttributes)\w*|Directory\.(Move|Delete|CreateDirectory)|StreamWriter|FileStream|ZipFile\.Extract\w*|ExtractToDirectory"
        + @"|Set-Content|Add-Content|Out-File|Remove-Item|Move-Item|Copy-Item|New-Item|Rename-Item|Expand-Archive|Clear-Content|Tee-Object|dotnet\s+(build|publish|msbuild|clean)|sed\s+-i)\b"
        + @"|(?<=\s)-OutFile\b|" + GitWrites, Words);
    // Aliases at the start of a command, and output redirected into a file: only in text a shell runs.
    private static readonly Regex ShellWrites = new(
        @"(?:^|[;|&(]|\bcmd(?:\.exe)?\s+/c)\s*[""']?(?:cp|cpi|mv|mi|copy|move|xcopy|robocopy|ren|rni|rename|tee|ni|sc|ac|mkdir|md|touch|del|rm|ri|rmdir|rd|erase|ln|mklink)\b"
        + @"|(?<![-=>])>{1,2}(?![=&>])(?!\s*(?:\$null|/dev/null|NUL)\b)\s*[""']?(?:[A-Za-z]:|\.{0,2}[\\/]|\$|[\w.\-]+\.\w{1,8}\b|[\w.\-]+[\\/])", Words | RegexOptions.Multiline);
    // A git command that writes and names no repository works on the server's own folder, which is the checkout.
    private static readonly Regex GitWritesHere = new(@"(?:^|[;|&(])\s*git\s+(?!-C\b)(?:-c\s+\S+\s+)?(?:commit|push|checkout|reset|apply|pull|merge|am|clean|restore|switch|rebase|cherry-pick)\b", Words | RegexOptions.Multiline);
    private static readonly Regex ChangesFolder = new(@"\b(cd|chdir|sl|pushd|Set-Location|Push-Location)\b|\bgit\s+(clone|init)\b", Words);

    private static readonly Regex StartsShell = new(@"Run(PowerShell|Bash|Shell|Command)|Process\.Start|ProcessStartInfo|\b(powershell|pwsh|bash|cmd)(\.exe)?\b", Words);
    private static readonly Regex StringLiteral = new(@"""""""(?<t>[\s\S]*?)""""""|""(?<t>[^""\n]*)""|'(?<t>[^'\n]*)'|`(?<t>[^`]*)`", Words);

    /// <summary>The commands a script hands a shell: its string literals, when it starts one (each on a line, and
    /// joined, since a program and its arguments are often two of them).</summary>
    private static string ShellTextOf(string code)
    {
        if (!StartsShell.IsMatch(code)) return string.Empty;
        var literals = StringLiteral.Matches(code).Select(m => m.Groups["t"].Value).ToList();
        return string.Join("\n", literals) + "\n" + string.Join(" ", literals);
    }

    /// <summary>The checkout the server runs from, when it is a real folder below a drive's top level.</summary>
    private static readonly Lazy<string?> CheckoutRoot = new(() =>
    {
        try
        {
            string? root = KliveAgentV2Runtime.FindSourceRoot(AppContext.BaseDirectory);
            string? checkout = root == null ? null : Path.GetDirectoryName(Path.GetFullPath(root).TrimEnd('\\', '/'));
            return checkout != null && checkout.Count(c => c is '\\' or '/') >= 2 ? checkout : null;
        }
        catch { return null; }
    });

    /// <summary>Whether the text names the checkout or something in it, the server's data folder apart.</summary>
    internal static bool NamesSourceTree(string text, string? checkoutRoot = null)
    {
        if (SourcePath.IsMatch(text)) return true;
        string? root = checkoutRoot ?? CheckoutRoot.Value;
        if (string.IsNullOrEmpty(root)) return false;
        string where = Regex.Replace(root.TrimEnd('\\', '/'), @"[\\/]+", "/");
        return Regex.IsMatch(Regex.Replace(text, @"[\\/]+", "/"), Regex.Escape(where) + @"(?![\w.-])(?!/serverBuild/SavedData\b)", RegexOptions.IgnoreCase);
    }

    /// <summary>A text that names Omnipotent's source, build or checkout and writes files, in either order.
    /// <paramref name="shellText"/> is what of it a shell runs.</summary>
    internal static bool WritesSourceTree(string text, string shellText, string? checkoutRoot = null) =>
        (WriteOperation.IsMatch(text) || WriteOperation.IsMatch(shellText) || ShellWrites.IsMatch(shellText)) && NamesSourceTree(text, checkoutRoot);

    private static bool GitWritesInTheServersFolder(string shellText) => GitWritesHere.IsMatch(shellText) && !ChangesFolder.IsMatch(shellText);

    private static readonly Regex ListensEverywhere = new(
        @"(http|https|tcp|ws|wss)://(\+|\*|0\.0\.0\.0|\[::\])(?=[:/""'\s]|$)|\bIPAddress\]?(\.|::)(Any|IPv6Any)\b|\bListenAnyIP\b|\bnew\s+TcpListener\s*\(\s*(\d+|port)\s*\)"
        + @"|(?<![\w-])(--?(host|hostname|bind|listen|address|ip)(\s+|=)[""']?\*|(--?(host|hostname|bind|listen|address|ip)|-[abHl])(\s+|=)[""']?(0\.0\.0\.0|::(?!\w)|\[::\]))|--host(?=[""'`]|\s*([;|&\r\n]|$)|\s+-)"
        + @"|\b(host|hostname|bind|listen|address|listenaddress)[""']?\s*[=:]\s*[""']?(0\.0\.0\.0|::(?![\w])|\*(?=[""']))"
        + @"|\bbind\s*\(\s*\(\s*([""']{2}|[""'](0\.0\.0\.0|::)[""'])\s*,|Server\s*\(\s*\(\s*([""']{2}|[""'](0\.0\.0\.0|::)[""'])\s*,"
        + @"|(?-i:\.listen)\s*\(\s*(\d{2,5}|port|process\.env\.PORT)\b[^,)]*(\)|,\s*(\(|function\b|async\b|\w+\s*=>))"
        + @"|\bncat?\b[^\n|;]*\s-\w*l", Words);
    // File servers that listen on every interface unless they are told to bind loopback.
    private static readonly Regex ServesFolder = new(
        @"\bhttp\.server\b|\bSimpleHTTPServer\b|\bhttp-server\b|\blive-server\b|\b(npx|bunx|pnpm\s+dlx|yarn\s+dlx)\s+(-\S+\s+)*serve\b|\bphp\s+-S\b|\bruby\s+-run\b", Words);
    private static readonly Regex BindsLoopback = new(@"(--bind|--host|--address|--listen|--bind-address|-[ablS])(\s+|=)[""']?(tcp://)?(127\.0\.0\.1|localhost|::1)\b", Words);

    internal static bool OpensListenerEverywhere(string text) =>
        ListensEverywhere.IsMatch(text) || text.Split('\n', ';').Any(line => ServesFolder.IsMatch(line) && !BindsLoopback.IsMatch(line));

    // The update kills every service, rebuilds the working tree and starts it: Klives does that himself.
    private static readonly Regex StartsDeploy = new(
        @"\b(UpdateBot|LaunchUpdateBotProcess)\s*\(|GeneralBotStatistics[\\/]+UpdateBot\b"
        + @"|(^|[;|&(]|\b(call|start|cmd(\.exe)?\s+/c|Start-Process|Invoke-Item|ii|Process\.Start\s*\(|FileName\s*=|-Execute|/tr)(\s+-FilePath)?)\s*([@$]*[""'][^""'\n]*?|[\w:.\\/-]*?)SyncAndStartOmnipotent\b", Words | RegexOptions.Multiline);
    private static readonly Regex ChangesOwnControls = new(@"KliveAgent_(Engine|Policy|Permissions|Audit)|\bActionPolicy\b|\bKliveAgentPerms\b", RegexOptions.Compiled);

    /// <summary>For runtime C#, from what its text calls, the commands it hands a shell included. A script reaching
    /// through reflection can get past a scan, so every script is also logged and shown on the run.</summary>
    public static PolicyDecision ForScript(string code, string goal) =>
        ForText(code, ShellTextOf(code ?? string.Empty), goal, new[] { ScriptDeletes, ShellDeletes }, ScriptSpends, new[] { ScriptMessages, ShellMessages });

    private static readonly Regex ShellDeletes = new(
        @"\b(Remove-Item|rm\s+-|rmdir\b|rd\s+/s|del\s+/|erase\s+|Clear-RecycleBin|Format-Volume|diskpart|cipher\s+/w|Clear-Content)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ShellMessages = new(@"\bSend-MailMessage\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>For a shell command on the host or in the desktop container.</summary>
    public static PolicyDecision ForShell(string command, string goal) =>
        ForText(command, command ?? string.Empty, goal, new[] { ShellDeletes }, null, new[] { ShellMessages });

    private static PolicyDecision ForText(string text, string shellText, string goal, Regex[] deletes, Regex? spends, Regex[] messages)
    {
        text ??= string.Empty;
        goal ??= string.Empty;
        if (StartsDeploy.IsMatch(text)) return PolicyDecision.RefuseFor(RouteCatalog.DeployRefusal);
        if (WritesSourceTree(text, shellText))
            return PolicyDecision.RefuseFor("it writes to Omnipotent's source or build; work at runtime instead (if it only reads there, write its output in a separate call)");
        if (GitWritesInTheServersFolder(shellText))
            return PolicyDecision.RefuseFor("it runs git in the server's own folder, which is Omnipotent's checkout; name the repository with git -C <path>");
        if (OpensListenerEverywhere(text)) return PolicyDecision.RefuseFor("it opens a listener on every network interface");
        if (ChangesOwnControls.IsMatch(text) && Regex.IsMatch(text, @"Set\w*Setting|Update\w*Setting|=\s*", RegexOptions.IgnoreCase))
            return PolicyDecision.RefuseFor("it changes KliveAgent's own engine, policy or permissions");
        if (deletes.Any(r => r.IsMatch(text)) && !AsksToDelete(goal)) return PolicyDecision.HoldFor("it deletes data, and the request didn't ask for that");
        if (spends?.IsMatch(text) == true && !AsksToSpend(goal)) return PolicyDecision.HoldFor("it spends or moves money, and the request didn't ask for that");
        if (messages.Any(r => r.IsMatch(text)) && !AsksToMessage(goal)) return PolicyDecision.HoldFor("it sends a message, and the request didn't ask to message anyone");
        return PolicyDecision.Allowed;
    }

    /// <summary>Why <c>ask_klives</c> may stop a run. Anything else is answered by the harness: "You're authorised."</summary>
    internal static readonly string[] AskReasons = { "delete", "spend", "message_unnamed", "human_check", "credential" };

    public static bool MayAsk(string? reason) =>
        AskReasons.Contains((reason ?? "").Trim().ToLowerInvariant());
}
