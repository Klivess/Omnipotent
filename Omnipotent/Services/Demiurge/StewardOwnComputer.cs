using System.Text.RegularExpressions;

namespace Omnipotent.Services.Demiurge;

/// <summary>
/// Recognises a request to Klives that only asks to restart the agent's own computer. On 2026-12-24 a
/// Commander held up its work for seven hours behind such a card, although its computer had come back by
/// itself meanwhile. An agent restarts its own browser and computer (computer_restart), so a card like that
/// is not opened while it has not tried, and is taken back once the computer works.
/// </summary>
public static partial class StewardOwnComputer
{
    /// <summary>Both must be in the title: whose computer it is and that it should be restarted. The
    /// description names computers for all sorts of reasons.</summary>
    public static bool AsksForRestart(string? title) =>
        !string.IsNullOrWhiteSpace(title) && Own().IsMatch(title) && Restart().IsMatch(title);

    /// <summary>A plain question of this agent about restarting its own computer. One whose approval sets
    /// something in motion (a plan, a budget, a purchase) never is.</summary>
    public static bool IsRestartCard(StewardGate gate, string agentID) =>
        !gate.Resolved && gate.Kind == "action" && gate.EffectOrLegacy == null
        && string.Equals(gate.AgentID ?? "commander", agentID, StringComparison.OrdinalIgnoreCase)
        && AsksForRestart(gate.Title);

    [GeneratedRegex(@"\bmy\s+(?:own\s+|agent\s+|virtual\s+|linux\s+)?(?:desktop|computer|container|screen|display|browser|chromium|vnc)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Own();

    [GeneratedRegex(@"\b(?:restart|reboot|relaunch|recreat|rebuild|reset|repair)\w*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Restart();
}
