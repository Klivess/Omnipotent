using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Globalization;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>Independent per-Steward behaviour settings. Which router and model a Steward runs on is not one
    /// of them: that is KliveLLM's routing for Demiurge, set on the KliveLLM page. Settings files saved when it
    /// was one still name models; those names are ignored and go the next time the file is saved.</summary>
    public class StewardSettings
    {
        public string StewardID { get; set; } = "";

        public int CommanderMaxOutputTokens { get; set; } = Defaults.CommanderMaxOutputTokens;
        public int SubAgentMaxOutputTokens { get; set; } = Defaults.SubAgentMaxOutputTokens;
        public int UtilityMaxOutputTokens { get; set; } = Defaults.UtilityMaxOutputTokens;

        public int WorkSliceToolCalls { get; set; } = Defaults.WorkSliceToolCalls;
        public int WorkSliceModelTurns { get; set; } = Defaults.WorkSliceModelTurns;
        /// <summary>The context limit: how large a conversation with the model may grow before it is renewed. The model's
        /// own window bounds it further, see <see cref="Demiurge.ResolveContextPolicyAsync"/>.</summary>
        public int WorkSliceTokenBudget { get; set; } = Defaults.WorkSliceTokenBudget;
        /// <summary>Which default for the context limit this file was saved under. Every file spells the limit out, so the
        /// number alone does not say whether anybody chose it.</summary>
        public int ContextLimitVersion { get; set; }
        public int MaxConvergenceTripsPerSlice { get; set; } = Defaults.MaxConvergenceTripsPerSlice;

        /// <summary>
        /// How many of the most recent tool results stay in the model context verbatim. Older ones keep
        /// their tool_call_id pairing but have their bulk text stubbed, since a long wake otherwise
        /// re-uploads every result it ever produced on every subsequent turn. The agent can always re-run
        /// a tool for fresh detail, and the full text stays in the event log.
        /// </summary>
        public int ToolResultKeepRecent { get; set; } = Defaults.ToolResultKeepRecent;

        /// <summary>
        /// Token budget for the recent-event replay inside a wake seed, and how many events are
        /// considered for it. The seed is re-sent on EVERY turn of a wake, and this is its largest
        /// block, so these are the biggest single lever on wake cost.
        ///
        /// They ship at the historical values deliberately: lowering them is a real capability
        /// trade-off, not free. Everything dropped stays on disk and reachable through query_events and
        /// BM25 retrieval, and ScoreEvent keeps the most relevant events rather than truncating blindly
        /// — but tune these against observed agent behaviour, not on assumption.
        /// </summary>
        public int RecentEventsBudget { get; set; } = Defaults.RecentEventsBudget;
        public int RecentEventsConsidered { get; set; } = Defaults.RecentEventsConsidered;

        [JsonProperty("MaxToolCallsPerWake", NullValueHandling = NullValueHandling.Ignore)]
        private int? LegacyMaxToolCallsPerWake
        {
            get => null;
            set { if (value.HasValue) WorkSliceToolCalls = Math.Clamp(value.Value, 5, 200); }
        }
        [JsonProperty("MaxModelTurnsPerWake", NullValueHandling = NullValueHandling.Ignore)]
        private int? LegacyMaxModelTurnsPerWake
        {
            get => null;
            set { if (value.HasValue) WorkSliceModelTurns = Math.Clamp(value.Value, 2, 100); }
        }
        [JsonProperty("MaxLoopTripsPerWake", NullValueHandling = NullValueHandling.Ignore)]
        private int? LegacyMaxLoopTripsPerWake
        {
            get => null;
            set { if (value.HasValue) MaxConvergenceTripsPerSlice = Math.Clamp(value.Value, 1, 20); }
        }

        /// <summary>
        /// Record every tool call in the durable per-intent attempt ledger, warn the acting agent when it
        /// repeats an intent that has already failed, and seed the failed-intent list into every wake.
        /// Turning this off leaves only the in-wake byte-exact convergence guard, which cannot see across
        /// wakes — i.e. it restores the behaviour where an agent silently re-tries yesterday's failure.
        /// </summary>
        public bool AttemptLedgerEnabled { get; set; } = Defaults.AttemptLedgerEnabled;

        /// <summary>
        /// Render the recent-events window as an unbroken chronological tail (older entries compacted, an
        /// explicit notice when anything did not fit) instead of a score-selected subset. Off restores the
        /// relevance-ranked window, which can silently drop the middle of the timeline.
        /// </summary>
        public bool ChronologicalRecentEvents { get; set; } = Defaults.ChronologicalRecentEvents;

        /// <summary>
        /// Maintain the step ledger: one Active step at a time, with its attempt count and next concrete
        /// action seeded ahead of everything else. Off falls back to the digest's prose next-steps as the
        /// only plan of record, which a utility model rewrites after every wake.
        /// </summary>
        public bool StepLedgerEnabled { get; set; } = Defaults.StepLedgerEnabled;

        /// <summary>
        /// Save constraint-shaped messages from Klives ("don't…", "never…", "keep …ing until I say") as
        /// standing RULES rather than one-off steers, so they survive being acknowledged. Off means only an
        /// explicit Rule send becomes durable policy.
        /// </summary>
        public bool AutoPromoteRules { get; set; } = Defaults.AutoPromoteRules;

        /// <summary>
        /// Refuse to open a second approval gate identical to one still awaiting Klives, and seed pending
        /// and recently-resolved approvals into every wake. Off restores unconditional re-asking.
        /// </summary>
        public bool ApprovalDedupe { get; set; } = Defaults.ApprovalDedupe;

        /// <summary>
        /// Re-wake workers whose assignment is still open but which have gone quiet. Off restores the
        /// push-only behaviour where a worker runs again only when the Commander, Klives, its own timer
        /// hook or a slice rollover pushes it — the whole-cost revert for this feature.
        /// </summary>
        public bool WorkerHeartbeatEnabled { get; set; } = Defaults.WorkerHeartbeatEnabled;

        /// <summary>Base quiet period before an open assignment is re-woken.</summary>
        public int WorkerHeartbeatMinutes { get; set; } = Defaults.WorkerHeartbeatMinutes;

        /// <summary>Ceiling for the geometric backoff applied to workers that keep waking unproductively.</summary>
        public int WorkerHeartbeatMaxMinutes { get; set; } = Defaults.WorkerHeartbeatMaxMinutes;

        /// <summary>Soft per-wake ceiling on outbound agent messages (advisory; never blocks a send).</summary>
        public int WorkerMessagesPerWake { get; set; } = Defaults.WorkerMessagesPerWake;

        /// <summary>
        /// Answer Klives' chat messages within seconds: one small interactive-priority model call on a
        /// snapshot of the Steward replies in the Commander's voice while the working loop picks the
        /// message up. Off restores the old behaviour, where the reply waited for the Commander's next
        /// turn boundary.
        /// </summary>
        public bool InstantRepliesEnabled { get; set; } = Defaults.InstantRepliesEnabled;

        /// <summary>
        /// Keep going between wakes: a Commander that ends a productive wake while the step ledger still
        /// has open work, and nobody else is working on it, is woken again within a minute — while its
        /// prompt prefix is still warm — instead of idling until the next keepalive.
        /// </summary>
        public bool MomentumEnabled { get; set; } = Defaults.MomentumEnabled;

        /// <summary>
        /// Hold the Steward in Planning until Klives approves its Grand Plan, and hold every material change
        /// to that plan for him too. Off by default: a new Steward starts working the moment it is created,
        /// and the plan it writes takes effect as soon as it is submitted.
        /// </summary>
        public bool PlanApprovalRequired { get; set; } = Defaults.PlanApprovalRequired;

        public bool VisionEnabled { get; set; } = true;

        // ── Autonomy policy: Klives' hard limits, enforced at tool dispatch (StewardAutonomyPolicy) ──

        /// <summary>Sites agents must never use; navigation, fetches and HTTP calls to them are refused.</summary>
        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)] public List<string> BlockedDomains { get; set; } = new();
        /// <summary>Sites whose first use opens an approval card; an approval lasts a day.</summary>
        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)] public List<string> AskFirstDomains { get; set; } = new();
        /// <summary>Host PowerShell/Bash/C# tools. Off confines agents to their own desktops.</summary>
        public bool AllowHostShell { get; set; } = true;
        /// <summary>
        /// Off by default, and for Stewards saved without it: host PowerShell/Bash/C# scripts and C#
        /// stimulus hooks run unasked, and each is recorded in the Steward's log. On makes each distinct
        /// script wait for Klives' approval card; an approval covers that exact script for a day.
        /// </summary>
        public bool HostCodeRequiresApproval { get; set; }
        /// The same host tools (and script stimulus hooks) for WORKERS, on top of AllowHostShell. Off by
        /// default: workers read web pages and inbound mail, and text there must not be able to steer one
        /// into running code as Omnipotent on the host. Workers keep their own desktop's terminal.
        /// </summary>
        public bool AllowWorkerHostShell { get; set; } = false;
        /// <summary>klivemail op:send. Off means agents draft mail for Klives instead of sending it.</summary>
        public bool AllowOutboundEmail { get; set; } = true;
        /// <summary>Registering new external accounts. Off means agents reuse the registry or ask.</summary>
        public bool AllowAccountCreation { get; set; } = true;
        /// <summary>
        /// Stream model output so the Conversation panel can show who is generating and what. Turning
        /// this off returns every agent to the buffered request path — the indicator then only reports
        /// "thinking" and the executing tool, with no live text.
        /// </summary>
        public bool LiveActivityStreaming { get; set; } = Defaults.LiveActivityStreaming;
        public bool ContainersEnabled { get; set; } = Defaults.ContainersEnabled;
        public bool DesktopFirstWebsiteInteraction { get; set; } = Defaults.DesktopFirstWebsiteInteraction;
        /// <summary>Settings saved before Projects became Demiurge name the old default tag; it reads as today's.</summary>
        public string DesktopImage { get => desktopImage; set => desktopImage = Defaults.CurrentDesktopImage(value); }
        private string desktopImage = Defaults.DesktopImage;
        public int ComputerActionSettleMs { get; set; } = Defaults.ComputerActionSettleMs;
        public int ComputerTypingDelayMs { get; set; } = Defaults.ComputerTypingDelayMs;
        public int CouncilMaxPerDay { get; set; } = Defaults.CouncilMaxPerDay;
        public int CouncilMaxPerWake { get; set; } = Defaults.CouncilMaxPerWake;
        public double CouncilMaxCostUsd { get; set; } = Defaults.CouncilMaxCostUsd;
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

        /// <summary>Brings settings read from disk up to date. Runs on every load and save.</summary>
        public void Normalize()
        {
            // Migrate the original small-slice triplet as a unit. Those values were emitted into
            // every existing Steward settings file, so changing only the hardcoded defaults would
            // leave old Stewards stuck on the defective 40-call/24-turn/64k policy forever. A
            // Steward with any customised value is left untouched.
            if (WorkSliceToolCalls == 40 && WorkSliceModelTurns == 24 && WorkSliceTokenBudget == 64_000)
            {
                WorkSliceToolCalls = Defaults.WorkSliceToolCalls;
                WorkSliceModelTurns = Defaults.WorkSliceModelTurns;
                WorkSliceTokenBudget = Defaults.WorkSliceTokenBudget;
            }
            // Klives raised the limit from 180,000 to a million on 30 December 2026, for the Stewards he has too. Once:
            // whoever sets 180,000 after that keeps it.
            if (ContextLimitVersion < 1)
            {
                if (WorkSliceTokenBudget == 180_000) WorkSliceTokenBudget = Defaults.WorkSliceTokenBudget;
                ContextLimitVersion = 1;
            }
        }

        public bool TrySet(string key, string value) => TrySet(key, new JValue(value));

        public bool TrySet(string key, JToken value)
        {
            switch (key.Trim().ToLowerInvariant())
            {
                case "councilmaxperday": CouncilMaxPerDay = Math.Clamp(ParseInt(Text(value), Defaults.CouncilMaxPerDay), 0, 24); break;
                case "councilmaxperwake": CouncilMaxPerWake = Math.Clamp(ParseInt(Text(value), Defaults.CouncilMaxPerWake), 0, 5); break;
                case "councilmaxcostusd": CouncilMaxCostUsd = Math.Clamp(ParseDouble(Text(value), Defaults.CouncilMaxCostUsd), 0.01, 5); break;
                case "commandermaxoutputtokens": CommanderMaxOutputTokens = Math.Clamp(ParseInt(Text(value), Defaults.CommanderMaxOutputTokens), 512, 32768); break;
                case "subagentmaxoutputtokens": SubAgentMaxOutputTokens = Math.Clamp(ParseInt(Text(value), Defaults.SubAgentMaxOutputTokens), 512, 32768); break;
                case "utilitymaxoutputtokens": UtilityMaxOutputTokens = Math.Clamp(ParseInt(Text(value), Defaults.UtilityMaxOutputTokens), 256, 8192); break;
                case "workslicetoolcalls": case "maxtoolcallsperwake":
                    WorkSliceToolCalls = Math.Clamp(ParseInt(Text(value), Defaults.WorkSliceToolCalls), 0, 2_000); break;
                case "workslicemodelturns": case "maxmodelturnsperwake":
                    WorkSliceModelTurns = Math.Clamp(ParseInt(Text(value), Defaults.WorkSliceModelTurns), 0, 1_000); break;
                case "workslicetokenbudget":
                    WorkSliceTokenBudget = Math.Clamp(ParseInt(Text(value), Defaults.WorkSliceTokenBudget), 16_000, 2_000_000);
                    ContextLimitVersion = 1; // chosen, whatever the number is
                    break;
                case "maxconvergencetripsperslice": case "maxlooptripsperwake":
                    MaxConvergenceTripsPerSlice = Math.Clamp(ParseInt(Text(value), Defaults.MaxConvergenceTripsPerSlice), 1, 20); break;
                case "toolresultkeeprecent":
                    ToolResultKeepRecent = Math.Clamp(ParseInt(Text(value), Defaults.ToolResultKeepRecent), 2, 256); break;
                case "recenteventsbudget":
                    RecentEventsBudget = Math.Clamp(ParseInt(Text(value), Defaults.RecentEventsBudget), 2_000, 200_000); break;
                case "recenteventsconsidered":
                    RecentEventsConsidered = Math.Clamp(ParseInt(Text(value), Defaults.RecentEventsConsidered), 10, 500); break;
                case "maxconsecutivecontinuations": break;
                case "workerheartbeatenabled": WorkerHeartbeatEnabled = ParseBool(Text(value)); break;
                case "instantrepliesenabled": InstantRepliesEnabled = ParseBool(Text(value)); break;
                case "momentumenabled": MomentumEnabled = ParseBool(Text(value)); break;
                case "planapprovalrequired": PlanApprovalRequired = ParseBool(Text(value)); break;
                case "workerheartbeatminutes":
                    WorkerHeartbeatMinutes = Math.Clamp(ParseInt(Text(value), Defaults.WorkerHeartbeatMinutes), 5, 720); break;
                case "workerheartbeatmaxminutes":
                    WorkerHeartbeatMaxMinutes = Math.Clamp(ParseInt(Text(value), Defaults.WorkerHeartbeatMaxMinutes), 10, 1440); break;
                case "workermessagesperwake":
                    WorkerMessagesPerWake = Math.Clamp(ParseInt(Text(value), Defaults.WorkerMessagesPerWake), 1, 100); break;
                case "visionenabled": VisionEnabled = ParseBool(Text(value)); break;
                case "blockeddomains": BlockedDomains = StewardAutonomyPolicy.ParseDomains(value); break;
                case "askfirstdomains": AskFirstDomains = StewardAutonomyPolicy.ParseDomains(value); break;
                case "allowhostshell": AllowHostShell = ParseBool(Text(value)); break;
                case "hostcoderequiresapproval": HostCodeRequiresApproval = ParseBool(Text(value)); break;
                case "allowworkerhostshell": AllowWorkerHostShell = ParseBool(Text(value)); break;
                case "allowoutboundemail": AllowOutboundEmail = ParseBool(Text(value)); break;
                case "allowaccountcreation": AllowAccountCreation = ParseBool(Text(value)); break;
                case "liveactivitystreaming": LiveActivityStreaming = ParseBool(Text(value)); break;
                case "containersenabled": ContainersEnabled = ParseBool(Text(value)); break;
                case "desktopfirstwebsiteinteraction": DesktopFirstWebsiteInteraction = ParseBool(Text(value)); break;
                case "desktopimage": DesktopImage = Text(value); break;
                case "computeractionsettlems": ComputerActionSettleMs = Math.Clamp(ParseInt(Text(value), Defaults.ComputerActionSettleMs), 50, 5000); break;
                case "computertypingdelayms": ComputerTypingDelayMs = Math.Clamp(ParseInt(Text(value), Defaults.ComputerTypingDelayMs), 0, 500); break;
                default: return false;
            }
            return true;
        }

        private static string Text(JToken value) => value.Type == JTokenType.String ? value.Value<string>() ?? "" : value.ToString();
        private static bool ParseBool(string v) => v.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on";
        private static int ParseInt(string v, int fallback) => int.TryParse(v, out var parsed) ? parsed : fallback;
        private static double ParseDouble(string v, double fallback) =>
            double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

        public static class Defaults
        {
            public const int CouncilMaxPerDay = 6;
            public const int CouncilMaxPerWake = 2;
            public const double CouncilMaxCostUsd = 0.10;
            public const int CommanderMaxOutputTokens = 8192;
            public const int SubAgentMaxOutputTokens = 6144;
            public const int UtilityMaxOutputTokens = 1800;
            // Zero disables arbitrary call/turn rollover. The measured live context is the primary
            // boundary; convergence, budget and cancellation guards still stop unproductive work.
            public const int WorkSliceToolCalls = 0;
            public const int WorkSliceModelTurns = 0;
            // Klives' choice. A model with a smaller window is held to 80% of its own.
            public const int WorkSliceTokenBudget = 1_000_000;
            public const int MaxConvergenceTripsPerSlice = 5;
            // Matches KliveLLM's own long-standing AppendToolResult default. Lower values prune harder
            // but make the agent re-run tools to recover detail, which costs a whole extra round trip.
            public const int ToolResultKeepRecent = 16;
            public const int RecentEventsBudget = DemiurgeContextBudget.RecentEventsBudget;
            public const int RecentEventsConsidered = StewardCommanderPrompts.RecentEventsConsidered;
            // Awareness/anti-repetition machinery. All on by default; each is an independent revert if a
            // change misbehaves against a live Steward.
            public const bool AttemptLedgerEnabled = true;
            public const bool ChronologicalRecentEvents = true;
            public const bool StepLedgerEnabled = true;
            public const bool AutoPromoteRules = true;
            public const bool ApprovalDedupe = true;
            // Task-force liveness. Workers are otherwise push-only: one that reports and ends is never
            // woken again unless the Commander happens to message it, which is why sub-agents used to
            // die after a single wake. The heartbeat re-wakes agents whose assignment is still open,
            // and backs off geometrically for any that keep waking with nothing productive to do.
            public const bool WorkerHeartbeatEnabled = true;
            public const bool InstantRepliesEnabled = true;
            public const bool MomentumEnabled = true;
            public const bool PlanApprovalRequired = false;
            public const int WorkerHeartbeatMinutes = 20;
            public const int WorkerHeartbeatMaxMinutes = 240;
            /// <summary>Soft per-wake ceiling on a worker's outbound agent messages (advisory, never blocking).</summary>
            public const int WorkerMessagesPerWake = 6;
            public const bool ContainersEnabled = true;
            public const bool LiveActivityStreaming = true;
            public const bool DesktopFirstWebsiteInteraction = true;
            public const string DesktopImage = "omnipotent/demiurge-desktop:latest";
            /// <summary>The default desktop image's tag before Projects became Demiurge. The existing
            /// image is re-tagged rather than rebuilt (see ContainerOrchestrator.FindImageAsync).</summary>
            public const string LegacyDesktopImage = "omnipotent/projects-desktop:latest";

            /// <summary>The pre-rename tag of <paramref name="imageTag"/>, or null when it never had one.</summary>
            public static string? LegacyDesktopImageFor(string? imageTag) =>
                string.Equals(imageTag?.Trim(), DesktopImage, StringComparison.OrdinalIgnoreCase) ? LegacyDesktopImage : null;

            /// <summary>The tag to use for a stored image name: the old default reads as the current one.</summary>
            public static string CurrentDesktopImage(string? imageTag) =>
                string.Equals(imageTag?.Trim(), LegacyDesktopImage, StringComparison.OrdinalIgnoreCase) ? DesktopImage : imageTag ?? "";
            public const int ComputerActionSettleMs = 350;
            public const int ComputerTypingDelayMs = 18;
        }
    }
}
