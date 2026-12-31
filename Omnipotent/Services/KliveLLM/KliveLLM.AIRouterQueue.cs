namespace Omnipotent.Services.KliveLLM;

public partial class KliveLLM
{
    /// <summary>The rules of the AIRouter queue that can be turned off one by one. Each is on unless its setting says
    /// otherwise, except the longer cache lifetime and the short questions that catch up: both cost the agents. Turning one off brings the rule before
    /// it back from the next decision on. AIRouterNewcomersUseIdleSlots includes the short questions that catch up, and
    /// decides whether a conversation keeps its place and its history after a pause.</summary>
    private (string Setting, bool Default, Action<bool> Apply)[] AIRouterQueueSwitches() => new (string, bool, Action<bool>)[]
    {
        ("AIRouterSeparatePermits", true, FairUse.SetSeparatePermits),
        ("AIRouterLifetimeByGapBand", false, FairUse.SetLifetimeByBand),
        ("AIRouterShortQuestionsCatchUp", false, FairUse.SetShortQuestionsCatchUp),
        ("AIRouterReofferHeldSlots", true, FairUse.SetReofferHeldSlots),
        ("AIRouterRaiseForKlives", true, FairUse.SetRaiseForKlives),
        ("AIRouterNewcomersUseIdleSlots", true, FairUse.SetNewcomersUseIdleSlots),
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
        foreach (var (setting, on, apply) in AIRouterQueueSwitches()) apply(await GetBoolOmniSetting(setting, on));
    }

    internal void ApplyAIRouterQueueSwitch(string setting, string? value)
    {
        foreach (var (name, _, apply) in AIRouterQueueSwitches())
        {
            if (name != setting || !bool.TryParse(value, out bool on)) continue;
            apply(on);
            _ = ServiceLog($"{setting} turned {(on ? "on" : "off")}.");
        }
    }
}
