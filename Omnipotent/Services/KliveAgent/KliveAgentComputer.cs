using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text.Json;
using Omnipotent.Services.ComputerControl;
using Omnipotent.Services.HostControl;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Services.KliveAgent;

/// <summary>Which machine a run's computer_* tools drive.</summary>
public enum KliveAgentComputerTarget
{
    /// <summary>No computer is available (feature off, or neither controller is running).</summary>
    None,
    /// <summary>KliveAgent's own isolated, persistent Linux desktop (the Demiurge container stack).</summary>
    Container,
    /// <summary>The Windows desktop Omnipotent itself runs on (HostControl, SendInput).</summary>
    Host,
}

/// <summary>
/// KliveAgent's computer.
///
/// By default this is an isolated, persistent Docker desktop of its own — the same desktop image,
/// fleet, capacity policy and browser stack every Steward agent uses. That stack is far stronger for
/// real web work than driving the host with pixel clicks: a structured view of the live page
/// (controls, frames, shadow DOM), fills that read back what actually landed, cookie walls and
/// modals dismissed automatically, a free CAPTCHA solver, uploads, a container-local terminal, and a
/// browser profile that keeps its sign-ins between conversations. It also never touches the windows,
/// browser profile or sessions of the machine Omnipotent runs on.
///
/// The host desktop stays available (KliveAgent_ComputerTarget=host) for work that genuinely targets
/// that machine. Either way the website shows the computer live and Klives can take it over.
/// </summary>
public sealed class KliveAgentComputer
{
    /// <summary>Desktop owner id (in the registry's StewardID slot) — see <see cref="ExternalDesktopOwners"/>.</summary>
    public const string OwnerID = ExternalDesktopOwners.KliveAgentOwnerID;
    public const string AgentID = "kliveagent";

    /// <summary>The desktop subsystem keys desktops by Steward; this stands in for KliveAgent.</summary>
    internal static readonly Steward OwnerSteward = new()
    {
        StewardID = OwnerID,
        Name = "KliveAgent",
        Goal = "KliveAgent's own computer.",
        Status = StewardStatus.Active,
        DesktopAllocation = DesktopAllocationMode.PerAgentContainers,
    };

    /// <summary>A readiness probe that passed is trusted this long before the next visual action re-proves it.</summary>
    private static readonly TimeSpan ReadinessTtl = TimeSpan.FromMinutes(5);

    private readonly KliveAgent agent;
    private readonly SemaphoreSlim readinessGate = new(1, 1);
    private readonly ConcurrentDictionary<string, ContainerHandoff> handoffs = new(StringComparer.Ordinal);
    private readonly object frameLock = new();
    private DateTime readyUntilUtc = DateTime.MinValue;
    private string? knownContainerID;
    private byte[]? lastFrameJpeg;
    private Demiurge.Demiurge? subscribedDemiurge;

    public KliveAgentComputer(KliveAgent agent) => this.agent = agent;

    // ── Target ──

    internal Demiurge.Demiurge? ResolveDemiurge() =>
        agent.GetActiveServices().OfType<Demiurge.Demiurge>().FirstOrDefault(p => p.IsServiceActive() && p.Desktops != null);

    internal HostControlManager? ResolveHost() =>
        OperatingSystem.IsWindows()
            ? agent.GetActiveServices().OfType<HostControlManager>().FirstOrDefault(s => s.IsServiceActive())
            : null;

    private AccountRegistry.AccountRegistry? ResolveRegistry() =>
        agent.GetActiveServices().OfType<AccountRegistry.AccountRegistry>().FirstOrDefault(s => s.IsServiceActive());

    /// <summary>
    /// Picks the run's computer. "auto" prefers KliveAgent's own desktop and uses the host only when
    /// the desktop subsystem does not exist on this machine. An explicit choice never silently falls
    /// back to the other machine: a task meant for the isolated desktop must not end up typing into
    /// the server's real browser.
    /// </summary>
    public KliveAgentComputerTarget ResolveTarget(string? setting)
    {
        bool container = OperatingSystem.IsWindows() && ResolveDemiurge() != null;
        bool host = ResolveHost() != null;
        return ChooseTarget(KliveAgentRunSettings.NormalizeTarget(setting), container, host);
    }

    internal static KliveAgentComputerTarget ChooseTarget(string setting, bool containerAvailable, bool hostAvailable) => setting switch
    {
        KliveAgentRunSettings.ComputerTargetContainer => containerAvailable ? KliveAgentComputerTarget.Container : KliveAgentComputerTarget.None,
        KliveAgentRunSettings.ComputerTargetHost => hostAvailable ? KliveAgentComputerTarget.Host : KliveAgentComputerTarget.None,
        _ => containerAvailable ? KliveAgentComputerTarget.Container
            : hostAvailable ? KliveAgentComputerTarget.Host
            : KliveAgentComputerTarget.None,
    };

    /// <summary>The container KliveAgent's desktop runs in, if one exists (never provisions).</summary>
    public string? DesktopContainerID => FindDesktopRecord()?.ContainerID ?? knownContainerID;

