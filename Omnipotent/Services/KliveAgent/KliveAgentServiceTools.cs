using Newtonsoft.Json.Linq;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.HostControl;
using Omnipotent.Services.KliveAgent.V2;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.ServiceTools;

namespace Omnipotent.Services.KliveAgent;

/// <summary>
/// KliveAgent's bridge to the Service Surface: it owns the live invoker, decides which dedicated
/// service tools this run offers, and routes a tool call to the right place.
///
/// Why a bridge rather than wiring straight into the brain: KliveAgentBrain's tool plumbing is static
/// (BuildToolDefinitions / IsNonScriptTool / DispatchNativeToolAsync), while invoking needs the live
/// service graph and this agent's settings. The catalogue itself is process-wide and immutable
/// (<see cref="OmniToolRegistry.Shared"/>), so the static side reads it directly and only execution
/// comes through here.
/// </summary>
public sealed class KliveAgentServiceTools
{
    /// <summary>Services whose dedicated tools are offered on every run unless Klives changes it.
    /// Omniscience is pinned as a whole (all of its groups) because it is the agent's memory of
    /// people and it needs granular reach, not one search box.</summary>
    public const string DefaultPinnedTools = "omniscience_*,omnitrader,klivemail,klivecloud,projects";

    private readonly KliveAgent agent;

    public KliveAgentServiceTools(KliveAgent agent)
    {
        this.agent = agent;
        Audit = new OmniToolAudit();
        Invoker = new OmniToolInvoker(OmniToolRegistry.Shared,
            () => agent.GetActiveServices(),
            Audit,
            message => agent.ServiceLog(message))
        {
            ApprovalGate = RequestApprovalAsync,
        };
        Api = new OmniApiClient(() => agent.GetActiveServices(), Audit,
            message => agent.ServiceLog(message));
    }

    public OmniToolRegistry Registry => OmniToolRegistry.Shared;
    public OmniToolAudit Audit { get; }
    public OmniToolInvoker Invoker { get; }
    public OmniApiClient Api { get; }

    // -- Routing (static: the brain's dispatch surface is static) --

    /// <summary>True for every tool this bridge handles. Deliberately claims a name even when service
    /// tools are switched off: the alternative is KliveAgentBrain's catch-all treating the name as
    /// execute_csharp and compiling the arguments JSON as C#, which fails in a way that teaches the
    /// model nothing.</summary>
    public static bool IsHandled(string? toolName)
        => !string.IsNullOrEmpty(toolName)
           && (toolName == OmniToolCatalog.UniversalServiceTool
               || toolName == OmniToolCatalog.UniversalApiTool
               || OmniToolRegistry.Shared.IsServiceTool(toolName));

