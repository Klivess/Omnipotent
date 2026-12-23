using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Services.Demiurge;

/// <summary>
/// Builds the canonical tool set from the same effective perception profile used by the runners.
/// Keeping this in one place prevents the Steward setting, prompt and offered surface from drifting:
/// disabling vision removes only raw-pixel observations, never OCR/DOM/terminal or input capability.
/// </summary>
public static class StewardAgentToolCatalog
{
    public static List<HFWrapper.HFTool> BuildCommanderCanonical(bool visionEnabled)
    {
        var tools = StewardCommanderAgent.BuildCoreToolDefinitions();
        tools.AddRange(StewardCommanderAgent.BuildComputerToolDefinitions(visionEnabled));
        return tools;
    }

    public static List<HFWrapper.HFTool> BuildWorkerCanonical(
        StewardTierRouter router, StewardAgentTier tier, bool visionEnabled, bool hostCodeAllowed = false)
    {
        ArgumentNullException.ThrowIfNull(router);
        var tools = StewardCommanderAgent.BuildCoreToolDefinitions()
            .Where(t => router.IsToolAllowed(tier, t.function.name, visionEnabled, hostCodeAllowed)
                     && !StewardTierRouter.IsCommanderOnly(t.function.name))
            .ToList();
        tools.AddRange(StewardCommanderAgent.BuildComputerToolDefinitions(visionEnabled)
            .Where(t => router.IsToolAllowed(tier, t.function.name, visionEnabled)));
        return tools;
    }

    /// <summary>
    /// Images may be attached only when the Steward permits them, the tier can consume them and the
    /// model KliveLLM routes <paramref name="caller"/> to accepts image input.
    /// </summary>
    public static async Task<bool> ResolveEffectiveVisionAsync(
        KliveLLM.KliveLLM llm,
        bool stewardVisionEnabled,
        StewardAgentTier tier,
        KliveLLM.LlmCaller caller,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(llm);
        if (!stewardVisionEnabled || tier == StewardAgentTier.Text) return false;
        return await SupportsImageInputAsync(token => llm.GetModelCapabilitiesAsync(null, token, caller), ct);
    }

    /// <summary>
    /// A capability lookup outage disables the optional image channel for this wake instead of taking down an
    /// otherwise fully capable text/DOM/CLI agent.
    /// </summary>
    internal static async Task<bool> SupportsImageInputAsync(
        Func<CancellationToken, Task<ModelCapabilities>> getCapabilitiesAsync, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(getCapabilitiesAsync);
        try { return (await getCapabilitiesAsync(ct)).ImageInput; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }
}
