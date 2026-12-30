using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// How hard Stewards and the agents they run think: two choices on the OmniSettings page, read when Demiurge
    /// starts and followed from then on. Null is "Auto": no level is asked for, as before there was a choice.
    ///
    /// A wake keeps the level it started with, because changing it mid-conversation would drop the cached prompt.
    /// Councils, instant replies and helper calls are left out: their answers are capped at a few hundred tokens,
    /// which thinking counts toward and would use up.
    /// </summary>
    internal sealed class DemiurgeThinking
    {
        internal const string StewardSetting = "Demiurge_StewardThinkingLevel";
        internal const string AgentSetting = "Demiurge_AgentThinkingLevel";

        private volatile string? steward, agent;
        public string? Steward => steward;
        public string? Agent => agent;

        public async Task LoadAsync(OmniService demiurge)
        {
            steward = await ThinkingChoice.ReadAsync(demiurge, StewardSetting);
            agent = await ThinkingChoice.ReadAsync(demiurge, AgentSetting);
        }

        public void Changed(OmniSetting setting)
        {
            if (string.Equals(setting.Name, StewardSetting, StringComparison.OrdinalIgnoreCase)) steward = ThinkingChoice.Level(setting.Value);
            else if (string.Equals(setting.Name, AgentSetting, StringComparison.OrdinalIgnoreCase)) agent = ThinkingChoice.Level(setting.Value);
        }

        /// <summary>The output limit of a turn at this level. Thinking counts toward the limit, and the limits were set
        /// with the models thinking at about medium: high gets the difference on top, so it does not cut answers off.</summary>
        internal static int OutputLimit(int configured, string? level) =>
            level == "high" ? Math.Min(configured + 4_000, 32_768) : configured;
    }
}
