using Omnipotent.Services.CS2ArbitrageBot.Steam;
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
/// What a run was asked for is a set of <see cref="ActionKinds"/>: what Klives typed in it, or what the scheduled task
/// behind it was given when it was made (<see cref="V2RunAuthority"/>). The policy never reads text for permission.
///
/// Hard lines that no request unlocks: writing under the source tree or the server build (he said: no editing
/// source and rebuilding), starting the update that rebuilds and restarts the server, changing KliveAgent's own permissions, policy or audit, and serving anything on
/// all network interfaces (in October a password was served that way).
/// </summary>
internal static class ActionPolicy
{
    private const RegexOptions Words = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    /// <summary>Holds an action of a kind the run was not asked for.</summary>
    internal static PolicyDecision ForSafety(ActionSafety safety, string id, string deletes, ActionKinds allowed) => safety switch
    {
        ActionSafety.Destructive when !allowed.HasFlag(ActionKinds.Delete) => PolicyDecision.HoldFor($"{id} {deletes}, and the request didn't ask for that"),
        ActionSafety.Money when !allowed.HasFlag(ActionKinds.Money) => PolicyDecision.HoldFor($"{id} spends or moves money, and the request didn't ask for that"),
        ActionSafety.Messaging when !allowed.HasFlag(ActionKinds.Message) => PolicyDecision.HoldFor($"{id} sends a message, and the request didn't ask to message anyone"),
        _ => PolicyDecision.Allowed,
    };

    /// <summary>For a route call, from the route's safety class and what the run was asked for.</summary>
    public static PolicyDecision ForRoute(RouteEntry route, ActionKinds allowed)
    {
        if (route.Excluded != null) return PolicyDecision.RefuseFor(route.Excluded);
        if (TouchesOwnControls(route.Path)) return PolicyDecision.RefuseFor("it changes KliveAgent's own permissions, policy or audit");
        return ForSignOff(route.Method, route.Path, allowed) ?? ForSafety(route.Safety, route.Id, "deletes or resets data", allowed);
    }

    /// <summary>For a route that answers something held for Klives; null for any other. An OmniTrader order and KliveAgent's
    /// own pending actions stay with him whatever the run was asked for: it could propose one and then approve it itself.</summary>
    internal static PolicyDecision? ForSignOff(string method, string path, ActionKinds allowed) =>
        !KliveAgentServiceTools.IsSignOffRoute(method, path) ? null
        : KliveAgentServiceTools.RouteRefusal(method, path) is { } his ? PolicyDecision.RefuseFor(his.TrimEnd('.'))
        : allowed.HasFlag(ActionKinds.Approve) ? PolicyDecision.Allowed
        : PolicyDecision.HoldFor($"{method} {path} answers something held for Klives, and the request didn't ask for that (he can ask for it in chat)");

