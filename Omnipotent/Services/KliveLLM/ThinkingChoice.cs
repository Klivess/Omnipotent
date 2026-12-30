using Omnipotent.Service_Manager;

namespace Omnipotent.Services.KliveLLM;

/// <summary>
/// "How hard should this think?" as a service offers it on the OmniSettings page: "Auto" is what it does on its own,
/// then come the four levels. A level picked there goes to KliveLLM as the call's fixedThinking.
/// </summary>
internal static class ThinkingChoice
{
    internal const string Auto = "Auto";
    internal static readonly string[] Options = { Auto, "Off", "Low", "Medium", "High" };

    /// <summary>The level a choice names (off, low, medium, high), or null when it leaves thinking as it was.</summary>
    internal static string? Level(string? choice) =>
        (choice ?? "").Trim().ToLowerInvariant() is "off" or "low" or "medium" or "high" ? choice!.Trim().ToLowerInvariant() : null;

    internal static async Task<string?> ReadAsync(OmniService service, string setting) =>
        Level(await service.GetDropdownOmniSetting(setting, Auto, Options));
}
