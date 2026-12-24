namespace Omnipotent.Services.KliveLLM;

public partial class KliveLLM
{
    /// <summary>The rules of the AIRouter queue that can be turned off one by one. Each is on unless its setting says
    /// otherwise, and turning it off brings the rule before it back from the next decision on.</summary>
    private (string Setting, Action<bool> Apply)[] AIRouterQueueSwitches() => new (string, Action<bool>)[]
    {
        ("AIRouterSeparatePermits", FairUse.SetSeparatePermits),
        ("AIRouterLifetimeByGapBand", FairUse.SetLifetimeByBand),
    };

    private async Task ReadAIRouterQueueSwitchesAsync()
    {
        foreach (var (setting, apply) in AIRouterQueueSwitches()) apply(await GetBoolOmniSetting(setting, true));
    }

    private void ApplyAIRouterQueueSwitch(string setting, string? value)
    {
        foreach (var (name, apply) in AIRouterQueueSwitches())
        {
            if (name != setting || !bool.TryParse(value, out bool on)) continue;
            apply(on);
            _ = ServiceLog($"{setting} turned {(on ? "on" : "off")}.");
        }
    }
}
