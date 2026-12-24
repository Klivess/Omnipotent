using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>How a v2 tool call is named and classed in the speed record (<see cref="KliveAgent.V2ToolSpeed"/>).</summary>
internal static class V2ToolTimes
{
    /// <summary>Before every v2 tool's name, so its rows are told from v1's.</summary>
    internal const string Prefix = "v2:";

    private static readonly Regex PlainName = new(@"^[A-Za-z][A-Za-z0-9_.\-]{0,60}$", RegexOptions.Compiled);

    /// <summary>The text when it is a plain name (of a service, an operation, a command), else null: anything else could
    /// carry what the call was about.</summary>
    private static string? Name(JToken? value) =>
        value?.Type == JTokenType.String && (string?)value is { } text && PlainName.IsMatch(text.Trim()) ? text.Trim() : null;

    private static string? Join(params string?[] parts) => string.Join(" ", parts.Where(p => p != null)) is { Length: > 0 } all ? all : null;

    /// <summary>Which operation of the tool a call was, or null when only the tool says something. A route is named by the
    /// catalog's own entry, never by the path the call gave.</summary>
    internal static string? OperationOf(string tool, JObject a, OmniCatalog? catalog)
    {
        switch (tool)
        {
            case V2Tools.CallRoute:
                return catalog?.Route((string?)a["method"] ?? "GET", (string?)a["path"] ?? "")?.Id;
            case V2Tools.ServiceOp:
                return Join(Name(a["service"]), Name(a["op"]));
            case V2Tools.Shell:
                string where = string.Equals((string?)a["target"], "desktop", StringComparison.OrdinalIgnoreCase) ? "desktop" : "host";
                string command = ((string?)a["command"] ?? "").Trim();
                int end = command.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
                return Join(where, Name(end < 0 ? command : command[..end]));
            case V2Tools.RunCSharp:
                return a["compileOnly"] is { Type: JTokenType.Boolean } only && (bool)only ? "compile" : null;
            case V2Tools.Computer:
                return Name(a["tool"]);
            case V2Tools.Web:
                return (string?)a["action"] == "fetch" ? "fetch" : "search";
            case V2Tools.Memory:
                return ((string?)a["action"])?.ToLowerInvariant() is "remember" or "forget" ? ((string?)a["action"])!.ToLowerInvariant() : "recall";
            case V2Tools.AgentTool:
                return V2Tools.AgentToolNames.FirstOrDefault(n => n == (string?)a["name"]);
            default:
                return null;
        }
    }

    /// <summary>How a call ended, or null when nothing ran (held for Klives, or refused), which has no time of its own.</summary>
    /// <param name="outcome">Null when the call threw, which it does only when the run was stopped.</param>
    internal static ToolCallOutcome? OutcomeOf(ToolOutcome? outcome, bool runStopped)
    {
        if (outcome == null) return ToolCallOutcome.Stopped;
        if (outcome.HeldReason != null || outcome.Text.StartsWith("Not run:", StringComparison.Ordinal) || outcome.Text.StartsWith("Not called:", StringComparison.Ordinal)) return null;
        if (outcome.Success) return ToolCallOutcome.Ok;
        if (runStopped || outcome.Script?.FailureKind == "stopped") return ToolCallOutcome.Stopped;
        return outcome.TimedOut || outcome.Script?.FailureKind is "timeout" or "compile-timeout" || outcome.Text.StartsWith("timed out", StringComparison.Ordinal)
            ? ToolCallOutcome.Overran : ToolCallOutcome.Error;
    }
}
