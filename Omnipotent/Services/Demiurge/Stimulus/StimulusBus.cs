using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;

namespace Omnipotent.Services.Demiurge.Stimulus
{
    /// <summary>
    /// Ties the stimulus subsystem together: raw envelope from an adapter → triage against the
    /// hook's criterion → (if confirmed) durable enqueue → delivery to the destination agent,
    /// which for the Commander means a wake. Inter-agent and Klives messages ride the same bus,
    /// so the protocol is uniform (§5.2).
    /// </summary>
    public class StimulusBus
    {
        private readonly StimulusHookStore hooks;
        private readonly StimulusQueue queue;
        private readonly StimulusAgent triageAgent;
        private readonly StewardEventLogStore eventLog;
        private readonly StewardStore stewardStore;
        private readonly StimulusMissedStore missed;
        private readonly Action<string> log;

        /// <summary>Delivers a confirmed stimulus to its destination. Set by the service to wake the Commander.</summary>
        public Func<StimulusEnvelope, Task<string?>>? DeliverToAgent { get; set; }

        /// <summary>Why no Steward may make model calls right now (a fleet halt), or null. Set by the
        /// service from the budget ledger's fleet block. While it is set, triage cannot run.</summary>
        public Func<string?>? FleetAdmissionBlock { get; set; }

        public StimulusBus(
            StimulusHookStore hooks, StimulusQueue queue, StimulusAgent triageAgent,
            StewardEventLogStore eventLog, StewardStore stewardStore, Action<string> log, string? missedDirectory = null)
        {
            this.hooks = hooks;
            this.queue = queue;
            this.triageAgent = triageAgent;
            this.eventLog = eventLog;
            this.stewardStore = stewardStore;
            this.log = log ?? (_ => { });
            missed = new StimulusMissedStore(missedDirectory
                ?? Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeStimulusDirectory), "Missed"), this.log);

