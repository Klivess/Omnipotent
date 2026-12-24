namespace Omnipotent.Services.KliveLLM;

public partial class KliveLLM
{
    /// <summary>The rules of the AIRouter queue that can be turned off one by one. Each is on unless its setting says
    /// otherwise, and turning it off brings the rule before it back from the next decision on.</summary>
    private (string Setting, Action<bool> Apply)[] AIRouterQueueSwitches() => new (string, Action<bool>)[]
    {
        ("AIRouterSeparatePermits", FairUse.SetSeparatePermits),
        ("AIRouterLifetimeByGapBand", FairUse.SetLifetimeByBand),
        ("AIRouterShortQuestionsCatchUp", FairUse.SetShortQuestionsCatchUp),
        ("AIRouterReofferHeldSlots", FairUse.SetReofferHeldSlots),
    };

    /// <summary>The prompt estimate the queue tells a short question by. Null for the one-shots that keep waiting as they
    /// did: a digest rebuild, which nobody waits for, a prompt with pictures, whose estimate says little about what it
    /// costs, and a question allowed a long answer or one without a limit.</summary>
    internal static long? ShortQuestionEstimate(HFWrapper.HFLLMInferenceRequest payload, string? cachePrefixHint, long promptTokens)
        => cachePrefixHint?.StartsWith("demiurge-digest-rebuild-", StringComparison.Ordinal) == true
            || payload.max_tokens is not (> 0 and <= AIRouterResidencyScheduler.ShortAnswerTokens)
            || payload.messages?.Any(m => m != null && MessageHasImage(m)) == true ? null : promptTokens;

    internal async Task ReadAIRouterQueueSwitchesAsync()
    {
        foreach (var (setting, apply) in AIRouterQueueSwitches()) apply(await GetBoolOmniSetting(setting, true));
    }

    internal void ApplyAIRouterQueueSwitch(string setting, string? value)
    {
        foreach (var (name, apply) in AIRouterQueueSwitches())
        {
            if (name != setting || !bool.TryParse(value, out bool on)) continue;
            apply(on);
            _ = ServiceLog($"{setting} turned {(on ? "on" : "off")}.");
        }
    }
}
