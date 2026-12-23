namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Maps a capability tier to (a) the model that serves it and (b) the tools it may use
    /// (§6.1). Model routing now reads from PER-STEWARD settings (StewardSettingsStore), not
    /// OmniSettings — every Steward owns its own price/model list. Tool gating is a static table:
    /// every tier owns a desktop; text workers operate it through structured OCR/DOM tools while
    /// image-capable workers also receive the complete pixel/coordinate surface.
    /// </summary>
    public class StewardTierRouter
    {
        private readonly StewardSettingsStore settings;

        public StewardTierRouter(StewardSettingsStore settings)
        {
            this.settings = settings;
        }

        public string GetModelForTier(string stewardID, StewardAgentTier tier) => settings.Get(stewardID).ModelForTier(tier);
        public string GetCommanderModel(string stewardID) => settings.Get(stewardID).CommanderModel;
        public string GetUtilityModel(string stewardID) => settings.Get(stewardID).UtilityModel;
        public IReadOnlyList<string> GetRoutesForTier(string stewardID, StewardAgentTier tier) => settings.Get(stewardID).RoutesForTier(tier);
        public IReadOnlyList<string> GetCommanderRoutes(string stewardID) => settings.Get(stewardID).CommanderRoutes;
        public IReadOnlyList<string> GetUtilityRoutes(string stewardID) => settings.Get(stewardID).UtilityRoutes;

        // ── Tool gating ──

        /// <summary>Tools available to every tier (HTTP/files/messaging/agent lifecycle).</summary>
        private static readonly HashSet<string> TextTierTools = new(StringComparer.Ordinal)
        {
            "http_request",
            "grep", "search_code", "read_code_file", "list_code_directory", "get_global_path",
            "read_file", "write_file", "list_files", "stat_file", "resolve_steward_path", "make_directory", "move_file", "copy_file", "delete_file", "mark_file_important",
            "send_agent_message", "spawn_sub_agent",
            "create_stimulus_hook", "list_stimulus_hooks", "delete_stimulus_hook",
            "request_user_approval", "request_budget_increase", "record_money_spend",
            "vault_save", "vault_list",
            "update_plan", "report_progress",
            "list_steward_directives", "acknowledge_steward_directive", "complete_steward_directive",
            "update_observable", "list_observables",
            "select_primary_result", "update_story", "showcase_result",
            "update_checkpoint", "get_checkpoint",
            "account_register", "account_list", "account_update", "record_external_action",
            "klivemail_create_mailbox", "klivemail_list_messages", "klivemail_get_message", "klivemail_wait_for_code", "klivemail_send",
            "recall_memories", "recall_memories_by_tag", "save_memory", "save_shortcut", "get_shortcuts", "delete_memory",
            "search_knowledge", "read_knowledge_doc", "web_search", "web_fetch",
            "query_events", "cross_steward_search",
            "playbook_get", "playbook_save", "playbook_list",
        };

        /// <summary>
        /// Code that runs on the host as Omnipotent: in-process C# and host PowerShell/Bash. Workers browse
        /// and read mail, so a page or message steering one must not reach these; a worker gets them only
        /// when Klives turns on AllowWorkerHostShell. Its own desktop terminal is unaffected.
        /// </summary>
        private static readonly HashSet<string> HostCodeTools = new(StringComparer.Ordinal)
        {
            "run_script", "execute_csharp", "run_powershell", "run_bash",
        };

        /// <summary>Tools reserved to the Commander (strategy/lifecycle-level), not sub-agents.</summary>
        private static readonly HashSet<string> CommanderOnlyTools = new(StringComparer.Ordinal)
        {
            "select_primary_result", "update_story",
            "complete_steward", "request_user_approval", "request_budget_increase", "request_human", "retire_sub_agent", "assign_plan_work",
            // (record_money_spend is open to workers, but only for purchases they already made: StewardPurchaseRecorder.)
            // Deciding what happens to a retired agent's work is a staffing decision, and staffing is
            // the Commander's. A worker offered these would be able to quietly drop work it never owned.
            "list_handovers", "claim_handover",
            "update_steward", "update_plan_progress",
            // Klives talks to the Commander, not to the roster: a worker reports upward with
            // send_agent_message and the Commander decides what reaches him.
            "reply_to_klives",
            // Councils and the Grand Plan are the Commander's strategic instruments — sub-agents
            // execute under the plan, they don't set or revise it. (These are also absent from
            // TextTierTools, so IsToolAllowed already blocks them; this makes the intent explicit.)
            "convene_council", "submit_grand_plan", "amend_grand_plan", "get_grand_plan",
        };

        /// <summary>The full set of computer-use tools backed by an agent-owned container.</summary>
        private static readonly HashSet<string> ComputerTools = new(StringComparer.Ordinal)
        {
            "computer_screenshot", "computer_find_text", "computer_click_text", "computer_window_state", "computer_read_screen",
            "computer_move", "computer_mouse_move_relative", "computer_click", "computer_drag",
            "computer_mouse_down", "computer_mouse_up", "computer_scroll", "computer_type",
            "computer_key", "computer_key_down", "computer_key_up", "computer_release_all",
            "computer_wait", "computer_open_browser", "computer_navigate", "computer_browser_inspect", "computer_browser_action", "computer_click_browser_control", "computer_focus_window", "computer_launch_app",
            "computer_upload_file",
            "computer_terminal",
            "computer_cdp",
            "computer_clipboard_get", "computer_clipboard_set",
            "computer_confirm_action", "computer_confirm_and_click",
            // Not a computer_* perception tool, but a desktop-preflight — gate it to the tiers that
            // actually get a desktop so text/image sub-agents aren't offered a no-op.
            "ensure_desktop_ready",
        };

        internal static IReadOnlySet<string> KnownComputerToolNames => ComputerTools;

        /// <summary>
        /// The only Steward computer operation whose result has no useful text representation.
        /// Everything else is available without model image input: OCR supplies screen text and
        /// coordinates, DOM/accessibility supplies browser targets, and all pointer/keyboard
        /// operations can consume coordinates discovered by those structured observations.
        /// </summary>
        private static readonly HashSet<string> ImagePerceptionTools = new(StringComparer.Ordinal)
        {
            "computer_screenshot",
        };

        /// <summary>
        /// Image-capable tiers receive raw screenshots only when the steward/model image channel is
        /// actually enabled. Every tier receives every operation that has a text/structured
        /// observation path, including coordinate actions whose points came from OCR or DOM.
        /// </summary>
        public bool IsToolAllowed(StewardAgentTier tier, string toolName, bool visionEnabled, bool hostCodeAllowed = false)
        {
            if (HostCodeTools.Contains(toolName)) return hostCodeAllowed;
            if (TextTierTools.Contains(toolName)) return true;
            if (ComputerTools.Contains(toolName))
            {
                if (!RequiresImagePerception(toolName)) return true;
                return visionEnabled && tier is StewardAgentTier.TextImage
                    or StewardAgentTier.TextImageVideo
                    or StewardAgentTier.TextImageVideoAudio;
            }
            return false;
        }

        /// <summary>Compatibility overload for callers asking about the tier's maximum capability.</summary>
        public bool IsToolAllowed(StewardAgentTier tier, string toolName) =>
            IsToolAllowed(tier, toolName, visionEnabled: tier != StewardAgentTier.Text);

        /// <summary>Whether this Steward's workers may run host code: both Klives' switches must be on.</summary>
        public bool WorkerHostCodeAllowed(string stewardID)
        {
            var s = settings.Get(stewardID);
            return s.AllowHostShell && s.AllowWorkerHostShell;
        }

        /// <summary>
        /// Calls that would run code on the host: the host tools themselves, and a stimulus hook whose
        /// source is a script (it compiles and loops C# inside Omnipotent).
        /// </summary>
        public static bool RunsHostCode(string toolName, string? argumentsJson)
        {
            if (HostCodeTools.Contains(toolName)) return true;
            if (toolName != "create_stimulus_hook" || string.IsNullOrWhiteSpace(argumentsJson)) return false;
            try
            {
                var kind = Newtonsoft.Json.Linq.JObject.Parse(argumentsJson)["sourceKind"];
                return kind?.Type == Newtonsoft.Json.Linq.JTokenType.String
                    && string.Equals(((string?)kind)?.Trim(), "script", StringComparison.OrdinalIgnoreCase);
            }
            catch (Newtonsoft.Json.JsonException) { return false; }
        }

        /// <summary>True only for calls whose model-facing result is raw pixels with no text equivalent.</summary>
        public static bool RequiresImagePerception(string toolName) => ImagePerceptionTools.Contains(toolName);

        /// <summary>
        /// Tools that can remain productive while the VNC framebuffer is unavailable. They use
        /// Docker exec/CDP against the same visible persistent browser or return textual process
        /// state. Their optional post-action screenshot is best-effort.
        /// </summary>
        public static bool CanRunWithoutFramebuffer(string toolName) => toolName is
            "computer_terminal" or "computer_window_state" or
            "computer_open_browser" or "computer_navigate" or
            "computer_browser_inspect" or "computer_browser_action" or "computer_cdp";

        /// <summary>Commander-only tools (complete_steward, budget increase) are gated out of sub-agent loops.</summary>
        public static bool IsCommanderOnly(string toolName) => CommanderOnlyTools.Contains(toolName);

        /// <summary>Every Steward agent owns a lazily provisioned desktop container.</summary>
        public static bool TierGetsDesktop(StewardAgentTier tier) => true;
    }
}