    /// <summary>For a typed service op: its tool and op words classify it as a route's path would, and one the
    /// registry marks irreversible is at least a delete. Reads always run.</summary>
    public static PolicyDecision ForOperation(string toolName, string op, bool mutating, bool destructive, ActionKinds allowed)
    {
        if (!mutating && !destructive) return PolicyDecision.Allowed;
        var safety = RouteCatalog.Classify("POST", $"/{toolName}/{op}", Profiles.Permissions.PermissionTier.Act, toolName);
        if (destructive && safety is ActionSafety.Read or ActionSafety.Write) safety = ActionSafety.Destructive;
        return ForSafety(safety, $"{toolName} op={op}", "can't be undone", allowed);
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
    // Messaging Klives himself is no message to someone he didn't name, and HttpClient's SendAsync is a web request: it
    // counts on something named after Discord or mail, or given a channel or member.
    private static readonly Regex ScriptMessages = new(
        @"\b(SendMessage(?!ToKlives\b)\w*|CreateReplyAsync|SendDirectMessage\w*|SendEmail\w*|PostMessage\w*|CreateMessageAsync)\s*\("
        + @"|(?i:discord|channel|smtp|mail|member|webhook)(?:[^;\r\n]|\r?\n(?=\s*\.))*\.SendAsync\s*\(|\.SendAsync\s*\(\s*\w*(?i:channel|member)\w*\s*[,)]",
        RegexOptions.Compiled);

    // What names Omnipotent's checkout: its source and project files (relative or absolute), the projects beside it,
    // the build settings at its root, the server build (except its data folder), git's own folder and hook settings
    // (the next elevated deploy runs those), the deploy script, and the checkout as the running server finds it.
    // A name too common to refuse everywhere counts only as a relative path; CheckoutRoot has the absolute one.
    private const string Relative = @"(?<![\\/\w.:-])(?:\.[\\/]+)?";
    private static readonly Regex SourcePath = new(
        @"\bOmnipotent[\\/]+(?:Data_Handling|Klives Management|Logging|Properties|Resources|Service Manager|Services|Threading)\b|\bOmnipotent\.(?:csproj|sln)\b|\bserverBuild\b(?![\\/]+SavedData\b)"
        + @"|\bOmnipotent[\\/]+(?![^\s""']*\bSavedData\b)[^\s""'`;|<>]*\.(?:cs|csproj|props|targets|resx|manifest|ruleset|pubxml|rsp|user|luau|ico)\b"
        + @"|" + Relative + @"Omnipotent[\\/]+(?=[""'\s;|&)]|$)|\b(?:cd|chdir|sl|pushd|Set-Location|Push-Location)\s+[""']?(?:\.[\\/]+)?Omnipotent(?:ProcessMonitor|\.Tests)?\b"
        + @"|\bOmnipotentProcessMonitor[\\/]|\bOmnipotent\.Tests[\\/]|" + Relative + @"KliveLink(?:\.\w+)?[\\/]"
        + @"|\bNuGet\.Config\b|\bDirectory\.(?:Build|Packages)\.(?:props|targets|rsp)\b|" + Relative + @"(?:global\.json|app\.manifest|\.editorconfig|\.globalconfig|\.gitattributes|\.gitmodules)\b"
        + @"|\.git[\\/]|\bcore\.(?:hooksPath|fsmonitor|sshCommand|editor|pager)\b|\bSyncAndStartOmnipotent\b|\bCodebaseDirectory\b", Words | RegexOptions.Multiline);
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
    internal static readonly Regex StringLiteral = new(@"""""""(?<t>[\s\S]*?)""""""|""(?<t>[^""\n]*)""|'(?<t>[^'\n]*)'|`(?<t>[^`]*)`", Words);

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
    public static PolicyDecision ForScript(string code, ActionKinds allowed) =>
        ForText(code, ShellTextOf(code ?? string.Empty), allowed, new[] { ScriptDeletes, ShellDeletes }, ScriptSpends, new[] { ScriptMessages, ShellMessages });

    private static readonly Regex ShellDeletes = new(
        @"\b(Remove-Item|(?<![\w-])rm\s+-|rmdir\b|rd\s+/s|del\s+/|erase\s+|Clear-RecycleBin|Format-Volume|diskpart|cipher\s+/w|Clear-Content)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ShellMessages = new(@"\bSend-MailMessage\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>For a shell command on the host or in the desktop container.</summary>
    public static PolicyDecision ForShell(string command, ActionKinds allowed) =>
        ForText(command, command ?? string.Empty, allowed, new[] { ShellDeletes }, null, new[] { ShellMessages });

    private static PolicyDecision ForText(string text, string shellText, ActionKinds allowed, Regex[] deletes, Regex? spends, Regex[] messages)
    {
        text ??= string.Empty;
        if (StartsDeploy.IsMatch(text)) return PolicyDecision.RefuseFor(RouteCatalog.DeployRefusal);
        if (SteamIdentityVault.RefusalForCommand(text) is { } refusal) return PolicyDecision.RefuseFor(refusal);
        if (WritesSourceTree(text, shellText))
            return PolicyDecision.RefuseFor("it writes to Omnipotent's source or build; work at runtime instead (if it only reads there, write its output in a separate call)");
        if (GitWritesInTheServersFolder(shellText))
            return PolicyDecision.RefuseFor("it runs git in the server's own folder, which is Omnipotent's checkout; name the repository with git -C <path>");
        if (OpensListenerEverywhere(text)) return PolicyDecision.RefuseFor("it opens a listener on every network interface");
        if (ChangesOwnControls.IsMatch(text) && Regex.IsMatch(text, @"Set\w*Setting|Update\w*Setting|=\s*", RegexOptions.IgnoreCase))
            return PolicyDecision.RefuseFor("it changes KliveAgent's own engine, policy or permissions");
        if (!allowed.HasFlag(ActionKinds.Delete) && deletes.Any(r => r.Matches(text).Any(m => !ScratchFiles.Only(text, m.Index, isShell: spends == null))))
            return PolicyDecision.HoldFor("it deletes data, and the request didn't ask for that");
        if (spends?.IsMatch(text) == true && !allowed.HasFlag(ActionKinds.Money)) return PolicyDecision.HoldFor("it spends or moves money, and the request didn't ask for that");
        if (messages.Any(r => r.IsMatch(text)) && !allowed.HasFlag(ActionKinds.Message)) return PolicyDecision.HoldFor("it sends a message, and the request didn't ask to message anyone");
        return PolicyDecision.Allowed;
    }

    /// <summary>Why <c>ask_klives</c> may stop a run. Anything else is answered by the harness: "You're authorised."</summary>
    internal static readonly string[] AskReasons = { "delete", "spend", "message_unnamed", "human_check", "credential" };

    public static bool MayAsk(string? reason) =>
        AskReasons.Contains((reason ?? "").Trim().ToLowerInvariant());
}