    /// <summary>Whether a call can be started early and run alongside the turn's other reads. Unlike
    /// the fixed native tools, a service tool's safety depends on its 'op', so the arguments have to be
    /// read. Anything ambiguous is treated as unsafe.</summary>
    public static bool IsParallelSafe(string? toolName, string? argumentsJson)
    {
        if (string.IsNullOrEmpty(toolName)) return false;

        // A route call is only safe to pre-launch when it is a GET that only reads (some GET routes delete).
        if (toolName == OmniToolCatalog.UniversalApiTool)
            return string.Equals(ReadString(argumentsJson, "method"), "GET", StringComparison.OrdinalIgnoreCase)
                   && RouteEffect("GET", RoutePathOf(ReadString(argumentsJson, "path")), PermissionTier.Read, "") == null;

        if (toolName == OmniToolCatalog.UniversalServiceTool)
        {
            var op = ReadString(argumentsJson, "op");
            // list/describe only read the catalogue. 'call' depends on the operation named inside it.
            if (string.Equals(op, "list", StringComparison.OrdinalIgnoreCase)
                || string.Equals(op, "describe", StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.Equals(op, "call", StringComparison.OrdinalIgnoreCase)) return false;

            var operation = OmniToolRegistry.Shared.FindOnService(
                ReadString(argumentsJson, "service") ?? "", ReadString(argumentsJson, "method") ?? "");
            return operation is { Mutating: false };
        }

        var tool = OmniToolRegistry.Shared.GetTool(toolName);
        if (tool == null) return false;

        var opName = OpOf(argumentsJson);
        if (string.IsNullOrEmpty(opName)) return false;

        var resolved = tool.Operations.FirstOrDefault(o =>
            string.Equals(o.Op, opName, StringComparison.OrdinalIgnoreCase));
        return resolved is { Mutating: false };
    }

    /// <summary>
    /// Whether a call may stop to wait for Klives' approval: an irreversible (Destructive) operation goes
    /// through the approval gate inside the call. Such a call is given the full tool deadline rather than
    /// the time its operation usually takes, because the wait is Klives, not the tool. An operation that
    /// cannot be resolved from the arguments counts as one that may.
    /// </summary>
    public static bool MayAwaitApproval(string? toolName, string? argumentsJson)
    {
        if (string.IsNullOrEmpty(toolName) || !IsHandled(toolName)) return false;
        if (toolName == OmniToolCatalog.UniversalApiTool) return false;   // a route call never waits: refused or run, then reported

        if (toolName == OmniToolCatalog.UniversalServiceTool)
        {
            if (!string.Equals(ReadString(argumentsJson, "op"), "call", StringComparison.OrdinalIgnoreCase)) return false;
            var operation = OmniToolRegistry.Shared.FindOnService(
                ReadString(argumentsJson, "service") ?? "", ReadString(argumentsJson, "method") ?? "");
            return operation is null or { Destructive: true };
        }

        var tool = OmniToolRegistry.Shared.GetTool(toolName);
        if (tool == null) return false;
        var opName = OpOf(argumentsJson);
        var resolved = tool.Operations.FirstOrDefault(o => string.Equals(o.Op, opName, StringComparison.OrdinalIgnoreCase));
        return resolved?.Destructive ?? tool.Operations.Any(o => o.Destructive);
    }

    /// <summary>The operation a dedicated service tool's call names, under any name the invoker takes it by.</summary>
    internal static string? OpOf(string? json) =>
        ReadString(json, "op") ?? ReadString(json, "operation") ?? ReadString(json, "action");

    internal static string? ReadString(string? json, string property)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JObject.Parse(json).TryGetValue(property, StringComparison.OrdinalIgnoreCase, out var token)
                   && token.Type == JTokenType.String
                ? token.Value<string>()
                : null;
        }
        catch { return null; }
    }

    // -- Dispatch --

    /// <param name="allowed">What the run may do, for one nobody is waiting on or someone else started; null for one Klives started.</param>
    public async Task<string> DispatchAsync(string toolName, string? argumentsJson, CancellationToken ct, ActionKinds? allowed = null)
    {
        if (!await IsEnabledAsync())
            return "Service tools are switched off (KliveAgent_ServiceToolsEnabled). Ask Klives to turn them "
                 + "back on, or fall back to execute_js for this.";

        if (toolName == OmniToolCatalog.UniversalApiTool)
        {
            if (!await agent.GetBoolOmniSetting("KliveAgent_OmniApiEnabled", defaultValue: true))
                return "omni_api is switched off (KliveAgent_OmniApiEnabled). Use omniservice, or a dedicated tool.";
            return await RunRouteCallAsync(argumentsJson, FindRoute, () => Api.ExecuteAsync(argumentsJson, ct, allowed), ReportRouteCall);
        }

        Invoker.AllowUnverified = await agent.GetBoolOmniSetting("KliveAgent_ServiceToolsAllowUnverified", defaultValue: true);

        if (toolName == OmniToolCatalog.UniversalServiceTool)
            return (await DispatchUniversalAsync(argumentsJson, ct)).Text;

        return (await Invoker.ExecuteToolAsync(toolName, argumentsJson, ct)).Text;
    }

    private async Task<OmniToolInvocation> DispatchUniversalAsync(string? argumentsJson, CancellationToken ct)
    {
        JObject args;
        try
        {
            args = string.IsNullOrWhiteSpace(argumentsJson) ? new JObject() : JObject.Parse(argumentsJson);
        }
        catch (Exception ex)
        {
            return new OmniToolInvocation(false, new ToolArgumentError(ToolArgumentContract.InvalidJson, "$",
                $"Arguments were not valid JSON: {ex.Message}").ToToolResult());
        }

        var op = (args["op"]?.Value<string>() ?? "").Trim().ToLowerInvariant();
        switch (op)
        {
            case "list":
                return new OmniToolInvocation(true, OmniToolCatalog.RenderServiceList(Registry));

            case "describe":
            {
                var key = args["service"]?.Value<string>();
                if (string.IsNullOrWhiteSpace(key))
                    return new OmniToolInvocation(false,
                        "'service' is required for op=describe. Call op=\"list\" to see the service keys.");

                var service = Registry.GetService(key!);
                return service == null
                    ? new OmniToolInvocation(false,
                        $"No service named '{key}'. Call op=\"list\" to see the service keys.")
                    : new OmniToolInvocation(true, OmniToolCatalog.RenderServiceDescription(service));
            }

            case "call":
                return await Invoker.ExecuteServiceCallAsync(
                    args["service"]?.Value<string>(), args["method"]?.Value<string>(), args["args"], ct);

            default:
                return new OmniToolInvocation(false, new ToolArgumentError(
                    ToolArgumentContract.EnumMismatch, "$.op",
                    string.IsNullOrEmpty(op) ? "'op' is required." : $"'{op}' is not an operation of omniservice.",
                    "Use one of: list | describe | call.").ToToolResult());
        }
    }

    // -- Route calls --

    /// <summary>
    /// The path the router will match for a route argument: no query or fragment, escapes decoded and dot
    /// segments collapsed the way the HTTP stack does it, no trailing slash. Decoded until it stops changing,
    /// so no spelling of a route ("/order/%61pprove", "/x/../kliveagent/chat/approve") is judged as another.
    /// </summary>
    internal static string RoutePathOf(string? path)
    {
        var p = (path ?? "").Trim();
        if (p.Length == 0) return "";
        for (int i = 0; i < 5; i++)
        {
            int cut = p.IndexOfAny(new[] { '?', '#' });
            if (cut >= 0) p = p[..cut];
            string next;
            try { next = Uri.UnescapeDataString(new Uri("http://127.0.0.1" + (p.StartsWith('/') ? p : "/" + p)).AbsolutePath).Trim(); }
            catch (UriFormatException) { break; }
            if (next == p) break;
            p = next;
        }
        return p.Length > 1 ? p.TrimEnd('/') : p;
    }

    private static readonly System.Text.RegularExpressions.Regex ResolvesGate = new(@"/(?:gates?|handoffs?)/(?:.*/)?resolve\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Routes that are Klives' own sign-off on something held for him (an order, a launch, a post, a
    /// gate, this agent's own pending action). Any casing: the router ignores it, so the words of a camelCase path
    /// ("aPprove") are not what decides.</summary>
    internal static bool IsSignOffRoute(string method, string path)
        => method is not ("GET" or "HEAD") && (path.Contains("approv", StringComparison.OrdinalIgnoreCase) || ResolvesGate.IsMatch(path));

    /// <summary>Sign-offs that stay with Klives entirely: OmniTrader's human order approval (the agent could
    /// propose and then approve its own order) and KliveAgent's own pending-action approval.</summary>
    internal static string? RouteRefusal(string method, string path)
    {
        if (CS2ArbitrageBot.Steam.SteamIdentityVault.RefusalFor(path) is { } refusal) return $"Not called: {refusal}.";
        if (!IsSignOffRoute(method, path)) return null;
        if (path.Contains("omnitrader", StringComparison.OrdinalIgnoreCase))
            return "Approving a held OmniTrader order is Klives' own step; the agent never does it. "
                 + "Say in your answer that the order is waiting for him on the OmniTrader page, and carry on.";
        if (path.Contains("kliveagent", StringComparison.OrdinalIgnoreCase))
            return "KliveAgent cannot approve its own pending actions. Klives answers them himself; carry on without it.";
        return null;
    }

    /// <summary>What a route call does that Klives should hear about afterwards, or null when it is a read or
    /// an ordinary write.</summary>
    internal static string? RouteEffect(string method, string path, PermissionTier tier, string permissionKey)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (IsSignOffRoute(method, path)) return "signs off something held for you";
        return RouteCatalog.Classify(method, path, tier, permissionKey) switch
        {
            ActionSafety.Destructive => "deletes or resets data",
            ActionSafety.Money => "places an order or moves money",
            ActionSafety.Messaging => "sends or publishes a message",
            _ => null,
        };
    }

    /// <summary>
    /// One omni_api call. A sign-off that is Klives' own is refused at once; everything else runs without
    /// waiting for him, because most of these runs (scheduled tasks, the Alpha Lab) have nobody watching.
    /// One that deletes, spends or messages is reported to him afterwards instead.
    /// </summary>
    internal static async Task<string> RunRouteCallAsync(string? argumentsJson,
        Func<string, string, (string Path, PermissionDef Permission)?> findRoute,
        Func<Task<OmniToolInvocation>> send, Action<string> report)
    {
        var method = (ReadString(argumentsJson, "method") ?? "GET").Trim().ToUpperInvariant();
        var path = RoutePathOf(ReadString(argumentsJson, "path"));
        if (RouteRefusal(method, path) is { } refusal) return refusal;

        // The registered spelling is the one whose words mean something, and its permission decides whether an
        // "order"/"trade" route is money. An unknown route counts as Critical.
        var route = findRoute(method, path);
        if (route != null) path = route.Value.Path;
        var effect = RouteEffect(method, path, route?.Permission?.Tier ?? PermissionTier.Critical, route?.Permission?.Key ?? "");
        if (effect == null) return (await send()).Text;

        string what = $"{method} {path} ({effect}){DescribeRouteArguments(argumentsJson)}";
        OmniToolInvocation result;
        try { result = await send(); }
        catch (Exception ex)
        {
            report($"{what}: outcome unknown, the call ended with {ex.GetType().Name}");
            throw;
        }
        string head = result.Text.Split('\n')[0].Trim();
        if (result.Success) report($"{what}: {head}");
        // A call the server turned down (4xx) or that never left changed nothing; a 5xx or a dropped one may have.
        else if (head.StartsWith("HTTP 5", StringComparison.Ordinal)
                 || head.StartsWith(method + " ", StringComparison.Ordinal) && !head.Contains(OmniApiClient.NotCalled, StringComparison.Ordinal))
            report($"{what}: outcome unknown, {head}");
        return result.Text;
    }

    /// <summary>The query and body of a route call for a notice: secrets redacted by name, nested objects left out.</summary>
    private static string DescribeRouteArguments(string? json)
    {
        JObject args;
        try { args = string.IsNullOrWhiteSpace(json) ? new JObject() : JObject.Parse(json); }
        catch { return ""; }
        var sb = new System.Text.StringBuilder();
        foreach (var name in new[] { "query", "body" })
        {
            if (args[name] is not JObject values || values.Count == 0) continue;
            var flat = new JObject();
            foreach (var p in values.Properties())
                flat[p.Name] = p.Value switch
                {
                    JObject => "{...}",
                    JArray items when items.Any(i => i is JContainer) => $"[{items.Count} items]",
                    _ => p.Value,
                };
            var text = OmniToolResultFormatter.RedactArguments(flat);
            sb.Append(' ').Append(text.Length <= 300 ? text : text[..300] + "...");
        }
        return sb.ToString();
    }

    /// <summary>Whether a run allowed <paramref name="allowed"/> may make this service or route call, by the class the v2
    /// engine gives it. Not a service tool's call, or one that names nothing known: allowed, the call itself says what is wrong.</summary>
    internal static PolicyDecision PolicyFor(string tool, string? argumentsJson, ActionKinds allowed,
        Func<string, string, (string Path, PermissionDef Permission)?> findRoute)
    {
        if (!IsHandled(tool)) return PolicyDecision.Allowed;
        if (tool == OmniToolCatalog.UniversalApiTool)
        {
            string method = (ReadString(argumentsJson, "method") ?? "GET").Trim().ToUpperInvariant();
            string path = RoutePathOf(ReadString(argumentsJson, "path"));
            return path.Length > 0 && findRoute(method, path) is { } route
                ? ActionPolicy.ForSignOff(method, route.Path, allowed)
                  ?? ActionPolicy.ForSafety(RouteCatalog.Classify(method, route.Path, route.Permission?.Tier ?? PermissionTier.Critical, route.Permission?.Key ?? ""),
                    $"{method} {route.Path}", "deletes or resets data", allowed)
                : PolicyDecision.Allowed;
        }
        var operation = tool != OmniToolCatalog.UniversalServiceTool
            ? OmniToolRegistry.Shared.FindOnTool(tool, OpOf(argumentsJson) ?? "")
            : string.Equals(ReadString(argumentsJson, "op"), "call", StringComparison.OrdinalIgnoreCase)
                ? OmniToolRegistry.Shared.FindOnService(ReadString(argumentsJson, "service") ?? "", ReadString(argumentsJson, "method") ?? "")
                : null;
        return operation == null ? PolicyDecision.Allowed
            : ActionPolicy.ForOperation(operation.ToolName, operation.Op, operation.Mutating, operation.Destructive, allowed);
    }

    internal PolicyDecision PolicyFor(string tool, string? argumentsJson, ActionKinds allowed) => PolicyFor(tool, argumentsJson, allowed, FindRoute);

    private (string Path, PermissionDef Permission)? FindRoute(string method, string path)
    {
        try
        {
            var route = agent.GetActiveServices().OfType<Services.KliveAPI.KliveAPI>().FirstOrDefault()?.DescribeRoutes()
                .FirstOrDefault(r => string.Equals(r.Method, method, StringComparison.OrdinalIgnoreCase)
                                     && string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
            return route == null ? null : (route.Path, route.Permission);
        }
        catch { return null; }
    }

    private static readonly TimeSpan NoticeGather = TimeSpan.FromSeconds(30);
    private const int MaxNoticeLines = 10;
    private readonly List<string> notices = new();

    /// <summary>The after-the-fact record of a route call that deleted, spent or messaged: the service log at
    /// once, and one Discord message for all the calls of the next half minute.</summary>
    private void ReportRouteCall(string line)
    {
        line = agent.SecretGuard.MaskText(line) ?? line;
        _ = agent.ServiceLog("[ServiceTools] omni_api " + line);
        lock (notices)
        {
            notices.Add(line);
            if (notices.Count > 1) return;   // a send is already on its way
        }
        _ = Task.Run(SendNoticesAsync);
    }

    private async Task SendNoticesAsync()
    {
        await Task.Delay(NoticeGather);
        List<string> lines;
        lock (notices)
        {
            lines = notices.ToList();
            notices.Clear();
        }
        try
        {
            await agent.ExecuteServiceMethod<Services.KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", RenderNotice(lines));
        }
        catch (Exception ex)
        {
            try { await agent.ServiceLogError(ex, "[ServiceTools] Could not tell Klives about route calls KliveAgent made.", false); } catch { }
        }
    }

    internal static string RenderNotice(IReadOnlyList<string> lines)
    {
        var shown = lines.Take(MaxNoticeLines).Select(l => "- " + (l.Length <= 170 ? l : l[..170] + "..."));
        string more = lines.Count > MaxNoticeLines ? $"\n...and {lines.Count - MaxNoticeLines} more, in the service log." : "";
        return "KliveAgent made these route calls (for your information, nothing is waiting on you):\n" + string.Join("\n", shown) + more;
    }

    // -- Offered surface --

    /// <summary>The dedicated service tools plus the two universals, for this run's settings.</summary>
    public async Task<List<HFWrapper.HFTool>> BuildToolDefinitionsAsync()
    {
        if (!await IsEnabledAsync()) return new List<HFWrapper.HFTool>();

        var (pinned, offerAll) = await ReadPinningAsync();
        var tools = OmniToolCatalog.BuildServiceTools(Registry, pinned, offerAll);
        tools.AddRange(OmniToolCatalog.BuildUniversalTools(
            await agent.GetBoolOmniSetting("KliveAgent_OmniApiEnabled", defaultValue: true)));
        return tools;
    }

    /// <summary>The [Service Surface] prompt block. Stable across runs, so it belongs above the cache
    /// breakpoint - the model should never have to spend a call discovering that a service exists.</summary>
    public async Task<string> BuildPromptBlockAsync()
    {
        if (!await IsEnabledAsync()) return "";
        var (pinned, offerAll) = await ReadPinningAsync();
        return OmniToolCatalog.BuildServiceSurfaceBlock(Registry, pinned, offerAll);
    }

    private async Task<(string[] pinned, bool offerAll)> ReadPinningAsync()
    {
        var raw = await agent.GetStringOmniSetting("KliveAgent_PinnedServiceTools", defaultValue: DefaultPinnedTools)
                  ?? DefaultPinnedTools;
        var pinned = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var offerAll = await agent.GetBoolOmniSetting("KliveAgent_ServiceToolsOfferAll", defaultValue: false);
        return (pinned, offerAll);
    }

    private Task<bool> IsEnabledAsync()
        => agent.GetBoolOmniSetting("KliveAgent_ServiceToolsEnabled", defaultValue: true);

    // -- Approval --

    private static readonly AsyncLocal<bool> preApproved = new();

    /// <summary>Around a service call a run's policy already allowed (Klives, 29 Nov 2026: his request is the
    /// approval; ask only before deleting, spending or messaging someone he didn't name), so the bridge doesn't
    /// ask him again for an op he asked for. Flows only into the calls awaited inside the scope.</summary>
    internal static IDisposable PreApprove()
    {
        bool was = preApproved.Value;
        preApproved.Value = true;
        return new Restore(was);
    }

    private sealed class Restore(bool was) : IDisposable
    {
        public void Dispose() => preApproved.Value = was;
    }

    /// <summary>Blocks an irreversible operation on Klives, reusing the exact approval path the
    /// computer-use tools use (website + Discord). Nothing new is built here on purpose: one approval
    /// channel means one place for Klives to look.</summary>
    private async Task<bool> RequestApprovalAsync(OmniOperation operation, string summary, CancellationToken ct)
    {
        if (preApproved.Value) return true;
        var host = agent.GetActiveServices().OfType<HostControlManager>().FirstOrDefault(s => s.IsServiceActive());
        if (host == null)
        {
            await agent.ServiceLog($"[ServiceTools] refused {operation} - no approval channel available.");
            return false;
        }

        var payload = new JObject { ["summary"] = summary }.ToString(Newtonsoft.Json.Formatting.None);
        var result = await host.ExecuteToolAsync("computer_confirm_action", payload, ct);
        return result.Success;
    }
}