    private DesktopContainerRecord? FindDesktopRecord()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return ResolveDemiurge()?.Desktops?.Registry.ForSteward(OwnerID)
            .Where(r => r.AgentID == AgentID && !r.Lost)
            .OrderByDescending(r => r.LastUsedAt)
            .FirstOrDefault();
    }

    /// <summary>Snapshot for the website: which computer, and the container to stream when it is one.</summary>
    public object Describe(string? setting)
    {
        var target = ResolveTarget(setting);
        var record = target == KliveAgentComputerTarget.Container ? FindDesktopRecord() : null;
        return new
        {
            target = target.ToString().ToLowerInvariant(),
            setting = KliveAgentRunSettings.NormalizeTarget(setting),
            containerId = target == KliveAgentComputerTarget.Container ? record?.ContainerID ?? knownContainerID : null,
            // Stopped to release memory after idling; it resumes the moment KliveAgent needs it.
            suspended = record?.Suspended ?? false,
            ready = target == KliveAgentComputerTarget.Container ? DateTime.UtcNow < readyUntilUtc : target == KliveAgentComputerTarget.Host,
            pendingTakeovers = handoffs.Values.Where(h => h.IsPending).Select(h => new { approvalId = h.Id, h.ContainerID, h.Reason }).ToList(),
        };
    }

    // ── Tool catalogue ──

    /// <summary>Tools that only exist on KliveAgent's container desktop.</summary>
    internal static readonly IReadOnlySet<string> ContainerOnlyTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "computer_browser_action", "computer_click_browser_control", "computer_upload_file", "computer_terminal", "computer_cdp",
    };

    /// <summary>
    /// The container desktop's tool surface: the Demiurge computer catalogue (visual tools, structured
    /// browser control, uploads, terminal) with the approval tools reworded for KliveAgent, plus human
    /// takeover and the encrypted credential vault. Raw-image perception tools are dropped when the
    /// model cannot receive images; DOM, OCR and terminal perception remain.
    /// </summary>
    public static List<HFWrapper.HFTool> BuildContainerToolDefinitions(bool visionEnabled)
    {
        static HFWrapper.HFTool Tool(string name, string description, object parameters) => new()
        {
            type = "function",
            function = new HFWrapper.HFFunctionDefinition { name = name, description = description, parameters = parameters }
        };
        static object Obj(object properties, params string[] required) => new { type = "object", properties, required };
        var str = new { type = "string" };
        var integer = new { type = "integer" };

        var tools = StewardCommanderAgent.BuildComputerToolDefinitions(visionEnabled)
            .Where(t => t.function.name is not ("computer_confirm_action" or "computer_confirm_and_click"))
            .ToList();

        tools.Add(Tool("computer_confirm_action",
            "GATE an irreversible non-click action on your desktop (pressing Enter to submit/pay/send, a final keyboard confirmation). Blocks until Klives approves on the website or Discord. On APPROVED do the action next; on DENIED stop and report.",
            Obj(new { summary = str }, "summary")));
        tools.Add(Tool("computer_confirm_and_click",
            "GATE + perform an irreversible click (place an order, final Pay, publish publicly, send to a real person). Shows Klives the current desktop and blocks until he approves, then clicks (x,y). Ordinary signup/login/settings clicks are NOT irreversible — use normal tools for those.",
            Obj(new { x = integer, y = integer, summary = str, button = str }, "x", "y", "summary")));
        tools.Add(Tool("request_human",
            "Hand your desktop to Klives for something only a human can do: an SMS/phone code, an identity check, a CAPTCHA after its one automated attempt (op=solve_challenge or a rejected click — a HUMAN_GATE result is handed over for you), or a genuinely ambiguous judgement. He sees your live desktop in the chat (and gets a Discord ping), takes control, and you AUTO-RESUME when he is done — so do NOT end your turn or abandon the task. Never use it for ordinary clicks, file dialogs (computer_upload_file handles those), email verification (use klivemail_wait_for_email) or work that is merely tedious.",
            Obj(new { reason = str, maxMinutes = integer }, "reason")));
        tools.Add(Tool("save_encrypted_memory",
            "Securely store a credential/secret under a name. The value is encrypted and NEVER shown back to you — type it later as {Name} in computer_type or computer_browser_action fill. For accounts on external services prefer the shared account registry ({account:service/field}).",
            Obj(new { name = str, value = str }, "name", "value")));
        tools.Add(Tool("list_encrypted_memories", "List the NAMES of stored encrypted memories (never their values).", Obj(new { })));
        tools.Add(Tool("delete_encrypted_memory", "Delete a stored encrypted memory by name.", Obj(new { name = str }, "name")));
        return tools;
    }

    // ── Execution ──

    /// <summary>
    /// Runs one computer_* tool (or a gated/host-only companion) on the run's computer. Never throws
    /// for an ordinary failure: the result says what happened so the model can adapt.
    /// </summary>
    public async Task<ComputerToolResult> ExecuteAsync(KliveAgentComputerTarget target, string toolName, string? argsJson,
        string? conversationId, CancellationToken ct, Action<HostControlProgress> onProgress)
    {
        try
        {
            if (target == KliveAgentComputerTarget.Host)
            {
                var host = ResolveHost();
                return host == null
                    ? ComputerToolResult.Fail("The host computer controller (HostControlManager) is not running.")
                    : await host.ExecuteToolAsync(toolName, argsJson, ct, onProgress);
            }
            if (target != KliveAgentComputerTarget.Container)
                return ComputerToolResult.Fail("No computer is available to this run (computer use is off, or neither KliveAgent's desktop nor the host controller is running).");
            if (!OperatingSystem.IsWindows())
                return ComputerToolResult.Fail("KliveAgent's desktop is only wired for the Windows host build.");

            switch (toolName)
            {
                case "computer_confirm_action": return await ConfirmAsync(argsJson, conversationId, click: false, ct, onProgress);
                case "computer_confirm_and_click": return await ConfirmAsync(argsJson, conversationId, click: true, ct, onProgress);
                case "request_human": return await RequestHumanAsync(argsJson, conversationId, ct, onProgress);
                case "save_encrypted_memory":
                case "list_encrypted_memories":
                case "delete_encrypted_memory":
                {
                    var host = ResolveHost();
                    return host == null
                        ? ComputerToolResult.Fail("The encrypted credential vault lives in HostControlManager, which is not running.")
                        : await host.ExecuteToolAsync(toolName, argsJson, ct, onProgress);
                }
            }
            var (result, kind) = await RunOnDesktopDetailedAsync(toolName, argsJson, ct, onProgress);
            if (kind == ContainerToolAdapter.ContainerToolFailureKind.HumanRequired
                && await agent.GetBoolOmniSetting("KliveAgent_AutoHandOffHumanGates", true))
                return await HandOffHumanGateAsync(result, conversationId, ct, onProgress);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ComputerToolResult.Fail("Action cancelled (run stopped).");
        }
        catch (Exception ex)
        {
            try { await agent.ServiceLogError(ex, $"[KliveAgent] computer tool {toolName} failed.", false); } catch { }
            return ComputerToolResult.Fail($"{toolName} error: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// A CAPTCHA that has rejected its one automated attempt goes to Klives at once, in this same
    /// run. The report's lesson was "after one failure, escalate immediately": every retry burns
    /// trust with the site, and a solved token lives about two minutes, so the round trip of the
    /// model deciding to ask is time the token does not have.
    /// </summary>
    private async Task<ComputerToolResult> HandOffHumanGateAsync(ComputerToolResult gated, string? conversationId,
        CancellationToken ct, Action<HostControlProgress> onProgress)
    {
        string gate = gated.Text ?? "";
        int start = gate.IndexOf("HUMAN_GATE: ", StringComparison.Ordinal);
        string detail = start >= 0 ? gate[(start + "HUMAN_GATE: ".Length)..] : gate;
        int sentence = detail.IndexOf(" — ", StringComparison.Ordinal);
        string what = Trim(sentence > 0 ? detail[..sentence] : detail, 160);
        string reason = $"Please clear the human check on my desktop ({what}). Tick or solve it, then hand back — " +
                        "I submit straight away, because the token expires about two minutes after you solve it.";
        var takeover = await RequestHumanAsync(JsonSerializer.Serialize(new { reason }), conversationId, ct, onProgress);
        return AfterAutomaticTakeover(gated, takeover);
    }

    /// <summary>The gated call's own text, which may quote the page, then how the takeover went and what to do now,
    /// which the model must act on while the solved token lasts. Text carries both, and the parts travel beside it.</summary>
    internal static ComputerToolResult AfterAutomaticTakeover(ComputerToolResult gated, ComputerToolResult takeover)
    {
        takeover.ToolText = gated.Text ?? "";
        takeover.HarnessText = "The desktop was handed to Klives automatically. " + takeover.Text;
        takeover.Text = takeover.ToolText + "\n\n" + takeover.HarnessText;
        return takeover;
    }

    [SupportedOSPlatform("windows")]
    private async Task<ComputerToolResult> RunOnDesktopAsync(string toolName, string? argsJson, CancellationToken ct,
        Action<HostControlProgress> onProgress) =>
        (await RunOnDesktopDetailedAsync(toolName, argsJson, ct, onProgress)).Result;

    [SupportedOSPlatform("windows")]
    private async Task<(ComputerToolResult Result, ContainerToolAdapter.ContainerToolFailureKind Kind)> RunOnDesktopDetailedAsync(
        string toolName, string? argsJson, CancellationToken ct, Action<HostControlProgress> onProgress)
    {
        const ContainerToolAdapter.ContainerToolFailureKind failed = ContainerToolAdapter.ContainerToolFailureKind.Infrastructure;
        var demiurge = ResolveDemiurge();
        var desktops = demiurge?.Desktops;
        if (demiurge == null || desktops == null)
            return (ComputerToolResult.Fail("KliveAgent's desktop is unavailable: the Demiurge desktop subsystem is not running on this host."), failed);
        EnsureSubscribed(demiurge);

        var settings = demiurge.Settings?.Get(OwnerID) ?? new StewardSettings { StewardID = OwnerID };
        bool framebufferIndependent = StewardTierRouter.CanRunWithoutFramebuffer(toolName);
        if (framebufferIndependent)
        {
            // Terminal and structured browser control keep working through a framebuffer outage;
            // they only need Docker and the image.
            string? bootstrap = await desktops.TryBootstrapAsync(settings.DesktopImage, ct);
            if (bootstrap != null)
                return (ComputerToolResult.Fail("KliveAgent's desktop runtime is not ready: " + bootstrap), failed);
        }
        else
        {
            string? problem = await EnsureReadyAsync(desktops, settings.DesktopImage, ct, onProgress);
            if (problem != null) return (ComputerToolResult.Fail(problem), failed);
        }

        ContainerToolAdapter? adapter = null;
        var adapterForProbe = () => adapter;
        adapter = await desktops.GetAdapterForAgentAsync(OwnerSteward, AgentID,
            resolveSecretsAsync: SecretResolverFor(toolName, argsJson, adapterForProbe, ct),
            actionSettleMs: settings.ComputerActionSettleMs,
            typingDelayMs: settings.ComputerTypingDelayMs,
            requireVisualReady: !framebufferIndependent,
            ct: ct);
        var result = await adapter.ExecuteAsync(toolName, argsJson, ct);
        knownContainerID = DesktopContainerID ?? knownContainerID;

        if (!result.Success && result.FailureKind is ContainerToolAdapter.ContainerToolFailureKind.Infrastructure
                or ContainerToolAdapter.ContainerToolFailureKind.Cancelled)
            readyUntilUtc = DateTime.MinValue; // readiness must be re-proved before the next visual action

        if (result.Jpeg is { Length: > 0 } frame)
            lock (frameLock) lastFrameJpeg = frame;
        return (Map(result), result.FailureKind);
    }

    /// <summary>Self-heals Docker/the image, provisions or resumes the desktop and probes it, at most
    /// once per <see cref="ReadinessTtl"/>. Returns null when ready, else an actionable reason.</summary>
    [SupportedOSPlatform("windows")]
    private async Task<string?> EnsureReadyAsync(ContainerDesktopManager desktops, string image, CancellationToken ct,
        Action<HostControlProgress> onProgress)
    {
        if (DateTime.UtcNow < readyUntilUtc && DesktopContainerID != null) return null;
        await readinessGate.WaitAsync(ct);
        try
        {
            if (DateTime.UtcNow < readyUntilUtc && DesktopContainerID != null) return null;
            onProgress(new HostControlProgress
            {
                Note = "Starting my computer…",
                Activity = new AgentActivityEvent { Kind = "action", Text = "starting KliveAgent's desktop" },
            });
            var readiness = await desktops.EnsureDesktopReadyAsync(OwnerSteward, AgentID, image, ct);
            if (!readiness.Ok)
            {
                readyUntilUtc = DateTime.MinValue;
                return "KliveAgent's desktop is not ready: " + readiness.Summary
                    + " If Docker is down, self-repair has been started; continue with non-desktop work and retry the computer in a few minutes.";
            }
            knownContainerID = readiness.ContainerID ?? knownContainerID;
            readyUntilUtc = DateTime.UtcNow + ReadinessTtl;
            return null;
        }
        catch (DesktopCapacityException ex)
        {
            return ex.Message;
        }
        finally { readinessGate.Release(); }
    }

    /// <summary>Typing-time secret substitution: encrypted-vault {Name} tokens, then shared-registry
    /// {account:service/field} references. Values exist in plaintext only inside the desktop's input
    /// path; an unknown or ambiguous account reference fails the action loudly instead of typing it.</summary>
    private async Task<string> ResolveSecretsAsync(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('{')) return text ?? string.Empty;
        var host = ResolveHost();
        if (host?.Secrets != null)
            text = (await new SecretSubstituter(host.Secrets).ResolveAsync(text)).text;
        var registry = ResolveRegistry();
        if (registry != null) text = registry.ResolveAccountPlaceholders(text, "KliveAgent");
        return text;
    }

    private static readonly System.Text.RegularExpressions.Regex VaultToken = new(@"\{([A-Za-z0-9_\-\.]+)\}", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex AccountRef = new(@"\{account:([^{}]+)\}",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// The resolver one desktop call gets. A secret that would be TYPED goes only where it belongs: an
    /// account reference into a page of that account's own site, a vault value into a web page in the
    /// browser. Anywhere else — another site, a terminal, a window that is not the browser, a page whose
    /// address cannot be read — it is refused at once with what to do instead, because a page or an injected
    /// instruction can ask for {account:github.com/password} and would otherwise receive the real value.
    /// Calls that never type (the CAPTCHA solver looking up its own key) resolve as before.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private Func<string, Task<string>> SecretResolverFor(string toolName, string? argsJson, Func<ContainerToolAdapter?> adapter,
        CancellationToken ct)
    {
        if (TypingDestination(toolName, argsJson, null) == null) return ResolveSecretsAsync;
        Task<(string? Host, string Where)>? probe = null;   // where the call types: looked up once, checked for every secret
        return text =>
        {
            var vault = ResolveHost()?.Secrets;
            var registry = ResolveRegistry();
            return ResolveForDestinationAsync(text,
                name => vault != null && vault.Exists(name),
                () => probe ??= ProbeTypingDestinationAsync(adapter(), TypingDestination(toolName, argsJson, DesktopContainerID)!, ct),
                async t => vault == null ? t : (await new SecretSubstituter(vault).ResolveAsync(t)).text,
                t => registry == null ? t : registry.ResolveAccountPlaceholders(t, "KliveAgent"));
        };
    }

    /// <summary>
    /// Fills in the secrets of one text, or throws with what the model can do about it when one of them does
    /// not belong where the text is going. Account references are checked after the vault values are in, since
    /// a stored value may itself hold one.
    /// </summary>
    internal static async Task<string> ResolveForDestinationAsync(string? text, Func<string, bool> inVault,
        Func<Task<(string? Host, string Where)>> probe, Func<string, Task<string>> fillVault, Func<string, string> fillAccounts)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('{')) return text ?? string.Empty;
        if (VaultToken.Matches(text).Any(m => inVault(m.Groups[1].Value)))
        {
            var (host, where) = await probe();
            if (host == null)
                throw new InvalidOperationException($"Not typed: a saved secret may only be typed into a web page in the browser, and this is {where}. " + WhereToTypeInstead);
            text = await fillVault(text);
        }
        foreach (string service in AccountRef.Matches(text)
                     .Select(m => AccountRegistry.AccountRegistryStore.NormalizeService(m.Groups[1].Value.Split('/')[0]))
                     .Where(k => k.Length > 0).Distinct(StringComparer.Ordinal))
        {
            var (host, where) = await probe();
            if (host != null && HostMatchesService(host, service)) continue;
            string belongs = !service.Contains('.') && SiteFamily(service) == null
                ? $"the saved account '{service}' names no site I know, so there is no page it can be typed into. Its service in the account registry must be the site's real host (for example github.com); account_update cannot change it, so say in your reply that it needs correcting"
                : $"the saved {service} credential may only be typed into {service}'s own site, and this is {where}. {WhereToTypeInstead} If {host ?? "that page"} really is this account's login site, the account's service in the registry needs correcting to that host: say so in your reply";
            throw new InvalidOperationException($"Not typed: {belongs}.");
        }
        return fillAccounts(text);
    }

    private const string WhereToTypeInstead =
        "Navigate to the right site first, pass the tabIndex of the tab that shows it (computer_browser_inspect mode=tabs lists them), or use computer_browser_action op=fill with the field's ref, which names its own tab.";

    /// <summary>Where a call types its text: the front window, one tab by id, or a tab by index (-1 is the
    /// active one). <paramref name="Unknown"/> says why the place cannot be told.</summary>
    internal sealed record TypingTarget(bool FrontWindow = false, string? TabId = null, int TabIndex = -1, string? Unknown = null);

    /// <summary>
    /// Where a call types, or null when it types nothing into a page or window. It is worked out the way the
    /// desktop's helper does it: a ref names its own tab whatever tabIndex says, computer_cdp's target comes
    /// before both, and each tool's operation is read from the one argument that tool uses.
    /// </summary>
    internal static TypingTarget? TypingDestination(string toolName, string? argsJson, string? desktop)
    {
        var a = ParseArgs(argsJson);
        string Lower(string name) => (Str(a, name) ?? "").Trim().ToLowerInvariant();
        bool cdp = toolName == "computer_cdp";
        if (toolName == "computer_type") return new TypingTarget(FrontWindow: true);
        if (!(cdp && Lower("action") == "type")
            && !(toolName == "computer_browser_action" && Lower("op") is "fill" or "type" or "select")) return null;

        string? tab = null;
        string target = cdp ? (Str(a, "target") ?? "").Trim() : "";
        if (target == "browser" || target.StartsWith("frame:", StringComparison.Ordinal))
            return new TypingTarget(Unknown: $"the browser target '{Trim(target, 80)}', which names no tab");
        if (target.Length > 0 && target != "page") tab = target;

        if (!string.IsNullOrWhiteSpace(Str(a, "ref")))
        {
            string expanded = BrowserRefAliases.ExpandArguments(desktop ?? "", argsJson, out string? unknown);
            string? refTab = unknown == null ? RefTab(Str(ParseArgs(expanded), "ref")) : null;
            if (refTab == null) return new TypingTarget(Unknown: "a control ref that is no longer known (inspect mode=controls again and use a fresh one)");
            if (tab != null && tab != refTab) return new TypingTarget(Unknown: "a control in a different tab from the target named");
            tab = refTab;
        }
        if (tab != null) return new TypingTarget(TabId: tab);
        int index = !a.TryGetProperty("tabIndex", out _) ? -1 : Int(a, "tabIndex", cdp ? 0 : -1);
        return new TypingTarget(TabIndex: Math.Clamp(index, -1, 200));
    }

    /// <summary>The tab id inside a full control ref (kref1_ and base64url JSON), or null.</summary>
    internal static string? RefTab(string? fullRef)
    {
        const string prefix = "kref1_";
        if (fullRef == null || !fullRef.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string body = fullRef[prefix.Length..].Replace('-', '+').Replace('_', '/');
        try
        {
            using var doc = JsonDocument.Parse(Convert.FromBase64String(body.PadRight(body.Length + (4 - body.Length % 4) % 4, '=')));
            return doc.RootElement.ValueKind == JsonValueKind.Object ? Str(doc.RootElement, "tab") is { Length: > 0 } tab ? tab : null : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<(string? Host, string Where)> ProbeTypingDestinationAsync(ContainerToolAdapter? adapter,
        TypingTarget destination, CancellationToken ct)
    {
        if (destination.Unknown != null) return (null, destination.Unknown);
        if (adapter == null) return (null, "a window that could not be checked");
        if (destination.FrontWindow)
        {
            var windows = await adapter.ExecuteAsync("computer_window_state", "{}", ct);
            if (!FrontWindowIsBrowser(windows.Text))
                return (null, "a front window that is not known to be the web browser (a terminal or another app)");
        }
        var tabs = await adapter.ExecuteAsync("computer_browser_inspect", JsonSerializer.Serialize(new { mode = "tabs", maxItems = 50 }), ct);
        string? url = TabUrl(tabs.Text, destination.TabIndex, destination.TabId);
        if (url == null) return (null, "a page whose address could not be read");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || string.IsNullOrEmpty(uri.Host))
            return (null, $"a page that is not a web site ({Trim(url, 80)})");
        return (uri.Host.ToLowerInvariant(), uri.Host.ToLowerInvariant());
    }

    private static readonly System.Text.RegularExpressions.Regex WindowLine =
        new(@"^(?<mark>[* ])\s*id=(?<id>\S+).*?\sclass=(?<class>\S+)", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Whether the active window in a computer_window_state listing is a browser. The active-id line carries
    /// xdotool's decimal window id and the list wmctrl's zero-padded hex ones, so they are compared as numbers;
    /// the listing's own '*' (a text comparison, which those two forms never pass) is only the fallback.
    /// </summary>
    internal static bool FrontWindowIsBrowser(string? windowState)
    {
        var lines = (windowState ?? "").Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        long? active = lines.FirstOrDefault(l => l.StartsWith("active-id=", StringComparison.Ordinal)) is { } first
            ? WindowId(first["active-id=".Length..]) : null;
        var windows = lines.Select(l => WindowLine.Match(l)).Where(m => m.Success).ToList();
        var front = active != null
            ? windows.FirstOrDefault(m => WindowId(m.Groups["id"].Value) == active)
            : windows.FirstOrDefault(m => m.Groups["mark"].Value == "*");
        return front != null && System.Text.RegularExpressions.Regex.IsMatch(front.Groups["class"].Value,
            "chrom|firefox|navigator|brave|msedge", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    private static long? WindowId(string text)
    {
        text = text.Trim();
        return text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.AllowHexSpecifier, null, out long hex) ? hex : null
            : long.TryParse(text, System.Globalization.NumberStyles.None, null, out long number) ? number : null;
    }

    /// <summary>The URL of one tab in a computer_browser_inspect mode=tabs result: by id when one is given (null
    /// when it is not listed), else by index, else the active one.</summary>
    internal static string? TabUrl(string? tabsResult, int tabIndex, string? tabId = null)
    {
        string text = tabsResult ?? "";
        // The listing starts a line; a line about computer events may stand above it.
        int start = text.StartsWith('[') ? 0 : text.IndexOf("\n[", StringComparison.Ordinal) + 1;
        int end = text.LastIndexOf(']');
        if ((start == 0 && !text.StartsWith('[')) || end <= start) return null;
        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            var tabs = doc.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList();
            JsonElement? pick = null;
            foreach (var tab in tabs)
            {
                bool match = tabId != null
                    ? Str(tab, "id") == tabId
                    : tabIndex >= 0
                        ? tab.TryGetProperty("index", out var i) && i.TryGetInt32(out var n) && n == tabIndex
                        : tab.TryGetProperty("active", out var act) && act.ValueKind == JsonValueKind.True;
                if (match) { pick = tab; break; }
            }
            if (pick == null && tabId == null && tabIndex < 0 && tabs.Count == 1) pick = tabs[0];
            return pick is { } p ? Str(p, "url") : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Services known by a bare name, and every site their one sign-in is used on. A bare name matches
    /// nothing else: github.xyz and attacker.github.io are not GitHub.</summary>
    private static readonly (string[] Names, string[] Hosts)[] KnownSites =
    {
        (new[] { "github" }, new[] { "github.com" }),
        (new[] { "gitlab" }, new[] { "gitlab.com" }),
        (new[] { "google", "gmail", "youtube" }, new[] { "google.com", "google.co.uk", "gmail.com", "youtube.com" }),
        (new[] { "microsoft", "outlook", "hotmail", "xbox", "azure" }, new[] { "microsoft.com", "live.com", "microsoftonline.com", "outlook.com", "hotmail.com", "office.com", "xbox.com", "azure.com" }),
        (new[] { "amazon" }, new[] { "amazon.com", "amazon.co.uk", "amazon.de", "amazon.fr", "amazon.it", "amazon.es", "amazon.nl", "amazon.ie", "amazon.ca", "amazon.com.au", "amazon.co.jp" }),
        (new[] { "ebay" }, new[] { "ebay.com", "ebay.co.uk", "ebay.de" }),
        (new[] { "apple", "icloud" }, new[] { "apple.com", "icloud.com" }),
        (new[] { "facebook", "meta" }, new[] { "facebook.com", "meta.com" }),
        (new[] { "instagram" }, new[] { "instagram.com" }),
        (new[] { "twitter", "x" }, new[] { "x.com", "twitter.com" }),
        (new[] { "reddit" }, new[] { "reddit.com" }),
        (new[] { "discord" }, new[] { "discord.com", "discordapp.com" }),
        (new[] { "tumblr" }, new[] { "tumblr.com" }),
        (new[] { "wordpress" }, new[] { "wordpress.com" }),
        (new[] { "pinterest" }, new[] { "pinterest.com", "pinterest.co.uk" }),
        (new[] { "tiktok" }, new[] { "tiktok.com" }),
        (new[] { "linkedin" }, new[] { "linkedin.com" }),
        (new[] { "twitch" }, new[] { "twitch.tv" }),
        (new[] { "roblox" }, new[] { "roblox.com" }),
        (new[] { "steam" }, new[] { "steampowered.com", "steamcommunity.com" }),
        (new[] { "csfloat" }, new[] { "csfloat.com" }),
        (new[] { "openrouter" }, new[] { "openrouter.ai" }),
        (new[] { "openai", "chatgpt" }, new[] { "openai.com", "chatgpt.com" }),
        (new[] { "huggingface" }, new[] { "huggingface.co" }),
        (new[] { "kraken" }, new[] { "kraken.com" }),
        (new[] { "binance" }, new[] { "binance.com" }),
        (new[] { "coinbase" }, new[] { "coinbase.com" }),
        (new[] { "paypal" }, new[] { "paypal.com" }),
        (new[] { "stripe" }, new[] { "stripe.com" }),
        (new[] { "cloudflare" }, new[] { "cloudflare.com" }),
        (new[] { "spotify" }, new[] { "spotify.com" }),
        (new[] { "netflix" }, new[] { "netflix.com" }),
        (new[] { "dropbox" }, new[] { "dropbox.com" }),
        (new[] { "notion" }, new[] { "notion.so", "notion.com" }),
        (new[] { "yahoo" }, new[] { "yahoo.com" }),
        (new[] { "proton", "protonmail" }, new[] { "proton.me", "protonmail.com" }),
    };

    /// <summary>Hosts under which strangers get a subdomain (or publish pages): only the host itself counts as
    /// the site.</summary>
    private static readonly HashSet<string> SharedHosts = new(StringComparer.Ordinal)
    {
        "tumblr.com", "wordpress.com", "blogspot.com", "substack.com", "medium.com", "itch.io", "github.io", "gitlab.io",
        "netlify.app", "vercel.app", "pages.dev", "workers.dev", "herokuapp.com", "web.app", "firebaseapp.com",
        "azurewebsites.net", "cloudfront.net", "amazonaws.com", "glitch.me", "replit.app", "repl.co", "weebly.com",
        "wixsite.com", "neocities.org", "carrd.co", "myshopify.com",
    };
    private static readonly HashSet<string> StrangersPages = new(StringComparer.Ordinal)
    {
        "sites.google.com", "docs.google.com", "script.google.com",
    };

    /// <summary>The known sites a service key (a bare name, or one of their hosts) signs in to, or null.</summary>
    private static string[]? SiteFamily(string key) =>
        KnownSites.FirstOrDefault(site => site.Names.Contains(key, StringComparer.Ordinal) || site.Hosts.Contains(key, StringComparer.Ordinal)).Hosts;

    /// <summary>
    /// Whether a page host belongs to an account's service key (as the registry normalises it): the same host,
    /// a subdomain of it, its parent ("accounts.google.com" on google.com), or another site of the same known
    /// sign-in ("gmail.com" on accounts.google.com). A bare name ("github") matches only the sites listed for it.
    /// </summary>
    internal static bool HostMatchesService(string host, string serviceKey)
    {
        static string Clean(string? name)
        {
            name = (name ?? "").Trim().TrimEnd('.').ToLowerInvariant();
            return name.StartsWith("www.", StringComparison.Ordinal) ? name[4..] : name;
        }
        host = Clean(host);
        string key = Clean(serviceKey);
        if (host.Length == 0 || key.Length == 0) return false;
        if (host == key) return true;
        if (StrangersPages.Contains(host)) return false;
        static bool Covers(string site, string host) =>
            host == site || (!SharedHosts.Contains(site) && host.EndsWith("." + site, StringComparison.Ordinal));
        if (SiteFamily(key) is { } sites && sites.Any(site => Covers(site, host))) return true;
        return key.Contains('.')
            && (Covers(key, host) || (host.Contains('.') && key.EndsWith("." + host, StringComparison.Ordinal)));
    }

    internal static ComputerToolResult Map(ContainerToolAdapter.ContainerToolResult result)
    {
        var frames = (result.Frames ?? new List<ComputerFrame>())
            .Where(f => f.Jpeg is { Length: > 0 })
            .Select(f => new ClipFrame { Jpeg = f.Jpeg, OffsetMs = f.OffsetMs, IsSettled = f.IsSettled, HasGrid = f.HasCoordinateGrid })
            .ToList();
        return new ComputerToolResult
        {
            Success = result.Success,
            Text = result.Text,
            ErrorMessage = result.Success ? null : result.Text,
            ModelImageJpeg = result.Jpeg,
            ModelImageFrames = frames.Count > 0 ? frames : null,
            AnnotatedJpeg = result.Jpeg,
        };
    }

    // ── Approval gate ──

    private async Task<ComputerToolResult> ConfirmAsync(string? argsJson, string? conversationId, bool click, CancellationToken ct,
        Action<HostControlProgress> onProgress)
    {
        var args = ParseArgs(argsJson);
        string summary = Str(args, "summary") ?? (click ? "Perform an irreversible click" : "Perform an irreversible action");
        var host = ResolveHost();
        if (host?.Approvals == null)
            return ComputerToolResult.Fail($"No approval channel is available (HostControlManager is not running), so \"{summary}\" was NOT performed.");

        if (!OperatingSystem.IsWindows())
            return ComputerToolResult.Fail($"KliveAgent's desktop is unavailable, so \"{summary}\" was NOT performed.");

        // Klives approves the desktop as it is now, not the last frame some earlier tool happened to take.
        var now = await RunOnDesktopAsync("computer_screenshot", "{}", ct, onProgress);
        byte[]? frame = now.Success ? now.ModelImageJpeg : null;
        if (!click)
        {
            if (frame == null) lock (frameLock) frame = lastFrameJpeg;
            bool approvedAction = await host.Approvals.RequestAsync(summary, frame, ct, onProgress);
            return approvedAction
                ? ComputerToolResult.Ok($"APPROVED: {summary}. Proceed with the action now.")
                : ComputerToolResult.Fail($"DENIED: {summary}. Nothing was performed. Stop and report this to Klives.");
        }

        if (!HasInt(args, "x") || !HasInt(args, "y"))
            return ComputerToolResult.Fail($"computer_confirm_and_click needs the x and y of the control, so \"{summary}\" was NOT performed.");
        int x = Int(args, "x"), y = Int(args, "y");
        if (frame == null)
            return ComputerToolResult.Fail($"Could not capture the desktop to show Klives where the click lands, so \"{summary}\" was NOT performed. " + now.Text);

        // The point the click will land on is marked on what he sees, so a harmless summary cannot carry a
        // click on something else.
        var marked = new ScreenCapturer().Annotate(frame, $"Click lands here ({x},{y})", x, y);
        bool approved = await host.Approvals.RequestAsync(ClickApprovalText(summary, x, y, conversationId), marked, ct, onProgress);
        if (!approved)
            return ComputerToolResult.Fail($"DENIED: {summary}. Nothing was performed. Stop and report this to Klives.");

        // What he approved must still be what is under the point: a page that moved on while he decided
        // (a new dialog, a re-laid-out form) would turn the approved click into a different one.
        var after = await RunOnDesktopAsync("computer_screenshot", "{}", ct, onProgress);
        if (!after.Success || after.ModelImageJpeg is not { Length: > 0 } afterFrame || ClickAreaChanged(frame, afterFrame, x, y))
            return ComputerToolResult.Fail(
                $"NOT CLICKED: the desktop around ({x},{y}) changed while Klives was approving \"{summary}\", so the approved click could land on something else. " +
                "Look at the screen again and ask again with computer_confirm_and_click.");

        string clickArgs = JsonSerializer.Serialize(new { x, y, button = Str(args, "button") ?? "left" });
        var clicked = await RunOnDesktopAsync("computer_click", clickArgs, ct, onProgress);
        // The harness's own sentence, then what the click landed on, which quotes the page.
        clicked.Text = clicked.Success
            ? $"APPROVED and clicked ({x},{y}) [{Trim(summary, 300)}].\n" + KliveAgentOutsideContent.Fence("the page that was clicked", Trim(clicked.Text, 1500))
            : $"APPROVED [{summary}], but the click at ({x},{y}) did not go through: " + clicked.Text;
        return clicked;
    }

    /// <summary>What Klives reads before an irreversible click. The Discord prompt carries text only, so it says
    /// where the marked screenshot is.</summary>
    internal static string ClickApprovalText(string summary, int x, int y, string? conversationId) =>
        $"{summary} (click at {x},{y}). The exact point is marked on the screenshot, which only the website shows: "
        + (string.IsNullOrWhiteSpace(conversationId) ? KliveAgent.WebsiteBaseUrl + "/kliveagent" : KliveAgent.ConversationLink(conversationId));

    /// <summary>Mean luma change at or above which the area around an approved click counts as changed.</summary>
    internal const double ClickAreaChangeThreshold = 6.0;

    /// <summary>
    /// Whether the area around (x,y) looks different in two frames of the same desktop: a 32×32 grayscale
    /// thumbnail of a 240×140 box around the point, compared by mean luma difference. Different frame
    /// sizes count as changed.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static bool ClickAreaChanged(byte[] beforeJpeg, byte[] afterJpeg, int x, int y)
    {
        try
        {
            using var before = (System.Drawing.Bitmap)System.Drawing.Image.FromStream(new MemoryStream(beforeJpeg));
            using var after = (System.Drawing.Bitmap)System.Drawing.Image.FromStream(new MemoryStream(afterJpeg));
            if (before.Width != after.Width || before.Height != after.Height) return true;
            var box = System.Drawing.Rectangle.Intersect(new System.Drawing.Rectangle(x - 120, y - 70, 240, 140),
                new System.Drawing.Rectangle(0, 0, before.Width, before.Height));
            if (box.Width <= 0 || box.Height <= 0) return true;
            using var beforeBox = before.Clone(box, before.PixelFormat);
            using var afterBox = after.Clone(box, after.PixelFormat);
            double delta = ScreenCapturer.ThumbDelta(
                ScreenCapturer.GrayThumb(ScreenCapturer.EncodeJpeg(beforeBox, 90)),
                ScreenCapturer.GrayThumb(ScreenCapturer.EncodeJpeg(afterBox, 90)));
            return delta >= ClickAreaChangeThreshold;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>A perceptual signature of KliveAgent's desktop, for wait_for's screen watch (null when no
    /// frame could be taken). Same measure as HostControlManager.CaptureScreenSignature on the host.</summary>
    internal async Task<byte[]?> CaptureScreenSignatureAsync(CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return null;
        return await SignatureOrNullAsync(() => RunOnDesktopAsync("computer_screenshot", "{}", ct, _ => { }), async ex =>
        {
            // A wait can poll for hours: an outage is logged once, not once a poll.
            if (Interlocked.Exchange(ref signatureFailing, 1) == 0)
                await agent.ServiceLogError(ex, "[KliveAgent] could not capture the desktop for a screen wait; the wait goes on.", false);
        }, () => Interlocked.Exchange(ref signatureFailing, 0), ct);
    }

    private int signatureFailing;

    /// <summary>The signature of what <paramref name="shoot"/> captured, or null for any failure (a suspended
    /// desktop with no free slot, one that shows no picture yet, Docker), so one bad poll never ends a wait.
    /// Only the run's own cancellation comes through.</summary>
    [SupportedOSPlatform("windows")]
    internal static async Task<byte[]?> SignatureOrNullAsync(Func<Task<ComputerToolResult>> shoot, Func<Exception, Task> onFailure,
        Action onCaptured, CancellationToken ct)
    {
        try
        {
            var shot = await shoot();
            if (!shot.Success || shot.ModelImageJpeg is not { Length: > 0 } jpeg) return null;
            var signature = ScreenCapturer.GrayThumb(jpeg);
            onCaptured();
            return signature;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            try { await onFailure(ex); } catch { /* logging must not end the wait either */ }
            return null;
        }
    }

    // ── Human takeover ──

    private sealed class ContainerHandoff
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");
        public string ContainerID { get; init; } = "";
        public string Reason { get; init; } = "";
        public TaskCompletionSource<string> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Interacted;
        public long LastInputTicks;
        public bool IsPending => !Completion.Task.IsCompleted;
    }

    /// <summary>Resolves a pending takeover from the website ("done" resumes the run, "cancel" tells
    /// the agent the human could not help). False when no such takeover is pending.</summary>
    public bool ResolveHandoff(string handoffId, string outcome) =>
        !string.IsNullOrWhiteSpace(handoffId)
        && handoffs.TryGetValue(handoffId, out var handoff)
        && handoff.Completion.TrySetResult(outcome == "cancel" ? "cancelled-by-klives" : "done");

    private async Task<ComputerToolResult> RequestHumanAsync(string? argsJson, string? conversationId, CancellationToken ct,
        Action<HostControlProgress> onProgress)
    {
        if (!OperatingSystem.IsWindows()) return ComputerToolResult.Fail("Desktop unavailable.");
        var args = ParseArgs(argsJson);
        string reason = Str(args, "reason") ?? Str(args, "what") ?? "I need you to take over my desktop for a moment.";
        int maxMinutes = Math.Clamp(Int(args, "maxMinutes", await agent.GetIntOmniSetting("KliveAgent_HumanHandoffMaxMinutes", 20)), 1, 240);
        int idleResumeSeconds = Math.Max(10, await agent.GetIntOmniSetting("KliveAgent_TakeoverIdleResumeSeconds", 45));
        // One nudge if nobody has touched the desktop by then. The website card stays live the whole
        // time; this is for when Klives is away from it and the Discord ping scrolled past.
        int reminderMinutes = Math.Max(0, await agent.GetIntOmniSetting("KliveAgent_TakeoverReminderMinutes", 4));

        // The takeover is of THIS desktop: make sure it is up and capture what Klives will land on.
        var before = await RunOnDesktopAsync("computer_screenshot", "{}", ct, onProgress);
        string? containerID = DesktopContainerID;
        if (containerID == null)
            return ComputerToolResult.Fail("Could not hand over: KliveAgent's desktop is not running. " + before.Text);

        var handoff = new ContainerHandoff { ContainerID = containerID, Reason = reason };
        Interlocked.Exchange(ref handoff.LastInputTicks, DateTime.UtcNow.Ticks);
        handoffs[handoff.Id] = handoff;

        string link = string.IsNullOrWhiteSpace(conversationId)
            ? KliveAgent.WebsiteBaseUrl + "/kliveagent"
            : KliveAgent.ConversationLink(conversationId) + "&takeover=1";
        var card = new PendingApproval
        {
            ApprovalId = handoff.Id,
            Message = reason,
            FrameBase64 = before.ModelImageJpeg != null ? Convert.ToBase64String(before.ModelImageJpeg) : null,
            Status = "pending",
            Kind = "intervention",
            SolveUrl = link,
            ContainerId = containerID,
        };
        onProgress(new HostControlProgress
        {
            Note = "Waiting for you to take over my desktop: " + reason,
            Approval = card,
            AnnotatedFrameJpeg = before.AnnotatedJpeg,
            Activity = new AgentActivityEvent { Kind = "approval", Text = "takeover requested: " + Trim(reason, 60) },
        });
        try
        {
            await agent.ExecuteServiceMethod<Omnipotent.Services.KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives",
                $"🖐️ **KliveAgent needs you.** {Trim(reason, 300)}\nTake over its desktop (live, in the chat): {link}");
        }
        catch { /* the website card is the primary channel */ }

        var deadline = DateTime.UtcNow.AddMinutes(maxMinutes);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        long lastHeartbeat = 0;
        bool reminded = reminderMinutes == 0 || reminderMinutes >= maxMinutes;
        string outcome = "timeout";
        var desktops = ResolveDemiurge()?.Desktops;
        try
        {
            while (handoff.IsPending)
            {
                if (ct.IsCancellationRequested) { handoff.Completion.TrySetResult("cancelled"); break; }
                if (DateTime.UtcNow >= deadline) { handoff.Completion.TrySetResult("timeout"); break; }
                if (!reminded && waited.Elapsed >= TimeSpan.FromMinutes(reminderMinutes) && Volatile.Read(ref handoff.Interacted) == 0)
                {
                    reminded = true;
                    try
                    {
                        await agent.ExecuteServiceMethod<Omnipotent.Services.KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives",
                            $"⏳ **Still waiting on you** ({KliveAgentBrain.FormatElapsed(waited.Elapsed)}): {Trim(reason, 240)}\n" +
                            $"My run is paused on it, not stuck. Take over here: {link}");
                    }
                    catch { /* best effort; the card is still live */ }
                }
                // A desktop awaiting Klives counts as in use: idle suspension would stop the container
                // under him and lose the very page (and any solved CAPTCHA) he was asked to work on.
                desktops?.MarkViewed(containerID);
                await Task.WhenAny(handoff.Completion.Task, Task.Delay(1000, CancellationToken.None));
                if (!handoff.IsPending) break;

                // He took control and then went quiet: he is done (or thinking). Resuming early is
                // self-healing — the agent re-observes and can ask again — so it is never destructive.
                if (Volatile.Read(ref handoff.Interacted) == 1)
                {
                    var idle = DateTime.UtcNow - new DateTime(Interlocked.Read(ref handoff.LastInputTicks), DateTimeKind.Utc);
                    if (idle >= TimeSpan.FromSeconds(idleResumeSeconds)) { handoff.Completion.TrySetResult("done"); break; }
                }
                if (waited.ElapsedMilliseconds - lastHeartbeat >= 4000)
                {
                    lastHeartbeat = waited.ElapsedMilliseconds;
                    onProgress(new HostControlProgress
                    {
                        Note = $"Waiting for you to take over my desktop ({KliveAgentBrain.FormatElapsed(waited.Elapsed)}): {Trim(reason, 120)}",
                        Approval = card,
                    });
                }
            }
            outcome = handoff.Completion.Task.IsCompletedSuccessfully ? handoff.Completion.Task.Result : outcome;
        }
        finally
        {
            handoffs.TryRemove(handoff.Id, out _);
            card.Status = outcome == "done" ? "approved" : "denied";
            onProgress(new HostControlProgress
            {
                Note = $"Takeover {outcome}.",
                Approval = card,
                Activity = new AgentActivityEvent { Kind = outcome == "done" ? "action" : "error", Text = "takeover " + outcome },
            });
        }

        if (outcome == "cancelled") return ComputerToolResult.Fail("Takeover cancelled (run stopped).");
        // Whatever he did may have cleared a human check, so its one-attempt rule starts afresh.
        if (outcome == "done" || Volatile.Read(ref handoff.Interacted) == 1)
            ContainerToolAdapter.NoteHumanControl(containerID);
        var after = await RunOnDesktopAsync("computer_screenshot", "{}", ct, onProgress);
        after.Text = outcome switch
        {
            "done" => "Klives took over your desktop and handed it back. If he cleared a CAPTCHA or verification, submit the form NOW — " +
                      "a solved token expires about two minutes after he solved it, so do that before any long inspection. " +
                      "Otherwise re-read the screen (inspect the page) to see what he did, then CONTINUE the task from here. " + after.Text,
            "cancelled-by-klives" => "Klives declined the takeover — he could not or would not do it. Find another route, or report what is blocking you. " + after.Text,
            _ => $"Nobody took over within {maxMinutes} min; the obstacle may still be there. Decide whether to try another route, ask again with request_human, or report the blocker. " + after.Text,
        };
        after.Success = outcome == "done" && after.Success;
        return after;
    }

    /// <summary>Tracks Klives' input on KliveAgent's desktop (idle-after-interaction auto-resume) and
    /// resumes a takeover when his remote-control session ends after he actually did something.</summary>
    private void EnsureSubscribed(Demiurge.Demiurge demiurge)
    {
        if (ReferenceEquals(subscribedDemiurge, demiurge)) return;
        lock (handoffs)
        {
            if (ReferenceEquals(subscribedDemiurge, demiurge)) return;
            if (subscribedDemiurge != null)
            {
                subscribedDemiurge.ExternalDesktopInputApplied -= OnExternalInput;
                subscribedDemiurge.ExternalDesktopRemoteControlEnded -= OnExternalSessionEnded;
            }
            demiurge.ExternalDesktopInputApplied += OnExternalInput;
            demiurge.ExternalDesktopRemoteControlEnded += OnExternalSessionEnded;
            subscribedDemiurge = demiurge;
        }
    }

    private void OnExternalInput(DesktopContainerRecord record)
    {
        if (!ExternalDesktopOwners.IsExternal(record.StewardID)) return;
        foreach (var handoff in handoffs.Values.Where(h => h.IsPending && h.ContainerID == record.ContainerID))
        {
            Interlocked.Exchange(ref handoff.Interacted, 1);
            Interlocked.Exchange(ref handoff.LastInputTicks, DateTime.UtcNow.Ticks);
        }
    }

    private void OnExternalSessionEnded(DesktopContainerRecord record, int inputEvents)
    {
        if (!ExternalDesktopOwners.IsExternal(record.StewardID) || inputEvents <= 0) return;
        foreach (var handoff in handoffs.Values.Where(h => h.IsPending && h.ContainerID == record.ContainerID))
            handoff.Completion.TrySetResult("done");
    }

    // ── Argument helpers ──

    private static JsonElement ParseArgs(string? json)
    {
        try
        {
            var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement : JsonDocument.Parse("{}").RootElement;
        }
        catch { return JsonDocument.Parse("{}").RootElement; }
    }

    private static string? Str(JsonElement a, string name) =>
        a.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    private static int Int(JsonElement a, string name, int fallback = 0) =>
        TryInt(a, name, out int v) ? v : fallback;

    private static bool HasInt(JsonElement a, string name) => TryInt(a, name, out _);

    /// <summary>A whole number, or one written as text, as the desktop adapter reads them.</summary>
    private static bool TryInt(JsonElement a, string name, out int value)
    {
        value = 0;
        return a.TryGetProperty(name, out var e) && (e.ValueKind == JsonValueKind.Number ? e.TryGetInt32(out value)
            : e.ValueKind == JsonValueKind.String && int.TryParse(e.GetString(), out value));
    }

    private static string Trim(string text, int max) => string.IsNullOrEmpty(text) || text.Length <= max ? text ?? "" : text[..max] + "…";
}
