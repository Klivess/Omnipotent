using Newtonsoft.Json.Linq;
using Omnipotent.Services.ServiceTools;

namespace Omnipotent.Services.KliveAgent;

/// <summary>Which tools one run may use.</summary>
public enum KliveAgentToolProfile
{
    /// <summary>Everything KliveAgent has: runs Klives starts or schedules himself.</summary>
    Full,

    /// <summary>For runs a service starts on its own from text other people wrote (the Alpha Lab reading
    /// papers): the web, and OmniTrader's own research workspace. No host shell, no scripts, no routes called
    /// as Klives, no other service, no schedules, memories or accounts. Both engines enforce it, so it holds
    /// whichever one the engine setting or the conversation's own choice selects: v1 through
    /// <see cref="KliveAgentToolProfiles"/>, v2 through <see cref="V2.V2RunAuthority.ResearchOnly"/>.</summary>
    Research,
}

/// <summary>
/// What a profile leaves out. Enforced twice: the tools are not offered, and a call to one is answered with
/// this refusal instead of running, because a model can name a tool it was never offered. A refusal is an
/// answer, never a wait.
/// </summary>
internal static class KliveAgentToolProfiles
{
    private static readonly HashSet<string> ResearchNative = new(StringComparer.Ordinal)
    {
        "web_search", "web_fetch", "read_knowledge_doc", "wait_for",
        "start_background_tool", "tool_jobs", "tool_speed", "task_ledger",
    };

    /// <summary>The OmniTrader groups the Alpha Lab's brief works with. Their writes stay (ideas, strategies,
    /// backtests are the run's product); the data group is read-only here, its one write messages Klives.</summary>
    private static readonly HashSet<string> ResearchWorkspace = new(StringComparer.Ordinal)
    {
        "omnitrader_research", "omnitrader_studio", "omnitrader_lab", "omnitrader_data",
    };

    /// <summary>The profile a run gets: what its caller asked for, and never more than research for the Alpha Lab,
    /// by whatever way its message arrives.</summary>
    internal static KliveAgentToolProfile For(string? sender, KliveAgentToolProfile asked) =>
        string.Equals(sender, V2.V2RunAuthority.AlphaLab, StringComparison.OrdinalIgnoreCase) ? KliveAgentToolProfile.Research : asked;

    /// <summary>One line for the run's first message, or null for a full run.</summary>
    internal static string? PromptNote(KliveAgentToolProfile profile) => profile != KliveAgentToolProfile.Research ? null
        : "[Tools in this run] This is an unattended research run: web_search, web_fetch, wait_for on a url, and OmniTrader's "
          + "research, studio, lab and data tools. Shell, scripts, omni_api, other services, memory, accounts and scheduling are "
          + "not available and nobody is there to approve them; work without them and report anything they would have been needed for.";

    /// <summary>Whether the profile's runs are offered the tool at all.</summary>
    internal static bool Offers(KliveAgentToolProfile profile, string? tool) =>
        profile != KliveAgentToolProfile.Research
        || (tool != null && (ResearchNative.Contains(tool) || ResearchWorkspace.Contains(tool) || tool == OmniToolCatalog.UniversalServiceTool));

    /// <summary>Why the profile does not run this call, or null when it may.</summary>
    internal static string? Refusal(KliveAgentToolProfile profile, string tool, string? argsJson)
    {
        if (profile != KliveAgentToolProfile.Research) return null;
        string? why = ResearchRefusal(tool, argsJson);
        return why == null ? null
            : $"Not run: {why}. This is a research run, which has the web and OmniTrader's research tools only. "
              + "Do not retry it; carry on with those and say in your report what you could not do.";
    }

    private static string? ResearchRefusal(string tool, string? argsJson)
    {
        if (!Offers(KliveAgentToolProfile.Research, tool)) return $"{tool} is not available";
        switch (tool)
        {
            case "read_knowledge_doc":
            {
                // Only pages this run (or an earlier one) fetched; the rest of the knowledge base is private.
                string id = KliveAgentOutsideContent.ReadString(argsJson, "docId") ?? KliveAgentOutsideContent.ReadString(argsJson, "id") ?? "";
                return KliveAgentOutsideContent.IsWebDocument(id) ? null : "only indexed web pages (doc ids starting \"web:\") can be opened";
            }
            case "wait_for":
                return string.IsNullOrWhiteSpace(KliveAgentOutsideContent.ReadString(argsJson, "check"))
                       && !string.IsNullOrWhiteSpace(KliveAgentOutsideContent.ReadString(argsJson, "url"))
                       && string.IsNullOrWhiteSpace(KliveAgentOutsideContent.ReadString(argsJson, "watch"))
                    ? null : "wait_for can only watch a 'url' here, with no 'check' script and no screen";
            case "start_background_tool":
                return KliveAgentOutsideContent.InnerTool(argsJson) is not { } inner
                    ? "it names no tool to start"
                    : ResearchRefusal(inner.Name, inner.Args);
        }
        return ResearchNative.Contains(tool) ? null : ServiceRefusal(tool, argsJson);
    }

    private static string? ServiceRefusal(string tool, string? argsJson)
    {
        JObject args;
        try { args = string.IsNullOrWhiteSpace(argsJson) ? new JObject() : JObject.Parse(argsJson); }
        catch (Newtonsoft.Json.JsonException) { return "its arguments are not valid JSON"; }
        string Arg(string name) => args[name] is { Type: JTokenType.String } value ? value.Value<string>()!.Trim() : "";

        OmniOperation? operation;
        if (tool == OmniToolCatalog.UniversalServiceTool)
        {
            string op = Arg("op").ToLowerInvariant();
            if (op is "list" or "describe") return null;   // the catalogue only
            operation = OmniToolRegistry.Shared.FindOnService(Arg("service"), Arg("method"));
        }
        else operation = OmniToolRegistry.Shared.FindOnTool(tool, Arg("op"));

        if (operation == null) return "that operation does not exist";
        if (!ResearchWorkspace.Contains(operation.ToolName)) return $"{operation.ToolName} is not part of the research workspace";
        if (operation.Destructive || (operation.Mutating && operation.ToolName == "omnitrader_data"))
            return $"{operation.ToolName} op={operation.Op} is not available";
        return null;
    }
}
