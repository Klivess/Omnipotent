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
/// Hard lines that no goal unlocks: writing under the source tree or the server build (he said: no editing
/// source and rebuilding), changing KliveAgent's own permissions, policy or audit, and serving anything on
/// all network interfaces (in October a password was served that way).
/// </summary>
internal static class ActionPolicy
{
    private static readonly Regex AsksToDelete = new(@"\b(delet\w*|remov\w*|clear\w*|clean\w*|wip\w*|purg\w*|uninstall\w*|eras\w*|free up|get rid of|trash\w*|drop)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AsksToSpend = new(@"\b(buy\w*|sell\w*|purchas\w*|pay\w*|order\w*|trade\w*|book\w*|checkout|deposit\w*|withdraw\w*|transfer\w*|spend\w*|relist\w*|list (it|them|the))\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AsksToMessage = new(@"\b(send\w*|messag\w*|dm\w*|reply\w*|respond\w*|tell\w*|ping\w*|post\w*|say\w*|announc\w*|email\w*|text\w*|notify\w*|react\w*|broadcast\w*|write to|contact\w*)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>For a route call, from the route's safety class and the goal's words.</summary>
    public static PolicyDecision ForRoute(RouteEntry route, string goal)
    {
        if (route.Excluded != null) return PolicyDecision.RefuseFor(route.Excluded);
        if (TouchesOwnControls(route.Path)) return PolicyDecision.RefuseFor("it changes KliveAgent's own permissions, policy or audit");
        return route.Safety switch
        {
            ActionSafety.Destructive when !AsksToDelete.IsMatch(goal) => PolicyDecision.HoldFor($"{route.Id} deletes or resets data, and the request didn't ask for that"),
            ActionSafety.Money when !AsksToSpend.IsMatch(goal) => PolicyDecision.HoldFor($"{route.Id} spends or moves money, and the request didn't ask for that"),
            ActionSafety.Messaging when !AsksToMessage.IsMatch(goal) => PolicyDecision.HoldFor($"{route.Id} sends a message, and the request didn't ask to message anyone"),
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
            ActionSafety.Destructive when !AsksToDelete.IsMatch(goal) => PolicyDecision.HoldFor($"{id} can't be undone, and the request didn't ask for that"),
            ActionSafety.Money when !AsksToSpend.IsMatch(goal) => PolicyDecision.HoldFor($"{id} spends or moves money, and the request didn't ask for that"),
            ActionSafety.Messaging when !AsksToMessage.IsMatch(goal) => PolicyDecision.HoldFor($"{id} sends a message, and the request didn't ask to message anyone"),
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
    private static readonly Regex ScriptMessages = new(
        @"\b(SendMessage\w*|SendMessageToChannel|SendMessageToKlives|CreateReplyAsync|SendDirectMessage\w*|SendEmail\w*|PostMessage\w*|CreateMessageAsync|SendAsync)\s*\(",
        RegexOptions.Compiled);
    private static readonly Regex SourcePath = new(
        @"(\\|/)(Omnipotent(\\|/)Services|Omnipotent(\\|/)Omnipotent\.csproj|serverBuild)(\\|/|""|')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex WriteOperation = new(
        @"\b(WriteAll\w*|AppendAll\w*|File\.(Create|Move|Copy|Replace|Delete|Open)\w*|Directory\.(Move|Delete)|StreamWriter|FileStream|Set-Content|Add-Content|Out-File|Remove-Item|Move-Item|Copy-Item|New-Item|git\s+(commit|push|checkout|reset|apply))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>A text that names Omnipotent's source or build folder and writes files, in either order.</summary>
    private static bool WritesSourceTree(string text) => SourcePath.IsMatch(text) && WriteOperation.IsMatch(text);
    private static readonly Regex ListensEverywhere = new(@"(http|https)://(\+|\*|0\.0\.0\.0)[:/]|IPAddress\.Any\b|IPAddress\.IPv6Any\b", RegexOptions.Compiled);
    private static readonly Regex ChangesOwnControls = new(@"KliveAgent_(Engine|Policy|Permissions|Audit)|\bActionPolicy\b|\bKliveAgentPerms\b", RegexOptions.Compiled);

    /// <summary>For runtime C#, from what its text calls. A script reaching through reflection can get past a
    /// scan, so every script is also logged and shown on the run.</summary>
    public static PolicyDecision ForScript(string code, string goal) => ForText(code, goal, ScriptDeletes, ScriptSpends, ScriptMessages);

    private static readonly Regex ShellDeletes = new(
        @"\b(Remove-Item|rm\s+-|rmdir\b|rd\s+/s|del\s+/|erase\s+|Clear-RecycleBin|Format-Volume|diskpart|cipher\s+/w|Clear-Content)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ShellSpends = new(@"(?!)", RegexOptions.Compiled);
    private static readonly Regex ShellMessages = new(@"\bSend-MailMessage\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>For a shell command on the host or in the desktop container.</summary>
    public static PolicyDecision ForShell(string command, string goal) => ForText(command, goal, ShellDeletes, ShellSpends, ShellMessages);

    private static PolicyDecision ForText(string text, string goal, Regex deletes, Regex spends, Regex messages)
    {
        text ??= string.Empty;
        goal ??= string.Empty;
        if (WritesSourceTree(text)) return PolicyDecision.RefuseFor("it writes to Omnipotent's source or build; work at runtime instead");
        if (ListensEverywhere.IsMatch(text)) return PolicyDecision.RefuseFor("it opens a listener on every network interface");
        if (ChangesOwnControls.IsMatch(text) && Regex.IsMatch(text, @"Set\w*Setting|Update\w*Setting|=\s*", RegexOptions.IgnoreCase))
            return PolicyDecision.RefuseFor("it changes KliveAgent's own engine, policy or permissions");
        if (deletes.IsMatch(text) && !AsksToDelete.IsMatch(goal)) return PolicyDecision.HoldFor("it deletes data, and the request didn't ask for that");
        if (spends.IsMatch(text) && !AsksToSpend.IsMatch(goal)) return PolicyDecision.HoldFor("it spends or moves money, and the request didn't ask for that");
        if (messages.IsMatch(text) && !AsksToMessage.IsMatch(goal)) return PolicyDecision.HoldFor("it sends a message, and the request didn't ask to message anyone");
        return PolicyDecision.Allowed;
    }

    /// <summary>Why <c>ask_klives</c> may stop a run. Anything else is answered by the harness: "You're authorised."</summary>
    internal static readonly string[] AskReasons = { "delete", "spend", "message_unnamed", "human_check", "credential" };

    public static bool MayAsk(string? reason) =>
        AskReasons.Contains((reason ?? "").Trim().ToLowerInvariant());
}
