using System.Collections.Concurrent;

namespace Omnipotent.Services.KliveLLM;

/// <summary>
/// Off switches for how calls are sent. Each is an OmniSetting, on by default; switched off, the call is sent as it was
/// before the change it names.
/// </summary>
public partial class KliveLLM
{
    /// <summary>Leave out a tools list with nothing in it, on added routers and OpenAI.</summary>
    internal const string OmitEmptyToolsSwitch = "KliveLLM_OmitEmptyTools";

    /// <summary>On the buffered path, set AIRouter's shared pause after a 429 before the refused call hands its slot on.</summary>
    internal const string PauseBeforeReleaseSwitch = "KliveLLM_PauseBeforeSlotRelease";

    /// <summary>Learn from a prompt refused as too long: the limit and the prompt size the refusal states.</summary>
    internal const string LearnFromRefusalsSwitch = "KliveLLM_LearnFromSizeRefusals";

    /// <summary>Ask Omniscience's detective and value questions once more, with more room, when their answer was cut off.</summary>
    internal const string LongerSessionAnswersSwitch = "KliveLLM_LongerSessionAnswers";

    /// <summary>Answer the page's reads of recent summary rows from memory (<see cref="Telemetry.LlmRecentAggregates"/>). Off, they
    /// are read from the ledger's file. Looked at every minute.</summary>
    internal const string RecentAggregatesSwitch = "KliveLLM_RecentAggregatesInMemory";

    private readonly ConcurrentDictionary<string, bool> lastReadSwitches = new(StringComparer.Ordinal);

    /// <summary>Test seam: answers for the switches instead of the settings service.</summary>
    internal Func<string, bool>? SwitchOverride { get; set; }

    /// <summary>Whether a switch is on. A read that fails keeps the last answer (on, when there has been none): settings
    /// that cannot be read must not stop a model call.</summary>
    internal async Task<bool> SwitchedOnAsync(string name)
    {
        if (SwitchOverride is { } answer) return answer(name);
        try { return lastReadSwitches[name] = await GetBoolOmniSetting(name, true).ConfigureAwait(false); }
        catch (Exception) { return !lastReadSwitches.TryGetValue(name, out bool last) || last; }
    }
}