            queue.OnClaim = HandleDeliveryAsync;
        }

        /// <summary>
        /// Ingests a raw event produced by an adapter for a specific hook. Triages it; on confirm,
        /// durably enqueues it for the hook's destination agent.
        /// <paramref name="triageContext"/> is shown to triage only: it is never on the envelope, so it
        /// reaches neither the journal, the event log nor the agent.
        /// An event for a Steward that cannot run now is held for <see cref="DeliverMissedAsync"/>.
        /// </summary>
        public async Task IngestAsync(StimulusHookRecord hook, string payload, List<string>? artifactIDs = null,
            string? supersessionKey = null, TimeSpan? ttl = null, string? triageContext = null)
        {
            if (!hook.Enabled) return;
            var steward = stewardStore.GetSteward(hook.StewardID);
            if (steward == null) return;
            // A finished Steward doesn't consume stimuli — they simply don't wake it.
            if (steward.Status is StewardStatus.Completed or StewardStatus.Archived) return;
            // Triage needs a model turn, which is refused for a Steward that cannot run and during
            // a fleet halt. Failing open there confirmed every event unjudged, held it in the
            // queue for the whole pause, and woke the Commander once per event on resume.
            if (NotConsumingReason(hook.StewardID) is string notConsuming)
            {
                Hold(notConsuming);
                return;
            }

            var env = new StimulusEnvelope
            {
                StewardID = hook.StewardID,
                HookID = hook.HookID,
                SourceKind = hook.SourceKind,
                Durability = hook.Durability,
                SupersessionKey = supersessionKey ?? "",
                Payload = payload,
                ArtifactIDs = artifactIDs ?? new(),
                ExpiresAt = ttl.HasValue ? DateTime.UtcNow + ttl.Value : null,
            };

            var triage = await triageAgent.EvaluateAsync(env, EffectiveRecognitionCriterion(hook), triageContext);
            if (!triage.Confirmed)
            {
                log($"Stimulus rejected ({hook.SourceKind}/{hook.HookID}): {triage.Verdict}");
                return;
            }
            // Fail-open is for a model that failed, not one that was refused: a pause or halt that
            // began during the call is why it went unjudged.
            if (!triage.Evaluated && NotConsumingReason(hook.StewardID) is string refused)
            {
                Hold(refused);
                return;
            }
            await DeliverConfirmedAsync(hook, env, triage.Verdict);

            void Hold(string reason)
            {
                missed.Record(hook.StewardID, hook.HookID, payload, artifactIDs, reason,
                    goesStale: ttl.HasValue, withheld: !string.IsNullOrWhiteSpace(triageContext));
                log($"Stimulus held until the Steward runs again ({hook.SourceKind}/{hook.HookID}): {reason}.");
            }
        }

        private async Task DeliverConfirmedAsync(StimulusHookRecord hook, StimulusEnvelope env, string verdict)
        {
            env.Verdict = verdict;
            if (env.SourceKind != "inter-agent")
            {
                eventLog.Append(new StewardEvent
                {
                    StewardID = env.StewardID,
                    AgentID = hook.DestinationAgentID,
                    Type = StewardEventTypes.Stimulus,
                    Author = "stimulus",
                    Text = $"[{env.SourceKind}] {env.Verdict}\n{Truncate(env.Payload, 1000)}",
                    StimulusID = env.EnvelopeID,
                    ArtifactIDs = env.ArtifactIDs,
                });
            }
            await queue.EnqueueAsync(env, hook.DestinationAgentID);
        }

        /// <summary>
        /// Triages the events held for every Steward that runs again, one digest per hook, so a long pause
        /// ends in one judged wake rather than one per event. Held events leave the store only after
        /// their digest is queued or rejected; a halt that begins meanwhile keeps them held.
        /// </summary>
        public async Task DeliverMissedAsync()
        {
            foreach (string stewardID in missed.StewardIDs())
            {
                var steward = stewardStore.GetSteward(stewardID);
                if (steward == null) continue; // the index may be unreadable just now
                if (!missed.TryBeginDelivery(stewardID)) continue; // an earlier pass is still triaging
                try
                {
                    if (steward.Status is StewardStatus.Completed or StewardStatus.Archived) { missed.Delete(stewardID); continue; }
                    if (NotConsumingReason(stewardID) != null) continue;
                    foreach (var (hookID, held) in missed.Read(stewardID))
                        await DeliverMissedAsync(stewardID, hookID, held);
                }
                catch (Exception ex) { log($"Held stimuli of {stewardID} could not be delivered yet: {ex.Message}"); }
                finally { missed.EndDelivery(stewardID); }
            }
        }

        private async Task DeliverMissedAsync(string stewardID, string hookID, StimulusMissedStore.MissedHook held)
        {
            var hook = hooks.GetReadable(stewardID, hookID);
            if (hook is not { Enabled: true })
            {
                missed.Settle(stewardID, hookID, held);
                log($"{held.Count} held stimuli dropped: their hook {hookID} was {(hook == null ? "deleted" : "disabled")} meanwhile.");
                return;
            }
            var env = new StimulusEnvelope
            {
                StewardID = stewardID,
                HookID = hookID,
                SourceKind = hook.SourceKind,
                Durability = hook.Durability,
                Payload = hook.SourceKind.Equals("timer", StringComparison.OrdinalIgnoreCase) ? MissedTimes(held) : MissedDigest(hook, held),
                ArtifactIDs = held.Kept.SelectMany(e => e.ArtifactIDs).Distinct().ToList(),
            };
            string? withheld = held.ContentWithheld
                ? "(The content of these mails was not kept while the agent was stopped. CONFIRM if the criterion could apply to any of them.)" : null;
            var triage = await triageAgent.EvaluateAsync(env, EffectiveRecognitionCriterion(hook), withheld);
            if (!triage.Evaluated && NotConsumingReason(stewardID) != null) return; // stopped again; still held
            if (triage.Confirmed) await DeliverConfirmedAsync(hook, env, triage.Verdict);
            else
                eventLog.Append(new StewardEvent
                {
                    StewardID = stewardID,
                    Type = StewardEventTypes.Status,
                    Author = "system",
                    Text = $"{held.Count} event(s) on the {hook.SourceKind} hook {hookID} arrived while the Steward was stopped and did not match its criterion: {triage.Verdict}",
                });
            missed.Settle(stewardID, hookID, held);
        }

        /// <summary>A timer's firings differ only in their time, so they are one line and not a list.</summary>
        private static string MissedTimes(StimulusMissedStore.MissedHook held) =>
            (held.Count == 1 ? $"This timer went off at {held.LastAtUtc:yyyy-MM-dd HH:mm} UTC"
                : $"This timer went off {held.Count} times between {held.FirstAtUtc:yyyy-MM-dd HH:mm} and {held.LastAtUtc:yyyy-MM-dd HH:mm} UTC")
            + $" while the Steward was stopped ({held.Reason}). Do what it is for once, now, if that still makes sense at this time; the other times need not be made up for.";

        private static string MissedDigest(StimulusHookRecord hook, StimulusMissedStore.MissedHook held)
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"{held.Count} event(s) arrived on this {hook.SourceKind} hook between {held.FirstAtUtc:yyyy-MM-dd HH:mm} and {held.LastAtUtc:yyyy-MM-dd HH:mm} UTC, ")
              .Append($"while the Steward was stopped ({held.Reason}). They were held and come together now, so they may be out of date: check the source itself before acting. ")
              .Append("They count as a match if any one of them matches the criterion.");
            if (held.ContentWentStale)
                sb.Append(" Screen changes are only counted, because what they showed has passed: look at the screen as it is now.");
            for (int i = held.Kept.Count - 1; i >= 0; i--)
                sb.Append($"\n\n[{held.Kept[i].AtUtc:yyyy-MM-dd HH:mm} UTC]\n").Append(held.Kept[i].Payload);
            // First, because triage reads only the start of a long payload.
            return held.Count > held.Kept.Count || sb.Length > StimulusAgent.MaxPayloadLength
                ? "INCOMPLETE LIST: not every event is shown here. The others may match the criterion, so confirm if it could apply to them.\n" + sb
                : sb.ToString();
        }

        private string? NotConsumingReason(string stewardID)
        {
            var steward = stewardStore.GetSteward(stewardID);
            if (steward == null) return "the Steward no longer exists";
            if (steward.Status is not (StewardStatus.Active or StewardStatus.Planning))
                return $"the Steward is {steward.Status}";
            string? fleet;
            try { fleet = FleetAdmissionBlock?.Invoke(); }
            catch { fleet = null; }
            return string.IsNullOrWhiteSpace(fleet) ? null : fleet;
        }

        /// <summary>Called by the queue reader when a confirmed envelope reaches the front for its agent.</summary>
        private async Task<string?> HandleDeliveryAsync(StimulusEnvelope env)
        {
            return DeliverToAgent == null ? null : await DeliverToAgent(env);
        }

        /// <summary>Boot: replay durable undelivered envelopes so nothing is lost across a restart.</summary>
        public void Replay() => queue.ReplayUndelivered();

        private static string EffectiveRecognitionCriterion(StimulusHookRecord hook)
        {
            string criterion = (hook.RecognitionCriterion ?? "").Trim();
            if (!hook.SourceKind.Equals("discord", StringComparison.OrdinalIgnoreCase)) return criterion;

            try
            {
                var spec = JObject.Parse(string.IsNullOrWhiteSpace(hook.SourceSpecJson) ? "{}" : hook.SourceSpecJson);
                string? contains = spec["contains"]?.Value<string>();
                if (!string.IsNullOrWhiteSpace(contains))
                {
                    string semanticFilter = "The Discord message content must contain the literal text "
                        + JsonConvert.ToString(contains.Trim()) + ".";
                    criterion = criterion.Length == 0 ? semanticFilter : criterion + "\n" + semanticFilter;
                }
            }
            catch (JsonException) { }
            return criterion;
        }

        private static string Truncate(string s, int max) => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
    }
}
