using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Durable, Steward-scoped memory for Klives' rules and instructions. This is deliberately
    /// separate from the LLM-authored digest: a digest is a useful summary, while a rule is an
    /// authoritative instruction that must survive compaction, model failures and restarts.
    ///
    /// Layout: Demiurge/Memory/&lt;stewardID&gt;.directives.json
    /// </summary>
    public sealed class StewardDirectiveStore
    {
        private const int OmissionNoticeReserveTokens = 64;

        /// <summary>
        /// How many recently-answered steers stay in the seed as still-in-force constraints. Bounded because
        /// casual chat should not accumulate into policy — but non-zero because an answered steer is not a
        /// discharged one, and dropping them is how a "don't do X yet" got re-proposed a wake later.
        /// </summary>
        public const int MaxAnsweredSteersInPrompt = 6;

        /// <summary>Token slice the answered-steer band may occupy, so it can never crowd out an explicit rule.</summary>
        private const int AnsweredSteerPromptTokens = 700;

        public const int MaxDirectivesPerSteward = 256;
        public const int MaxRuleLength = 1_000;
        public const int MaxTaskLength = 4_000;
        public const int MaxExpectedArtifacts = 16;

        private readonly string root;
        private readonly Action<string> log;
        private readonly ConcurrentDictionary<string, object> locks = new(StringComparer.Ordinal);
        // The parsed document per Steward, keyed to the file stamp it was read at. Every agent tool
        // call reads this store, and re-parsing the file each time held the lock directive writes need.
        // Only touched under the Steward's lock; a save refreshes it and a failed save drops it.
        private readonly ConcurrentDictionary<string, (DateTime WriteUtc, long Length, List<StewardDirective> Items)> loaded =
            new(StringComparer.Ordinal);

        public StewardDirectiveStore(Action<string> log, string? rootOverride = null)
        {
            this.log = log ?? (_ => { });
            root = string.IsNullOrWhiteSpace(rootOverride)
                ? OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeMemoryDirectory)
                : Path.GetFullPath(rootOverride);
            Directory.CreateDirectory(root);
        }

        /// <summary>What an agent is told in place of its directives when they cannot be read.</summary>
        internal const string UnreadableNotice = "[Klives' rules and instructions could not be read just now. They still apply: " +
            "read them with steward_directive op:list before doing anything they may cover.]";

        /// <summary>Set by the service: what a damaged document with no backup is rebuilt from, and where
        /// that is reported. Without it such a document is refused.</summary>
        public StewardEventLogStore? EventLog { get; set; }

        private static string CacheKey(string stewardID) => "demiurge:memory:" + stewardID;
        private object LockFor(string stewardID) => locks.GetOrAdd(stewardID, _ => new object());
        public string GetPath(string stewardID) => Path.Combine(root, stewardID + ".directives.json");

        public List<StewardDirective> List(string stewardID, bool includeResolved = true)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            lock (LockFor(stewardID))
            {
                var all = LoadLocked(stewardID);
                return (includeResolved ? all : all.Where(x => x.IsOpen || x.Kind == StewardDirectiveKind.Rule && x.Status != StewardDirectiveStatus.Revoked))
                    .OrderByDescending(x => x.Priority).ThenBy(x => x.CreatedAt).Select(Clone).ToList();
            }
        }

        public StewardDirective? Get(string stewardID, string directiveID)
        {
            if (string.IsNullOrWhiteSpace(directiveID)) return null;
            CacheDeps.NoteRead(CacheKey(stewardID));
            lock (LockFor(stewardID))
            {
                var item = LoadLocked(stewardID).FirstOrDefault(x =>
                    string.Equals(x.DirectiveID, directiveID, StringComparison.Ordinal));
                return item == null ? null : Clone(item);
            }
        }

        public StewardDirective Create(string stewardID, string text, StewardDirectiveKind kind,
            StewardDirectiveScope scope = StewardDirectiveScope.Commander, IEnumerable<string>? targetAgentIDs = null,
            IEnumerable<string>? expectedArtifactPaths = null, int priority = 100, string? key = null,
            string? batchID = null)
        {
            text = NormalizeText(text, kind);
            key = NormalizeKey(key);
            batchID = NormalizeBatchID(batchID);
            var targets = NormalizeTargets(targetAgentIDs);
            if (scope == StewardDirectiveScope.SpecificAgents && targets.Count == 0)
                throw new InvalidOperationException("SpecificAgents scope requires at least one target agent ID.");

            lock (LockFor(stewardID))
            {
                try { return CreateLocked(stewardID, text, kind, scope, targets, expectedArtifactPaths, priority, key, batchID); }
                catch
                {
                    // The cached document may hold edits this create made before it refused.
                    loaded.TryRemove(stewardID, out _);
                    throw;
                }
            }
        }

        private StewardDirective CreateLocked(string stewardID, string text, StewardDirectiveKind kind,
            StewardDirectiveScope scope, List<string> targets, IEnumerable<string>? expectedArtifactPaths, int priority,
            string? key, string? batchID)
        {
            {
                var all = LoadLocked(stewardID);
                if (kind == StewardDirectiveKind.Rule && key != null)
                {
                    var existing = all.FirstOrDefault(x => x.Kind == StewardDirectiveKind.Rule &&
                        string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase) &&
                        x.Status != StewardDirectiveStatus.Revoked);
                    if (existing != null)
                    {
                        EnsureRulePromptCapacity(all.Where(x => !ReferenceEquals(x, existing)).Append(new StewardDirective
                        {
                            Kind = StewardDirectiveKind.Rule,
                            Status = StewardDirectiveStatus.Active,
                            Text = text,
                            ExpectedArtifactPaths = NormalizeArtifacts(expectedArtifactPaths),
                        }));
                        existing.Text = text;
                        existing.Scope = scope;
                        existing.TargetAgentIDs = targets;
                        existing.Priority = Math.Clamp(priority, -1_000, 1_000);
                        existing.ExpectedArtifactPaths = NormalizeArtifacts(expectedArtifactPaths);
                        if (batchID != null) existing.BatchID = batchID;
                        existing.Status = StewardDirectiveStatus.Active;
                        Touch(existing);
                        SaveLocked(stewardID, all);
                        return Clone(existing);
                    }
                }
                if (all.Count >= MaxDirectivesPerSteward)
                {
                    // Finished directives are history, not memory: they used to count toward the cap
                    // until no new instruction could be saved. Move the oldest of them to the archive.
                    var archivable = Archivable(all);
                    if (all.Count - archivable.Count >= MaxDirectivesPerSteward)
                        throw new InvalidOperationException($"Steward memory cap reached ({MaxDirectivesPerSteward}). Revoke or complete old directives first.");
                    var archived = archivable
                        .Take(all.Count - MaxDirectivesPerSteward + 1 + ArchiveBatch).ToList();
                    ArchiveLocked(stewardID, archived);
                    var gone = archived.Select(x => x.DirectiveID).ToHashSet(StringComparer.Ordinal);
                    all.RemoveAll(x => gone.Contains(x.DirectiveID));
                }

                var item = new StewardDirective
                {
                    DirectiveID = Guid.NewGuid().ToString("N"),
                    StewardID = stewardID,
                    BatchID = batchID,
                    Key = key,
                    Kind = kind,
                    Scope = scope,
                    TargetAgentIDs = targets,
                    Text = text,
                    Priority = Math.Clamp(priority, -1_000, 1_000),
                    Status = StewardDirectiveStatus.Active,
                    ExpectedArtifactPaths = NormalizeArtifacts(expectedArtifactPaths),
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow,
                    Revision = 1,
                };
                if (kind == StewardDirectiveKind.Rule)
                    EnsureRulePromptCapacity(all.Append(item));
                all.Add(item);
                SaveLocked(stewardID, all);
                return Clone(item);
            }
        }

        public StewardDirective? SetSourceEvent(string stewardID, string directiveID, string eventID, long eventSequence)
            => Mutate(stewardID, directiveID, item => ApplySourceEvent(item, eventID, eventSequence));

        private static bool ApplySourceEvent(StewardDirective item, string eventID, long eventSequence)
        {
            item.SourceEventID = string.IsNullOrWhiteSpace(eventID) ? item.SourceEventID : eventID;
            item.SourceEventSequence = eventSequence > 0 ? eventSequence : item.SourceEventSequence;
            return true;
        }

        /// <param name="source">The event that logged the message, when it is not recorded yet: one save for both.</param>
        public StewardDirective? MarkDelivered(string stewardID, string directiveID, string agentID, string? wakeID,
            StewardEvent? source = null)
            => Mutate(stewardID, directiveID, item =>
            {
                bool sourced = source != null && ApplySourceEvent(item, source.EventID, source.Sequence);
                return ApplyDelivery(item, agentID, wakeID, DateTime.UtcNow) || sourced;
            });

        private static bool ApplyDelivery(StewardDirective item, string agentID, string? wakeID, DateTime deliveredAt)
        {
            if (!item.IsOpen) return false;
            bool changed = item.Status == StewardDirectiveStatus.Active ||
                !string.Equals(item.DeliveredWakeID, wakeID, StringComparison.Ordinal) ||
                !string.Equals(item.DeliveredToAgentID, agentID, StringComparison.Ordinal);
            if (!changed) return false;
            // An acknowledged task is still open work, but recovery must not erase who
            // accepted it by moving it backwards to Delivered.
            if (item.Kind != StewardDirectiveKind.Rule && item.Status == StewardDirectiveStatus.Active)
                item.Status = StewardDirectiveStatus.Delivered;
            item.DeliveredAt = deliveredAt;
            item.DeliveredToAgentID = agentID;
            item.DeliveredWakeID = wakeID;
            var delivery = item.Deliveries.FirstOrDefault(x => string.Equals(x.AgentID, agentID, StringComparison.OrdinalIgnoreCase));
            if (delivery == null)
                item.Deliveries.Add(new StewardDirectiveDelivery { AgentID = agentID, WakeID = wakeID, DeliveredAt = deliveredAt });
            else
            {
                delivery.WakeID = wakeID;
                delivery.DeliveredAt = deliveredAt;
            }
            return true;
        }

        /// <summary>
        /// Re-points an agent-scoped directive at the Commander because its only recipient was retired.
        ///
        /// Reassignment, not re-issue: the directive ID, deliverables, acknowledgement history and
        /// completion requirements are exactly the ones Klives created, so his instruction survives
        /// the loss of the agent that happened to be carrying it. Delivery is reset to Active so the
        /// Commander actually receives it — a directive still marked Delivered/Acknowledged by an agent
        /// that no longer exists would be filtered out of every future seed and quietly die.
        /// Returns null when there is no such directive, and leaves resolved directives untouched.
        /// </summary>
        public StewardDirective? ReassignToCommander(string stewardID, string directiveID)
            => Mutate(stewardID, directiveID, ApplyReassignment);

        private static bool ApplyReassignment(StewardDirective item)
        {
            if (!item.IsOpen || item.Scope != StewardDirectiveScope.SpecificAgents) return false;
            item.Scope = StewardDirectiveScope.Commander;
            item.TargetAgentIDs = new List<string>();
            item.Status = StewardDirectiveStatus.Active;
            item.DeliveredAt = null;
            item.DeliveredToAgentID = null;
            item.DeliveredWakeID = null;
            item.Deliveries = new List<StewardDirectiveDelivery>();
            item.AcknowledgedAt = null;
            item.AcknowledgedBy = null;
            item.Acknowledgement = null;
            item.RetryCount = 0;
            item.LastRetryAt = null;
            return true;
        }

        /// <summary>Open directives addressed to exactly this agent (not Steward-wide rules, which
        /// every future agent inherits anyway and must not be narrowed to the Commander).</summary>
        public List<StewardDirective> ListAgentScoped(string stewardID, string agentID)
        {
            if (string.IsNullOrWhiteSpace(agentID)) return new();
            return List(stewardID, includeResolved: false)
                .Where(x => x.IsOpen
                    && x.Scope == StewardDirectiveScope.SpecificAgents
                    && x.TargetAgentIDs.Any(t => string.Equals(t, agentID.Trim(), StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }

        public StewardDirective? Acknowledge(string stewardID, string directiveID, string agentID, string? note = null)
            => Mutate(stewardID, directiveID, item =>
            {
                if (!item.IsOpen || item.Kind == StewardDirectiveKind.Rule) return false;
                if (item.Status == StewardDirectiveStatus.Acknowledged)
                    return string.Equals(item.AcknowledgedBy, agentID, StringComparison.OrdinalIgnoreCase);
                if (item.Status is not (StewardDirectiveStatus.Active or StewardDirectiveStatus.Delivered)) return false;
                item.Status = StewardDirectiveStatus.Acknowledged;
                item.AcknowledgedAt = DateTime.UtcNow;
                item.AcknowledgedBy = agentID;
                item.Acknowledgement = Trim(note, 1_000);
                return true;
            });

        /// <summary>Records a direct Commander reply. Steering messages become acknowledged;
        /// tasks remain open until an explicit completion is backed by their required artifacts.</summary>
        public StewardDirective? MarkResponded(string stewardID, string directiveID, string agentID,
            string response, long replyEventSequence)
            => Mutate(stewardID, directiveID, item =>
            {
                if (!item.IsOpen || item.Kind == StewardDirectiveKind.Rule) return false;
                bool changed = item.ReplyEventSequence != replyEventSequence;
                item.ReplyEventSequence = replyEventSequence;
                item.AcknowledgedAt ??= DateTime.UtcNow;
                item.AcknowledgedBy ??= agentID;
                item.Acknowledgement = Trim(response, 1_000);
                if (item.Kind == StewardDirectiveKind.Steering) item.Status = StewardDirectiveStatus.Acknowledged;
                else if (item.Status == StewardDirectiveStatus.Active || item.Status == StewardDirectiveStatus.Delivered)
                    item.Status = StewardDirectiveStatus.Acknowledged;
                return changed;
            });

        public StewardDirective? Complete(string stewardID, string directiveID, string agentID, string summary,
            IEnumerable<string>? artifactPaths = null)
            => Mutate(stewardID, directiveID, item =>
            {
                if (!item.IsOpen || item.Kind == StewardDirectiveKind.Rule) return false;
                if (item.Status != StewardDirectiveStatus.Acknowledged ||
                    !string.Equals(item.AcknowledgedBy, agentID, StringComparison.OrdinalIgnoreCase)) return false;
                item.Status = StewardDirectiveStatus.Completed;
                item.CompletedAt = DateTime.UtcNow;
                item.CompletedBy = agentID;
                item.CompletionSummary = NormalizeCompletion(summary);
                item.CompletionArtifactPaths = NormalizeArtifacts(artifactPaths);
                return true;
            });

        public StewardDirective? Revoke(string stewardID, string directiveID, string? reason = null)
            => Mutate(stewardID, directiveID, item =>
            {
                if (item.Status == StewardDirectiveStatus.Revoked) return false;
                item.Status = StewardDirectiveStatus.Revoked;
                item.CompletionSummary = NormalizeCompletion(reason);
                return true;
            });

        public StewardDirective? Fail(string stewardID, string directiveID, string summary)
            => Mutate(stewardID, directiveID, item =>
            {
                if (!item.IsOpen || item.Kind == StewardDirectiveKind.Rule) return false;
                item.Status = StewardDirectiveStatus.Failed;
                item.CompletionSummary = NormalizeCompletion(summary);
                return true;
            });

        /// <summary>
        /// Mark a directive as replaced by a later one, so only the winner is seeded. Used when Klives sends
        /// an instruction with the same <see cref="StewardDirective.Key"/> as an existing one.
        /// </summary>
        public StewardDirective? Supersede(string stewardID, string directiveID, string bySupersedingID,
            DateTime? nowUtc = null) =>
            Mutate(stewardID, directiveID, item =>
            {
                if (item.SupersededBy != null) return false;
                if (string.Equals(item.DirectiveID, bySupersedingID, StringComparison.Ordinal)) return false;
                item.SupersededBy = bySupersedingID;
                item.SupersededAt = nowUtc ?? DateTime.UtcNow;
                return true;
            });

        /// <summary>
        /// Always-injected, scope-filtered block for an agent's wake seed. This method owns the
        /// whole directives budget so callers never truncate through the middle of a rule/task.
        /// The currently-triggered directive is preferentially selected; every other queued task
        /// remains durable and discoverable with list_steward_directives.
        /// </summary>
        public string DescribeForPrompt(string stewardID, string agentID, string? preferredDirectiveID = null)
        {
            var open = List(stewardID, includeResolved: false)
                .Where(x => AppliesTo(x, agentID))
                .Where(x => x.SupersededBy == null)
                .ToList();

            // Acknowledged steers are dropped from the seed on the theory that an answered chat message is
            // history — which is right for a QUESTION ("what failed?"): the reply discharges it. It is wrong
            // for a CONSTRAINT. "Keep digging, don't complete yet" was acknowledged in prose and then absent
            // from every later seed, so the next wake re-proposed completion. An answer is not compliance.
            //
            // So the band keeps only the constraint-shaped ones. Most such messages are stored as Rules at
            // creation time anyway; this catches the ones that reached the store as ordinary steering, and
            // covers Stewards with rule auto-promotion turned off.
            //
            // Ordered by acknowledgement time, then by position in the store as a tiebreak: several steers
            // answered inside the same millisecond must not select an arbitrary subset differently on each
            // wake, or the seed would appear to change its mind about which of Klives' words still apply.
            var answeredSteers = open
                .Select((item, index) => (item, index))
                .Where(x => x.item.Kind == StewardDirectiveKind.Steering
                    && x.item.Status == StewardDirectiveStatus.Acknowledged
                    && StewardDirectiveClassifier.ClassifyStandingConstraint(x.item.Text) == StewardDirectiveKind.Rule)
                .OrderByDescending(x => x.item.AcknowledgedAt ?? x.item.UpdatedAt)
                .ThenByDescending(x => x.index)
                .Take(MaxAnsweredSteersInPrompt)
                .Select(x => x.item)
                .ToList();
            var visible = open
                .Where(x => x.Kind != StewardDirectiveKind.Steering || x.Status != StewardDirectiveStatus.Acknowledged)
                .ToList();
            if (visible.Count == 0 && answeredSteers.Count == 0) return "";

            var rules = visible.Where(x => x.Kind == StewardDirectiveKind.Rule)
                .OrderByDescending(x => x.Priority).ThenBy(x => x.CreatedAt).ToList();
            var work = visible.Where(x => x.Kind != StewardDirectiveKind.Rule)
                .OrderByDescending(x => string.Equals(x.DirectiveID, preferredDirectiveID, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(x => x.Priority).ThenByDescending(x => x.CreatedAt).ToList();

            var renderedRules = new List<string>();
            foreach (var rule in rules)
                renderedRules.Add(RenderForPrompt(rule));

            // Answered steers sit with the rules — ahead of the work queue, because they constrain how the
            // work is done — but inside their own token slice, so a chatty day cannot crowd out an explicit
            // rule. Rules keep the guaranteed capacity EnsureRulePromptCapacity protects.
            int steerBudget = Math.Max(0, Math.Min(AnsweredSteerPromptTokens,
                DemiurgeContextBudget.DirectivesBudget - OmissionNoticeReserveTokens
                    - DemiurgeContextBudget.EstimateTokens(string.Join("\n", renderedRules))));
            int steerUsed = 0;
            foreach (var steer in answeredSteers)
            {
                string text = RenderForPrompt(steer);
                int cost = DemiurgeContextBudget.EstimateTokens(text);
                if (steerUsed + cost > steerBudget) break;
                renderedRules.Add(text);
                steerUsed += cost;
            }

            var selectedWork = new List<string>();
            int omitted = 0;
            foreach (var item in work)
            {
                string text = RenderForPrompt(item);
                string candidate = string.Join("\n", renderedRules.Concat(selectedWork).Append(text));
                if (DemiurgeContextBudget.EstimateTokens(candidate) >
                    DemiurgeContextBudget.DirectivesBudget - OmissionNoticeReserveTokens)
                {
                    omitted++;
                    continue;
                }
                selectedWork.Add(text);
            }

            var rendered = renderedRules.Concat(selectedWork).ToList();
            if (omitted > 0)
            {
                string Notice() => $"[{omitted} additional durable task(s) are queued but not expanded in this seed. " +
                    "Use steward_directive op:list before declaring the directive queue empty.]";
                string note = Notice();
                while (selectedWork.Count > 0 && DemiurgeContextBudget.EstimateTokens(
                    string.Join("\n", renderedRules.Concat(selectedWork).Append(note))) > DemiurgeContextBudget.DirectivesBudget)
                {
                    selectedWork.RemoveAt(selectedWork.Count - 1);
                    omitted++;
                    note = Notice();
                }
                rendered = renderedRules.Concat(selectedWork).Append(note).ToList();
            }
            return string.Join("\n", rendered);
        }

        private static string RenderForPrompt(StewardDirective item)
        {
            bool answeredSteer = item.Kind == StewardDirectiveKind.Steering
                && item.Status == StewardDirectiveStatus.Acknowledged;
            string label = item.Kind switch
            {
                StewardDirectiveKind.Rule => "RULE — NON-NEGOTIABLE",
                StewardDirectiveKind.Task => "OPEN TASK",
                _ => answeredSteer ? "ANSWERED STEER — STILL IN FORCE unless Klives supersedes it" : "UNANSWERED STEERING",
            };
            var sb = new StringBuilder();
            sb.Append($"[{label} id={item.DirectiveID}; status={item.Status}; set {Data_Handling.TemporalFormat.StampMinute(item.CreatedAt)}] ");
            sb.AppendLine(item.Text);
            if (item.ExpectedArtifactPaths.Count > 0)
                sb.AppendLine($"  Required deliverables: {string.Join(", ", item.ExpectedArtifactPaths)}. Do not mark complete until they exist in /project and are verified.");
            if (answeredSteer)
                sb.AppendLine("  You have already replied to this. Replying did not discharge it — keep obeying it until Klives says otherwise, and do not re-raise the question it answered.");
            else if (item.Kind != StewardDirectiveKind.Rule)
                sb.AppendLine($"  Use steward_directive op:acknowledge then op:complete for id={item.DirectiveID}; a status sentence alone does not complete this instruction.");
            return sb.ToString().TrimEnd();
        }

        public static bool AppliesTo(StewardDirective item, string agentID)
        {
            if (!item.IsOpen && !(item.Kind == StewardDirectiveKind.Rule && item.Status != StewardDirectiveStatus.Revoked)) return false;
            return ScopeAppliesTo(item, agentID);
        }

        /// <summary>Scope-only variant for authorization checks, including resolved directives.</summary>
        public static bool ScopeAppliesTo(StewardDirective item, string agentID)
        {
            return item.Scope switch
            {
                StewardDirectiveScope.AllAgents => true,
                StewardDirectiveScope.Commander => string.Equals(agentID, "commander", StringComparison.OrdinalIgnoreCase),
                StewardDirectiveScope.SpecificAgents => item.TargetAgentIDs.Any(x => string.Equals(x, agentID, StringComparison.OrdinalIgnoreCase)),
                _ => false,
            };
        }

        /// <summary>Correlates a wake trigger with a durable directive without trusting free-form prose.</summary>
        public static string? TryExtractDirectiveID(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var match = Regex.Match(text, @"\[directive:([a-f0-9]{16,64})\]", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : null;
        }

        private StewardDirective? Mutate(string stewardID, string directiveID, Func<StewardDirective, bool> mutation)
        {
            if (string.IsNullOrWhiteSpace(directiveID)) return null;
            lock (LockFor(stewardID))
            {
                var all = LoadLocked(stewardID);
                var item = all.FirstOrDefault(x => string.Equals(x.DirectiveID, directiveID, StringComparison.Ordinal));
                if (item == null) return null;
                bool changed;
                try { changed = mutation(item); }
                catch { loaded.TryRemove(stewardID, out _); throw; }
                if (!changed)
                {
                    // A mutation may touch fields before deciding there is nothing to save; those
                    // edits were never meant to outlive this call.
                    loaded.TryRemove(stewardID, out _);
                    return Clone(item);
                }
                Touch(item);
                SaveLocked(stewardID, all);
                return Clone(item);
            }
        }

        /// <summary>Still in force: open work, or a standing rule that has not been revoked.</summary>
        private static bool IsLive(StewardDirective x) =>
            x.IsOpen || x.Kind == StewardDirectiveKind.Rule && x.Status != StewardDirectiveStatus.Revoked;

        /// <summary>
        /// What may leave the live document, in the order it should go: finished directives, then
        /// superseded ones, then answered chat (nothing ever completes a chat message, so without this
        /// a few hundred answered ones filled the cap for good). Oldest first within each. Everything
        /// <see cref="DescribeForPrompt"/> still shows stays: open work, unanswered steering, rules in
        /// force and each audience's newest answered constraints.
        /// </summary>
        private static List<StewardDirective> Archivable(List<StewardDirective> all)
        {
            static bool Answered(StewardDirective x) => x.Kind == StewardDirectiveKind.Steering
                && x.Status == StewardDirectiveStatus.Acknowledged;

            var stillShown = all
                .Where(x => Answered(x) && x.SupersededBy == null
                    && StewardDirectiveClassifier.ClassifyStandingConstraint(x.Text) == StewardDirectiveKind.Rule)
                .GroupBy(x => x.Scope + "|" + string.Join(",", x.TargetAgentIDs.OrderBy(t => t, StringComparer.OrdinalIgnoreCase)),
                    StringComparer.OrdinalIgnoreCase)
                .SelectMany(g => g.OrderByDescending(x => x.AcknowledgedAt ?? x.UpdatedAt).ThenByDescending(x => x.CreatedAt)
                    .Take(MaxAnsweredSteersInPrompt))
                .ToHashSet();

            int Tier(StewardDirective x) => !IsLive(x) ? 0 : x.SupersededBy != null ? 1
                : Answered(x) && !stillShown.Contains(x) ? 2 : -1;
            return all.Select(x => (Item: x, Tier: Tier(x))).Where(x => x.Tier >= 0)
                .OrderBy(x => x.Tier).ThenBy(x => x.Item.UpdatedAt).Select(x => x.Item).ToList();
        }

        /// <summary>Extra directives archived at once, so the cap is not hit again on the next create.</summary>
        private const int ArchiveBatch = 31;

        public string GetArchivePath(string stewardID) => Path.Combine(root, stewardID + ".directives.archive.jsonl");

        /// <summary>Appends directives to the Steward's archive before they leave the live document.
        /// Written first: a crash between the two leaves a duplicate in the archive, never a loss.</summary>
        private void ArchiveLocked(string stewardID, IReadOnlyList<StewardDirective> items)
        {
            if (items.Count == 0) return;
            var sb = new StringBuilder();
            foreach (var item in items) sb.AppendLine(JsonConvert.SerializeObject(item, Formatting.None));
            File.AppendAllText(GetArchivePath(stewardID), sb.ToString());
            log($"StewardDirectiveStore: archived {items.Count} finished, superseded or answered directive(s) for {stewardID} to keep room under the {MaxDirectivesPerSteward} cap.");
        }

        /// <summary>A damaged document is restored from its backup, else rebuilt from the event log. One that
        /// cannot be read just now throws and is tried again at the next call: an empty list here would hide
        /// every rule, and the next save would erase them.</summary>
        private List<StewardDirective> LoadLocked(string stewardID)
        {
            string path = GetPath(stewardID);
            var info = new FileInfo(path);
            if (!StewardDurableFile.Exists(path))
            {
                loaded.TryRemove(stewardID, out _);
                return new();
            }
            if (info.Exists && loaded.TryGetValue(stewardID, out var cached)
                && cached.WriteUtc == info.LastWriteTimeUtc && cached.Length == info.Length)
                return cached.Items;
            try
            {
                var all = StewardDurableFile.LoadOrRecover<List<StewardDirective>>(path, "StewardDirectiveStore", log, out string? recovered,
                    startOver: EventLog is { } history ? () => RebuildFromEventLog(history, stewardID) : null);
                if (recovered != null)
                {
                    CacheDeps.Bump(CacheKey(stewardID));
                    StewardDurableFile.ReportRecovery(EventLog, stewardID, "The file of Klives' rules and instructions to this Steward, " + recovered, log);
                }
                foreach (var item in all) Normalize(item, stewardID);
                info.Refresh();
                loaded[stewardID] = (info.LastWriteTimeUtc, info.Length, all);
                return all;
            }
            catch (Exception ex)
            {
                StewardDurableFile.LogRefusal(path, "StewardDirectiveStore", ex, log);
                throw new InvalidOperationException($"Klives' rules and instructions to this Steward could not be read just now ({ex.Message}); no directive was changed. Try again shortly.", ex);
            }
        }

        /// <summary>Every message from Klives with what became of it since, from the events each step writes.
        /// Priority, batch and the acknowledgement note are not in the log.</summary>
        private static (List<StewardDirective> Document, string Note) RebuildFromEventLog(StewardEventLogStore history, string stewardID)
        {
            var all = new List<StewardDirective>();
            var byID = new Dictionary<string, StewardDirective>(StringComparer.Ordinal);
            foreach (var evt in history.EnumerateRange(stewardID, null, null))
            {
                if (evt.Type is not (StewardEventTypes.KlivesMessage or StewardEventTypes.DirectiveCreated
                    or StewardEventTypes.DirectiveDelivered or StewardEventTypes.DirectiveAcknowledged
                    or StewardEventTypes.DirectiveCompleted or StewardEventTypes.DirectiveRevoked or StewardEventTypes.AgentHandover)) continue;
                JObject? payload = null;
                try { payload = JObject.Parse(evt.PayloadJson ?? "{}"); } catch (JsonException) { }

                if (evt.Type == StewardEventTypes.AgentHandover)
                {
                    // Retiring an agent moved its open instructions to the Commander.
                    foreach (string? moved in (payload?["directives"] as JArray)?.Values<string>() ?? [])
                        if (moved != null && byID.TryGetValue(moved, out var orphan)) ApplyReassignment(orphan);
                    continue;
                }

                string? id = payload?["directiveID"]?.ToString();
                if (string.IsNullOrWhiteSpace(id)) id = evt.StimulusID;
                if (string.IsNullOrWhiteSpace(id)) id = Regex.Match(evt.Text ?? "", "^Directive ([A-Za-z0-9]+) ").Groups[1].Value;
                if (evt.Type == StewardEventTypes.KlivesMessage)
                {
                    if (payload?["directiveKind"] == null || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(evt.Text)) continue;
                    // The same ID again is a rule Klives replaced in place under its key.
                    if (!byID.TryGetValue(id, out var item))
                        all.Add(item = byID[id] = new StewardDirective { DirectiveID = id, StewardID = stewardID, CreatedAt = evt.Timestamp });
                    item.Kind = Enum.TryParse(payload["directiveKind"]!.ToString(), out StewardDirectiveKind kind) ? kind : StewardDirectiveKind.Steering;
                    item.Scope = Enum.TryParse(payload["directiveScope"]?.ToString(), out StewardDirectiveScope scope) ? scope : StewardDirectiveScope.Commander;
                    item.TargetAgentIDs = item.Scope == StewardDirectiveScope.SpecificAgents ? NormalizeTargets([evt.AgentID!]) : new();
                    item.Text = NormalizeText(evt.Text, item.Kind);
                    item.ExpectedArtifactPaths = NormalizeArtifacts((payload["expectedArtifactPaths"] as JArray)?.Values<string>()!);
                    item.Status = StewardDirectiveStatus.Active;
                    item.SourceEventID = evt.EventID;
                    item.SourceEventSequence = evt.Sequence;
                    item.UpdatedAt = evt.Timestamp;
                    item.Revision++;
                    continue;
                }
                if (string.IsNullOrWhiteSpace(id) || !byID.TryGetValue(id, out var directive)) continue;
                switch (evt.Type)
                {
                    case StewardEventTypes.DirectiveCreated:
                        directive.Key = NormalizeKey(payload?["Key"]?.ToString());
                        if (directive.Key == null) continue;
                        // A new instruction under the same key replaced the earlier ones.
                        foreach (var old in all.Where(x => x != directive && IsLive(x) && x.SupersededBy == null
                            && string.Equals(x.Key, directive.Key, StringComparison.OrdinalIgnoreCase)))
                            (old.SupersededBy, old.SupersededAt) = (directive.DirectiveID, evt.Timestamp);
                        continue;
                    case StewardEventTypes.DirectiveDelivered:
                        if (string.IsNullOrWhiteSpace(evt.AgentID) || !ApplyDelivery(directive, evt.AgentID, evt.WakeID, evt.Timestamp)) continue;
                        break;
                    case StewardEventTypes.DirectiveAcknowledged:
                        directive.Status = StewardDirectiveStatus.Acknowledged;
                        (directive.AcknowledgedAt, directive.AcknowledgedBy) = (evt.Timestamp, evt.AgentID);
                        break;
                    case StewardEventTypes.DirectiveCompleted:
                        directive.Status = StewardDirectiveStatus.Completed;
                        (directive.CompletedAt, directive.CompletedBy) = (evt.Timestamp, evt.AgentID);
                        directive.CompletionSummary = NormalizeCompletion(evt.Text);
                        directive.CompletionArtifactPaths = NormalizeArtifacts((payload?["artifactPaths"] as JArray)?.Values<string>()!);
                        break;
                    case StewardEventTypes.DirectiveRevoked:
                        directive.Status = StewardDirectiveStatus.Revoked;
                        break;
                }
                directive.UpdatedAt = evt.Timestamp;
                directive.Revision++;
            }

            // The log holds every message ever sent; the document only what fits its cap.
            if (all.Count > MaxDirectivesPerSteward)
            {
                var gone = Archivable(all).Take(all.Count - MaxDirectivesPerSteward).ToHashSet();
                all.RemoveAll(gone.Contains);
            }
            int rules = all.Count(x => x.Kind == StewardDirectiveKind.Rule && IsLive(x) && x.SupersededBy == null);
            int open = all.Count(x => x.Kind != StewardDirectiveKind.Rule && x.IsOpen && x.SupersededBy == null);
            return (all, all.Count == 0
                ? "it was started again empty, because the event log holds no message from Klives"
                : $"{rules} standing rule(s) and {open} open message(s) were rebuilt from the event log, all at the default priority. Read them with steward_directive op:list");
        }

        private void SaveLocked(string stewardID, List<StewardDirective> all)
        {
            string path = GetPath(stewardID);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Callers mutate the cached list in place before saving, so a save that fails must not
            // leave that unsaved state behind as if it were the document.
            loaded.TryRemove(stewardID, out _);
            StewardDurableFile.WriteAllText(path, JsonConvert.SerializeObject(all, Formatting.Indented), keepBackup: true);
            var saved = new FileInfo(path);
            loaded[stewardID] = (saved.LastWriteTimeUtc, saved.Length, all);
            CacheDeps.Bump(CacheKey(stewardID));
        }

        private static void Normalize(StewardDirective item, string stewardID)
        {
            item.DirectiveID = string.IsNullOrWhiteSpace(item.DirectiveID) ? Guid.NewGuid().ToString("N") : item.DirectiveID.Trim();
            item.StewardID = string.IsNullOrWhiteSpace(item.StewardID) ? stewardID : item.StewardID;
            item.Text ??= "";
            item.TargetAgentIDs ??= new();
            item.ExpectedArtifactPaths ??= new();
            item.Deliveries ??= new();
            item.CompletionArtifactPaths ??= new();
            item.CreatedBy ??= "klives";
            if (item.CreatedAt == default) item.CreatedAt = DateTime.UtcNow;
            if (item.UpdatedAt == default) item.UpdatedAt = item.CreatedAt;
            if (item.Revision <= 0) item.Revision = 1;
        }

        private static void Touch(StewardDirective item)
        {
            item.UpdatedAt = DateTime.UtcNow;
            item.Revision++;
        }

        private static string NormalizeText(string? text, StewardDirectiveKind kind)
        {
            string value = (text ?? "").Trim();
            if (value.Length == 0) throw new InvalidOperationException("Directive text cannot be empty.");
            int max = kind == StewardDirectiveKind.Rule ? MaxRuleLength : MaxTaskLength;
            return value.Length <= max ? value : value[..max];
        }

        private static string? NormalizeKey(string? key)
        {
            string value = (key ?? "").Trim();
            return value.Length == 0 ? null : value[..Math.Min(value.Length, 120)];
        }

        private static string? NormalizeBatchID(string? batchID)
        {
            string value = (batchID ?? "").Trim();
            return value.Length == 0 ? null : value[..Math.Min(value.Length, 120)];
        }

        private static List<string> NormalizeTargets(IEnumerable<string>? values) => (values ?? Array.Empty<string>())
            .Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(64).ToList();

        private static List<string> NormalizeArtifacts(IEnumerable<string>? values) => (values ?? Array.Empty<string>())
            .Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxExpectedArtifacts).Select(x => x.Length <= 300 ? x : x[..300]).ToList();

        private static string? Trim(string? value, int max)
        {
            string text = (value ?? "").Trim();
            return text.Length == 0 ? null : text.Length <= max ? text : text[..max];
        }

        private static string? NormalizeCompletion(string? value) => Trim(value, 2_000);

        /// <summary>
        /// A standing rule is only trustworthy if it can fit in the always-injected prompt block.
        /// Refuse a new/expanded rule instead of silently truncating an older rule out of context.
        /// Tasks may queue behind each other, but explicit policy never becomes best-effort.
        /// </summary>
        private static void EnsureRulePromptCapacity(IEnumerable<StewardDirective> directives)
        {
            int tokens = DemiurgeContextBudget.EstimateTokens(string.Join("\n", directives
                .Where(x => x.Kind == StewardDirectiveKind.Rule &&
                    x.Status != StewardDirectiveStatus.Revoked && x.Status != StewardDirectiveStatus.Failed)
                .Select(RenderForPrompt)));
            if (tokens > DemiurgeContextBudget.DirectivesBudget - OmissionNoticeReserveTokens)
                throw new InvalidOperationException(
                    $"Standing rules exceed the durable-directives prompt capacity " +
                    $"({DemiurgeContextBudget.DirectivesBudget - OmissionNoticeReserveTokens} tokens plus queue notice reserve). " +
                    "Replace or revoke an existing rule instead of adding one that agents could not all see.");
        }

        private static StewardDirective Clone(StewardDirective item) =>
            JsonConvert.DeserializeObject<StewardDirective>(JsonConvert.SerializeObject(item))!;
    }
}
