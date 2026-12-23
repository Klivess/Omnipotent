using System.Collections.Concurrent;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>Status of a single Grand Plan version.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum GrandPlanVersionStatus { PendingApproval, Approved, Rejected, Superseded }

    /// <summary>Live status of a plan milestone. Advanced in place via update_plan_progress (non-material).</summary>
    [JsonConverter(typeof(StringEnumConverter))]
        // Blocked is retained for old persisted plans; it is normalized to InProgress so agents
        // cannot use milestone state to stop Steward execution.
        public enum MilestoneStatus { Pending, InProgress, Done, Blocked }

    /// <summary>Assessed severity of a plan risk.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum RiskSeverity { Low, Medium, High }

    [JsonConverter(typeof(StringEnumConverter))]
    public enum PlanRiskStatus { Open, Mitigated, Accepted }

    /// <summary>Validation state for an assumption that must hold before execution can advance.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum PlanPreconditionStatus { Unverified, Verified, Failed }

    /// <summary>Evidence supporting a milestone/criterion transition; references remain stable in the event/file/artifact stores.</summary>
    public class PlanEvidence
    {
        public string Summary { get; set; } = "";
        public long? EventSequence { get; set; }
        public List<string> ArtifactIDs { get; set; } = new();
        /// <summary>An approval-gate reference. Used when Klives explicitly accepts a risk in a
        /// material plan; agents cannot manufacture this reference through progress updates.</summary>
        public string? GateID { get; set; }
        public string RecordedBy { get; set; } = "";
        public DateTime RecordedAt { get; set; } = DateTime.UtcNow;
    }

    /// <summary>A parallel track of work within the plan.</summary>
    public class PlanWorkstream
    {
        /// <summary>Store-assigned stable id (w1, w2, …) for the lifetime of this version.</summary>
        public string ID { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
    }

    /// <summary>A concrete, trackable milestone. Its <see cref="Status"/> is the living part of the plan.</summary>
    public class PlanMilestone
    {
        /// <summary>Store-assigned stable id (m1, m2, …), referenced by update_plan_progress.</summary>
        public string ID { get; set; } = "";
        public string Title { get; set; } = "";
        public string Detail { get; set; } = "";
        public MilestoneStatus Status { get; set; } = MilestoneStatus.Pending;
        /// <summary>Optional target date or condition, free text (e.g. "by end of week", "after data feed").</summary>
        public string? Target { get; set; }
        /// <summary>Display order within the plan.</summary>
        public int Order { get; set; }
        /// <summary>When the status was last changed.</summary>
        public DateTime? UpdatedAt { get; set; }
        public List<string> DependsOn { get; set; } = new();
        public string? OwnerAgentID { get; set; }
        public string? BlockReason { get; set; }
        public List<PlanEvidence> Evidence { get; set; } = new();
    }

    /// <summary>A definition-of-done criterion. <see cref="Met"/> is ticked in place as it is achieved.</summary>
    public class PlanCriterion
    {
        /// <summary>Store-assigned stable id (c1, c2, …), referenced by update_plan_progress.</summary>
        public string ID { get; set; } = "";
        public string Text { get; set; } = "";
        public bool Met { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public List<PlanEvidence> Evidence { get; set; } = new();
    }

    /// <summary>A known risk and its mitigation.</summary>
    public class PlanRisk
    {
        /// <summary>Store-assigned stable id (r1, r2, …).</summary>
        public string ID { get; set; } = "";
        public string Description { get; set; } = "";
        public RiskSeverity Severity { get; set; } = RiskSeverity.Medium;
        public string Mitigation { get; set; } = "";
        public PlanRiskStatus Status { get; set; } = PlanRiskStatus.Open;
        /// <summary>Legacy persisted field. Risks remain visible and auditable, but never gate execution.</summary>
        public bool BlocksExecution { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public List<PlanEvidence> Evidence { get; set; } = new();
    }

    public class PlanPrecondition
    {
        public string ID { get; set; } = "";
        public string Description { get; set; } = "";
        public string Verification { get; set; } = "";
        public PlanPreconditionStatus Status { get; set; } = PlanPreconditionStatus.Unverified;
        public DateTime? UpdatedAt { get; set; }
        public List<PlanEvidence> Evidence { get; set; } = new();
    }

    /// <summary>
    /// The structured content of a Grand Plan version — the analytical, trackable form of the plan.
    /// Authored whole on submit/amend; milestone statuses and criterion ticks are then updated in
    /// place on the current approved version (non-material progress, not a new version). The store
    /// also renders this to canonical markdown so text consumers (wake seeds, Discord report,
    /// get_grand_plan) keep working unchanged.
    /// </summary>
    public class GrandPlanContent
    {
        public string Mission { get; set; } = "";
        public List<PlanWorkstream> Workstreams { get; set; } = new();
        public List<PlanMilestone> Milestones { get; set; } = new();
        public List<PlanRisk> Risks { get; set; } = new();
        /// <summary>Go/no-go assumptions proven against reality before milestones may advance.</summary>
        public List<PlanPrecondition> Preconditions { get; set; } = new();
        public List<PlanCriterion> SuccessCriteria { get; set; } = new();
        /// <summary>Prose budget plan; live actuals come from the StewardBudgetLedger, not here.</summary>
        public string BudgetPlan { get; set; } = "";
    }

    /// <summary>
    /// One version of a Steward's Grand Plan — the strategic north star Klives approves before work
    /// begins. Versions are append-only and monotonically numbered; approving a new version
    /// supersedes the previously-approved one. Material versions pass through an approval gate;
    /// non-material amendments are applied immediately.
    /// </summary>
    public class GrandPlanVersion
    {
        public int Version { get; set; }
        /// <summary>Structured, analytical plan content. Null on legacy versions authored before the structured model.</summary>
        public GrandPlanContent? Content { get; set; }
        /// <summary>Canonical markdown, rendered from <see cref="Content"/> on submit. Kept for text consumers and legacy versions.</summary>
        public string Markdown { get; set; } = "";
        /// <summary>Commander-authored ≤150-word summary used in wake seeds and the gate card.</summary>
        public string Summary { get; set; } = "";
        /// <summary>For amendments: what changed and why.</summary>
        public string? ChangeNote { get; set; }
        /// <summary>Whether this version required Klives' approval (opened a gate).</summary>
        public bool Material { get; set; } = true;
        public GrandPlanVersionStatus Status { get; set; } = GrandPlanVersionStatus.PendingApproval;
        public string? GateID { get; set; }
        public string? KlivesComment { get; set; }
        public string? SubmittedByWakeID { get; set; }
        public DateTime SubmittedAt { get; set; } = DateTime.UtcNow;
        public DateTime? ResolvedAt { get; set; }
        /// <summary>What the live version held when this one was submitted. Kept only while it waits for
        /// approval, to tell what changed on the live version meanwhile.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public PlanSubmitBaseline? LiveAtSubmit { get; set; }
    }

    /// <summary>Live progress state at submit time, by item id.</summary>
    public class PlanSubmitBaseline
    {
        public Dictionary<string, PlanMilestoneState> Milestones { get; set; } = new();
        public Dictionary<string, bool> CriteriaMet { get; set; } = new();
        public Dictionary<string, PlanPreconditionStatus> Preconditions { get; set; } = new();
    }

    public class PlanMilestoneState
    {
        public MilestoneStatus Status { get; set; }
        public string? OwnerAgentID { get; set; }
        public string? BlockReason { get; set; }
    }

    /// <summary>The version history for one Steward's Grand Plan.</summary>
    public class GrandPlanDocument
    {
        public string StewardID { get; set; } = "";
        public List<GrandPlanVersion> Versions { get; set; } = new();
    }

    /// <summary>
    /// Storage for a Steward's Grand Plan — one file per Steward, per-Steward lock, atomic tmp+move
    /// writes, fail-soft load (same shape as StewardObservableStore).
    ///
    /// Layout: Demiurge/GrandPlans/&lt;stewardID&gt;.grandplan.json
    /// </summary>
    public class StewardGrandPlanStore
    {
        public const int MaxSummaryLength = 1200;

        private readonly Action<string> log;
        private readonly string dir;
        private readonly ConcurrentDictionary<string, object> locks = new(StringComparer.Ordinal);

        public StewardGrandPlanStore(Action<string> log)
        {
            this.log = log ?? (_ => { });
            dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeGrandPlansDirectory);
            Directory.CreateDirectory(dir);
        }

        private object LockFor(string stewardID) => locks.GetOrAdd(stewardID, _ => new object());
        private string PathFor(string stewardID) => Path.Combine(dir, stewardID + ".grandplan.json");

        // Noted/bumped at the load and save chokepoints rather than per public method: this store has
        // many read shapes (Get, GetCurrentApproved, GetReadyMilestones, DescribeForSeed, …) and any
        // one of them missing a NoteRead would silently serve a superseded plan from the response cache.
        private static string CacheKey(string stewardID) => "demiurge:grandplan:" + stewardID;

        /// <summary>
        /// Appends a new version (auto-numbered) from structured content. A material version enters
        /// PendingApproval; a non-material amendment is stored Approved immediately and supersedes the
        /// current one. Stable ids are assigned to milestones/criteria/risks/workstreams, and a
        /// canonical markdown mirror is rendered for text consumers. Returns a clone of the created version.
        /// </summary>
        public GrandPlanVersion SubmitVersion(string stewardID, GrandPlanContent content, string summary,
            string? changeNote, bool material, string? wakeID)
        {
            if (content == null)
                throw new InvalidOperationException("Grand Plan must have a mission.");
            NormalizeContent(content);
            if (string.IsNullOrWhiteSpace(content.Mission))
                throw new InvalidOperationException("Grand Plan must have a mission.");
            lock (LockFor(stewardID))
            {
                var doc = LoadLocked(stewardID, forWrite: true);
                var previous = CurrentApprovedLocked(doc)?.Content;
                AssignIds(content, previous);
                ValidateDependencyGraph(content);
                ValidateSubmittedState(content, previous, material);
                int next = doc.Versions.Count == 0 ? 1 : doc.Versions.Max(v => v.Version) + 1;
                var version = new GrandPlanVersion
                {
                    Version = next,
                    Content = content,
                    Markdown = RenderMarkdown(content),
                    Summary = Trim(summary ?? "", MaxSummaryLength),
                    ChangeNote = string.IsNullOrWhiteSpace(changeNote) ? null : changeNote.Trim(),
                    Material = material,
                    SubmittedByWakeID = wakeID,
                    SubmittedAt = DateTime.UtcNow,
                    LiveAtSubmit = material && previous != null ? BaselineOf(previous) : null,
                };
                if (!material)
                {
                    // Immediate amendment: supersede the current approved version, become approved.
                    foreach (var v in doc.Versions.Where(v => v.Status == GrandPlanVersionStatus.Approved))
                        v.Status = GrandPlanVersionStatus.Superseded;
                    version.Status = GrandPlanVersionStatus.Approved;
                    version.ResolvedAt = DateTime.UtcNow;
                }
                doc.Versions.Add(version);
                SaveLocked(stewardID, doc);
                return Clone(version);
            }
        }

        public void MarkApproved(string stewardID, int version, string? gateID, string? comment) =>
            PutInEffect(stewardID, version, gateID, comment, null);

        /// <summary>Puts a submitted version into effect without an approval: the Steward's own decision, recorded
        /// as such. <paramref name="submittedEventSequence"/> is the event that shows it on the timeline.</summary>
        public void Adopt(string stewardID, int version, long submittedEventSequence) =>
            PutInEffect(stewardID, version, null, null, submittedEventSequence);

        private void PutInEffect(string stewardID, int version, string? gateID, string? comment, long? adoptedByEvent)
        {
            lock (LockFor(stewardID))
            {
                var doc = LoadLocked(stewardID, forWrite: true);
                var v = doc.Versions.FirstOrDefault(x => x.Version == version)
                    ?? throw new InvalidOperationException($"No Grand Plan version {version}.");
                var live = CurrentApprovedLocked(doc);
                if (live != null && !ReferenceEquals(live, v) && live.Content != null && v.Content != null)
                    MergeLiveProgress(v.Content, live.Content, v.LiveAtSubmit, v.SubmittedAt);
                v.LiveAtSubmit = null;
                foreach (var other in doc.Versions.Where(x => x.Status == GrandPlanVersionStatus.Approved))
                    other.Status = GrandPlanVersionStatus.Superseded;
                v.Status = GrandPlanVersionStatus.Approved;
                v.GateID = gateID;
                v.KlivesComment = comment;
                v.ResolvedAt = DateTime.UtcNow;
                if (v.Content != null)
                {
                    foreach (var risk in v.Content.Risks.Where(r => r.Status == PlanRiskStatus.Accepted
                        && !HasEvidenceReference(r.Evidence)))
                    {
                        if (adoptedByEvent is { } sequence)
                        {
                            risk.Evidence.Add(new PlanEvidence
                            {
                                Summary = "Risk accepted by the Commander when it adopted this Grand Plan; not reviewed by Klives.",
                                EventSequence = sequence,
                                RecordedBy = "commander",
                            });
                            risk.UpdatedAt = DateTime.UtcNow;
                            continue;
                        }
                        if (string.IsNullOrWhiteSpace(gateID))
                            throw new InvalidOperationException("An accepted risk requires a durable approval gate reference.");
                        risk.Evidence.Add(new PlanEvidence
                        {
                            Summary = "Risk explicitly accepted by Klives as part of this material Grand Plan approval.",
                            GateID = gateID,
                            RecordedBy = "klives",
                        });
                        risk.UpdatedAt = DateTime.UtcNow;
                    }
                    v.Markdown = RenderMarkdown(v.Content);
                }
                SaveLocked(stewardID, doc);
            }
        }

        public void MarkRejected(string stewardID, int version, string? gateID, string? comment, bool gateStaysOpen = false)
        {
            lock (LockFor(stewardID))
            {
                var doc = LoadLocked(stewardID, forWrite: true);
                var v = doc.Versions.FirstOrDefault(x => x.Version == version);
                if (v == null) return;
                v.Status = GrandPlanVersionStatus.Rejected;
                // After a discussion he can still approve this version; the merge then needs its baseline.
                if (!gateStaysOpen) v.LiveAtSubmit = null;
                v.GateID = gateID;
                v.KlivesComment = comment;
                v.ResolvedAt = DateTime.UtcNow;
                SaveLocked(stewardID, doc);
            }
        }

        /// <summary>
        /// Sets a milestone's status on the current approved version, in place (non-material progress —
        /// no new version, no gate). Matches by id first, then case-insensitively by title. Returns the
        /// updated milestone, or null if there is no approved plan / no match.
        /// </summary>
        public PlanMilestone? UpdateMilestoneStatus(string stewardID, string milestoneRef, MilestoneStatus status,
            PlanEvidence? evidence = null, string? blockReason = null, string? ownerAgentID = null)
        {
            lock (LockFor(stewardID))
            {
                var doc = LoadLocked(stewardID, forWrite: true);
                var v = CurrentApprovedLocked(doc);
                var m = v?.Content?.Milestones.FirstOrDefault(x =>
                    string.Equals(x.ID, milestoneRef, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(x.Title, milestoneRef, StringComparison.OrdinalIgnoreCase));
                if (m == null) return null;
                if (status == MilestoneStatus.Blocked) status = MilestoneStatus.InProgress;
                if (status is MilestoneStatus.InProgress or MilestoneStatus.Done)
                {
                    var unmet = m.DependsOn.Where(dep => v!.Content!.Milestones
                        .FirstOrDefault(x => string.Equals(x.ID, dep, StringComparison.OrdinalIgnoreCase))?.Status != MilestoneStatus.Done).ToList();
                    if (unmet.Count > 0)
                        throw new InvalidOperationException($"Milestone '{m.Title}' cannot advance until dependencies are done: {string.Join(", ", unmet)}.");
                }
                if (status == MilestoneStatus.Done && !HasEvidenceReference(evidence)
                    && !HasEvidenceReference(m.Evidence))
                    throw new InvalidOperationException("A completed milestone requires evidence with a durable event, artifact, or approval-gate reference.");
                m.Status = status;
                if (!string.IsNullOrWhiteSpace(blockReason)) m.BlockReason = blockReason.Trim();
                else if (status is MilestoneStatus.Pending or MilestoneStatus.Done) m.BlockReason = null;
                if (!string.IsNullOrWhiteSpace(ownerAgentID)) m.OwnerAgentID = ownerAgentID.Trim();
                if (evidence != null) m.Evidence.Add(CloneJson(evidence));
                m.UpdatedAt = DateTime.UtcNow;
                SaveLocked(stewardID, doc);
                return CloneJson(m);
            }
        }

        /// <summary>
        /// Clears <paramref name="agentID"/>'s ownership of every milestone it held, returning the
        /// milestone IDs that just became unowned.
        ///
        /// Called when an agent is retired mid-assignment. A milestone left pointing at a retired
        /// owner reads as staffed in the plan block Klives and the Commander both see, while nobody
        /// is working it — the exact failure the staffing checkpoint exists to prevent. Status is
        /// left alone deliberately: the work genuinely is in progress, it just has no owner, and
        /// rewinding it to Pending would discard that.
        ///
        /// Versions waiting for approval are released too, so approving one cannot bring the retired
        /// owner back; a milestone such a version gives to someone else keeps its new owner.
        /// </summary>
        public List<string> ReleaseOwnership(string stewardID, string agentID)
        {
            if (string.IsNullOrWhiteSpace(agentID)) return new();
            bool Holds(string? owner) => string.Equals(owner, agentID.Trim(), StringComparison.OrdinalIgnoreCase);
            lock (LockFor(stewardID))
            {
                var doc = LoadLocked(stewardID, forWrite: true);
                var v = CurrentApprovedLocked(doc);
                var owned = v?.Content?.Milestones
                    .Where(m => Holds(m.OwnerAgentID))
                    .ToList() ?? new List<PlanMilestone>();
                bool pendingReleased = false;
                foreach (var pending in doc.Versions.Where(x => x.Status == GrandPlanVersionStatus.PendingApproval))
                {
                    foreach (var m in pending.Content?.Milestones.Where(m => Holds(m.OwnerAgentID)) ?? Enumerable.Empty<PlanMilestone>())
                    {
                        m.OwnerAgentID = null;
                        pendingReleased = true;
                    }
                    foreach (var state in pending.LiveAtSubmit?.Milestones.Values.Where(s => Holds(s.OwnerAgentID))
                        ?? Enumerable.Empty<PlanMilestoneState>())
                    {
                        state.OwnerAgentID = null;
                        pendingReleased = true;
                    }
                }
                if (owned.Count == 0 && !pendingReleased) return new();
                foreach (var m in owned)
                {
                    m.OwnerAgentID = null;
                    m.UpdatedAt = DateTime.UtcNow;
                }
                SaveLocked(stewardID, doc);
                return owned.Select(m => m.ID).ToList();
            }
        }

        /// <summary>
        /// Marks a success criterion met/unmet on the current approved version, in place. Matches by id
        /// first, then case-insensitively by text. Returns the updated criterion, or null if no match.
        /// </summary>
        public PlanCriterion? SetCriterionMet(string stewardID, string criterionRef, bool met, PlanEvidence? evidence = null)
        {
            lock (LockFor(stewardID))
            {
                var doc = LoadLocked(stewardID, forWrite: true);
                var v = CurrentApprovedLocked(doc);
                var c = v?.Content?.SuccessCriteria.FirstOrDefault(x =>
                    string.Equals(x.ID, criterionRef, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(x.Text, criterionRef, StringComparison.OrdinalIgnoreCase));
                if (c == null) return null;
                if (met && !HasEvidenceReference(evidence) && !HasEvidenceReference(c.Evidence))
                    throw new InvalidOperationException("A met success criterion requires evidence with a durable event, artifact, or approval-gate reference.");
                c.Met = met;
                if (evidence != null) c.Evidence.Add(CloneJson(evidence));
                c.UpdatedAt = DateTime.UtcNow;
                SaveLocked(stewardID, doc);
                return CloneJson(c);
            }
        }

        public PlanPrecondition? SetPreconditionStatus(string stewardID, string preconditionRef,
            PlanPreconditionStatus status, PlanEvidence evidence)
        {
            ArgumentNullException.ThrowIfNull(evidence);
            EnsureEvidenceReference(evidence, "A precondition decision");
            lock (LockFor(stewardID))
            {
                var doc = LoadLocked(stewardID, forWrite: true);
                var v = CurrentApprovedLocked(doc);
                var p = v?.Content?.Preconditions.FirstOrDefault(x =>
                    string.Equals(x.ID, preconditionRef, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(x.Description, preconditionRef, StringComparison.OrdinalIgnoreCase));
                if (p == null) return null;
                p.Status = status;
                p.Evidence.Add(CloneJson(evidence));
                p.UpdatedAt = DateTime.UtcNow;
                SaveLocked(stewardID, doc);
                return CloneJson(p);
            }
        }

        public PlanRisk? SetRiskStatus(string stewardID, string riskRef, PlanRiskStatus status, PlanEvidence evidence)
        {
            ArgumentNullException.ThrowIfNull(evidence);
            if (status == PlanRiskStatus.Open)
                throw new InvalidOperationException("Use Mitigated or Accepted when resolving a risk; reopening belongs in a plan amendment.");
            if (status == PlanRiskStatus.Accepted)
                throw new InvalidOperationException("Agents cannot accept a risk through a progress update. Put the acceptance in a material Grand Plan amendment for Klives to approve.");
            EnsureEvidenceReference(evidence, "A mitigated risk");
            lock (LockFor(stewardID))
            {
                var doc = LoadLocked(stewardID, forWrite: true);
                var v = CurrentApprovedLocked(doc);
                var risk = v?.Content?.Risks.FirstOrDefault(x =>
                    string.Equals(x.ID, riskRef, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(x.Description, riskRef, StringComparison.OrdinalIgnoreCase));
                if (risk == null) return null;
                risk.Status = status;
                risk.Evidence.Add(CloneJson(evidence));
                risk.UpdatedAt = DateTime.UtcNow;
                SaveLocked(stewardID, doc);
                return CloneJson(risk);
            }
        }

        public GrandPlanVersion? GetCurrentApproved(string stewardID)
        {
            lock (LockFor(stewardID))
                return LoadLocked(stewardID).Versions
                    .Where(v => v.Status == GrandPlanVersionStatus.Approved)
                    .OrderByDescending(v => v.Version)
                    .Select(Clone)
                    .FirstOrDefault();
        }

        public bool HasApprovedPlan(string stewardID) => GetCurrentApproved(stewardID) != null;

        public GrandPlanDocument Get(string stewardID)
        {
            lock (LockFor(stewardID))
            {
                var doc = LoadLocked(stewardID);
                return JsonConvert.DeserializeObject<GrandPlanDocument>(JsonConvert.SerializeObject(doc))!;
            }
        }

        /// <summary>One-line summary for wake seeds: "GRAND PLAN v3 (approved 07-08): … (progress: 3/6 milestones, 2/4 criteria)" or "" when none.</summary>
        public string DescribeForSeed(string stewardID)
        {
            var v = GetCurrentApproved(stewardID);
            if (v == null) return "";
            // Absolute, not StampWithAge. This line sits near the TOP of every wake seed, and a
            // recomputed relative age would hand the provider a different byte there on every wake —
            // discarding the prefix cache for the whole seed behind an approved plan that had not
            // changed at all. The agent measures staleness against the seed's 'Now:' line, which both
            // system prompts instruct it to do. See PromptPrefixStability.
            string when = Data_Handling.TemporalFormat.StampMinute(v.ResolvedAt ?? v.SubmittedAt);
            var ready = GetReadyMilestones(stewardID);
            string readyText = ready.Count == 0 ? "" : $" Ready now: {string.Join(", ", ready.Take(5).Select(m => $"{m.ID} {m.Title}"))}.";
            return $"GRAND PLAN v{v.Version} (approved {when}): {v.Summary}{DescribeProgress(v.Content)}{readyText}";
        }

        /// <summary>Dependency-aware runnable frontier. Pending work is ready only when every
        /// predecessor is done; in-progress work remains ready for its current owner.</summary>
        public List<PlanMilestone> GetReadyMilestones(string stewardID)
        {
            var v = GetCurrentApproved(stewardID);
            if (v?.Content == null) return new();
            var byId = v.Content.Milestones.ToDictionary(m => m.ID, StringComparer.OrdinalIgnoreCase);
            return v.Content.Milestones
                .Where(m => m.Status is MilestoneStatus.Pending or MilestoneStatus.InProgress or MilestoneStatus.Blocked)
                .Where(m => m.DependsOn.All(dep => byId.TryGetValue(dep, out var prerequisite)
                    && prerequisite.Status == MilestoneStatus.Done && HasEvidenceReference(prerequisite.Evidence)))
                .OrderBy(m => m.Order).Select(CloneJson).ToList();
        }

        /// <summary>" (progress: 3/6 milestones, 2/4 criteria)" or "" when there's nothing to count.</summary>
        public static string DescribeProgress(GrandPlanContent? c)
        {
            if (c == null) return "";
            var parts = new List<string>();
            if (c.Milestones.Count > 0)
                parts.Add($"{c.Milestones.Count(m => m.Status == MilestoneStatus.Done)}/{c.Milestones.Count} milestones");
            if (c.Preconditions.Count > 0)
                parts.Add($"{c.Preconditions.Count(p => p.Status == PlanPreconditionStatus.Verified)}/{c.Preconditions.Count} preconditions");
            if (c.Risks.Count > 0)
                parts.Add($"{c.Risks.Count(r => r.Status != PlanRiskStatus.Open)}/{c.Risks.Count} risks resolved");
            if (c.SuccessCriteria.Count > 0)
                parts.Add($"{c.SuccessCriteria.Count(x => x.Met)}/{c.SuccessCriteria.Count} criteria");
            return parts.Count == 0 ? "" : $" (progress: {string.Join(", ", parts)})";
        }

        /// <summary>Machine-checkable completion readiness. Legacy plans without structured content
        /// remain user-reviewable, while structured plans must have every milestone and criterion done.</summary>
        public List<string> GetCompletionReadinessIssues(string stewardID)
        {
            var v = GetCurrentApproved(stewardID);
            if (v?.Content == null) return new List<string>();
            var issues = new List<string>();
            issues.AddRange(v.Content.Preconditions.Where(p => p.Status != PlanPreconditionStatus.Verified)
                .Select(p => $"precondition {p.ID} '{p.Description}' is {p.Status}"));
            issues.AddRange(v.Content.Preconditions.Where(p => p.Status == PlanPreconditionStatus.Verified && !HasEvidenceReference(p.Evidence))
                .Select(p => $"precondition {p.ID} '{p.Description}' has no verification evidence"));
            issues.AddRange(v.Content.Risks.Where(r => r.Status == PlanRiskStatus.Open && (r.Severity == RiskSeverity.High || r.BlocksExecution))
                .Select(r => $"risk {r.ID} '{r.Description}' remains open ({r.Severity}{(r.BlocksExecution ? ", blocking" : "")})"));
            issues.AddRange(v.Content.Risks.Where(r => r.Status != PlanRiskStatus.Open && !HasEvidenceReference(r.Evidence))
                .Select(r => $"risk {r.ID} '{r.Description}' is {r.Status} without evidence"));
            issues.AddRange(v.Content.Milestones.Where(m => m.Status != MilestoneStatus.Done)
                .Select(m => $"milestone {m.ID} '{m.Title}' is {m.Status}"));
            issues.AddRange(v.Content.SuccessCriteria.Where(c => !c.Met)
                .Select(c => $"criterion {c.ID} '{c.Text}' is unmet"));
            issues.AddRange(v.Content.Milestones.Where(m => m.Status == MilestoneStatus.Done && !HasEvidenceReference(m.Evidence))
                .Select(m => $"milestone {m.ID} '{m.Title}' has no completion evidence"));
            issues.AddRange(v.Content.SuccessCriteria.Where(c => c.Met && !HasEvidenceReference(c.Evidence))
                .Select(c => $"criterion {c.ID} '{c.Text}' has no evidence"));
            return issues;
        }

        // ── internals ──

        /// <summary>
        /// A material version waits at its gate holding the state copied at submit time. What changed on
        /// the live version during that wait (a milestone finished, an owner changed) is carried onto the
        /// version being approved, so approval does not roll it back. Each value is carried only where the
        /// pending version still holds what it inherited; one it set itself was approved and stays.
        /// Retired owners are cleared by <see cref="ReleaseOwnership"/> directly.
        /// </summary>
        private static void MergeLiveProgress(GrandPlanContent target, GrandPlanContent live,
            PlanSubmitBaseline? baseline, DateTime submittedAt)
        {
            baseline ??= new();
            bool ChangedSince(DateTime? updatedAt) => updatedAt.HasValue && updatedAt.Value > submittedAt;
            foreach (var m in live.Milestones.Where(x => ChangedSince(x.UpdatedAt)))
            {
                var t = target.Milestones.FirstOrDefault(x => string.Equals(x.ID, m.ID, StringComparison.OrdinalIgnoreCase));
                if (t == null) continue;
                MergeEvidence(t.Evidence, m.Evidence);
                if (!baseline.Milestones.TryGetValue(m.ID, out var before)) continue;
                if (m.Status != before.Status && t.Status == before.Status) t.Status = m.Status;
                if (!SameOwner(m.OwnerAgentID, before.OwnerAgentID) && SameOwner(t.OwnerAgentID, before.OwnerAgentID))
                    t.OwnerAgentID = m.OwnerAgentID;
                if (m.BlockReason != before.BlockReason && t.BlockReason == before.BlockReason) t.BlockReason = m.BlockReason;
                t.UpdatedAt = m.UpdatedAt;
            }
            foreach (var c in live.SuccessCriteria.Where(x => ChangedSince(x.UpdatedAt)))
            {
                var t = target.SuccessCriteria.FirstOrDefault(x => string.Equals(x.ID, c.ID, StringComparison.OrdinalIgnoreCase));
                if (t == null) continue;
                MergeEvidence(t.Evidence, c.Evidence);
                if (!baseline.CriteriaMet.TryGetValue(c.ID, out bool before)) continue;
                if (c.Met != before && t.Met == before) t.Met = c.Met;
                t.UpdatedAt = c.UpdatedAt;
            }
            foreach (var p in live.Preconditions.Where(x => ChangedSince(x.UpdatedAt)))
            {
                var t = target.Preconditions.FirstOrDefault(x => string.Equals(x.ID, p.ID, StringComparison.OrdinalIgnoreCase));
                if (t == null) continue;
                MergeEvidence(t.Evidence, p.Evidence);
                if (!baseline.Preconditions.TryGetValue(p.ID, out var before)) continue;
                if (p.Status != before && t.Status == before) t.Status = p.Status;
                t.UpdatedAt = p.UpdatedAt;
            }
            // A risk the new version accepts is Klives' decision at this gate; only an open one takes
            // the mitigation recorded meanwhile.
            foreach (var r in live.Risks.Where(x => ChangedSince(x.UpdatedAt)))
            {
                var t = target.Risks.FirstOrDefault(x => string.Equals(x.ID, r.ID, StringComparison.OrdinalIgnoreCase));
                if (t == null || t.Status != PlanRiskStatus.Open) continue;
                t.Status = r.Status;
                t.UpdatedAt = r.UpdatedAt;
                MergeEvidence(t.Evidence, r.Evidence);
            }
        }

        private static bool SameOwner(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        private static PlanSubmitBaseline BaselineOf(GrandPlanContent live)
        {
            var baseline = new PlanSubmitBaseline();
            foreach (var m in live.Milestones)
                baseline.Milestones[m.ID] = new() { Status = m.Status, OwnerAgentID = m.OwnerAgentID, BlockReason = m.BlockReason };
            foreach (var c in live.SuccessCriteria) baseline.CriteriaMet[c.ID] = c.Met;
            foreach (var p in live.Preconditions) baseline.Preconditions[p.ID] = p.Status;
            return baseline;
        }

        private static void MergeEvidence(List<PlanEvidence> target, List<PlanEvidence> live)
        {
            foreach (var e in live)
            {
                bool present = target.Any(x => x.RecordedAt == e.RecordedAt
                    && string.Equals(x.Summary, e.Summary, StringComparison.Ordinal)
                    && x.EventSequence == e.EventSequence && x.GateID == e.GateID);
                if (!present) target.Add(CloneJson(e));
            }
        }

        private static string Trim(string s, int max) => s.Length <= max ? s : s[..max];

        private static GrandPlanVersion? CurrentApprovedLocked(GrandPlanDocument doc)
            => doc.Versions.Where(v => v.Status == GrandPlanVersionStatus.Approved)
                           .OrderByDescending(v => v.Version).FirstOrDefault();

        /// <summary>Assigns stable per-version ids (m1.., c1.., r1.., w1.., p1..) and milestone display order.</summary>
        private static void AssignIds(GrandPlanContent c, GrandPlanContent? previous)
        {
            int nextW = NextId(previous?.Workstreams.Select(x => x.ID), "w");
            int nextM = NextId(previous?.Milestones.Select(x => x.ID), "m");
            int nextR = NextId(previous?.Risks.Select(x => x.ID), "r");
            int nextC = NextId(previous?.SuccessCriteria.Select(x => x.ID), "c");
            int nextP = NextId(previous?.Preconditions.Select(x => x.ID), "p");
            foreach (var w in c.Workstreams)
                w.ID = previous?.Workstreams.FirstOrDefault(x => string.Equals(x.Name, w.Name, StringComparison.OrdinalIgnoreCase))?.ID ?? "w" + nextW++;
            for (int i = 0; i < c.Milestones.Count; i++)
            {
                var old = previous?.Milestones.FirstOrDefault(x => string.Equals(x.Title, c.Milestones[i].Title, StringComparison.OrdinalIgnoreCase));
                c.Milestones[i].ID = old?.ID ?? "m" + nextM++;
                c.Milestones[i].Order = i;
                if (old != null)
                {
                    if (c.Milestones[i].Status == MilestoneStatus.Pending) c.Milestones[i].Status = old.Status;
                    if (c.Milestones[i].Evidence.Count == 0) c.Milestones[i].Evidence = CloneJson(old.Evidence);
                    c.Milestones[i].OwnerAgentID ??= old.OwnerAgentID;
                    c.Milestones[i].BlockReason ??= old.BlockReason;
                }
            }
            foreach (var milestone in c.Milestones)
                milestone.DependsOn = milestone.DependsOn.Select(dep =>
                    c.Milestones.FirstOrDefault(x => string.Equals(x.ID, dep, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(x.Title, dep, StringComparison.OrdinalIgnoreCase))?.ID
                    ?? previous?.Milestones.FirstOrDefault(x => string.Equals(x.ID, dep, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(x.Title, dep, StringComparison.OrdinalIgnoreCase))?.ID
                    ?? dep).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var r in c.Risks)
            {
                var old = previous?.Risks.FirstOrDefault(x => string.Equals(x.Description, r.Description, StringComparison.OrdinalIgnoreCase));
                r.ID = old?.ID ?? "r" + nextR++;
                if (old != null)
                {
                    if (r.Status == PlanRiskStatus.Open) r.Status = old.Status;
                    if (r.Evidence.Count == 0) r.Evidence = CloneJson(old.Evidence);
                    r.BlocksExecution = false;
                }
            }
            foreach (var precondition in c.Preconditions)
            {
                var old = previous?.Preconditions.FirstOrDefault(x =>
                    string.Equals(x.Description, precondition.Description, StringComparison.OrdinalIgnoreCase));
                precondition.ID = old?.ID ?? "p" + nextP++;
                if (old != null)
                {
                    if (precondition.Status == PlanPreconditionStatus.Unverified) precondition.Status = old.Status;
                    if (precondition.Evidence.Count == 0) precondition.Evidence = CloneJson(old.Evidence);
                }
            }
            foreach (var criterion in c.SuccessCriteria)
            {
                var old = previous?.SuccessCriteria.FirstOrDefault(x => string.Equals(x.Text, criterion.Text, StringComparison.OrdinalIgnoreCase));
                criterion.ID = old?.ID ?? "c" + nextC++;
                if (old != null)
                {
                    criterion.Met |= old.Met;
                    if (criterion.Evidence.Count == 0) criterion.Evidence = CloneJson(old.Evidence);
                }
            }
        }

        private static int NextId(IEnumerable<string>? ids, string prefix)
        {
            int max = 0;
            foreach (var id in ids ?? Array.Empty<string>())
                if (id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(id[prefix.Length..], out int n)) max = Math.Max(max, n);
            return max + 1;
        }

        private static void ValidateDependencyGraph(GrandPlanContent content)
        {
            var byId = content.Milestones.ToDictionary(m => m.ID, StringComparer.OrdinalIgnoreCase);
            foreach (var milestone in content.Milestones)
            {
                foreach (string dependency in milestone.DependsOn)
                {
                    if (!byId.ContainsKey(dependency))
                        throw new InvalidOperationException($"Milestone '{milestone.Title}' depends on unknown milestone '{dependency}'.");
                    if (string.Equals(milestone.ID, dependency, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Milestone '{milestone.Title}' cannot depend on itself.");
                }
            }

            var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool Visit(string id)
            {
                if (visited.Contains(id)) return false;
                if (!visiting.Add(id)) return true;
                foreach (string dependency in byId[id].DependsOn)
                    if (Visit(dependency)) return true;
                visiting.Remove(id);
                visited.Add(id);
                return false;
            }
            if (byId.Keys.Any(Visit))
                throw new InvalidOperationException("Grand Plan milestone dependencies contain a cycle.");
        }

        private static void ValidateSubmittedState(GrandPlanContent content, GrandPlanContent? previous, bool material)
        {
            foreach (var milestone in content.Milestones)
            {
                if (milestone.Status == MilestoneStatus.Done && !HasEvidenceReference(milestone.Evidence))
                    throw new InvalidOperationException($"Milestone '{milestone.Title}' is marked done without durable evidence. Carry forward evidence-backed state or submit it pending.");
            }
            foreach (var criterion in content.SuccessCriteria.Where(c => c.Met && !HasEvidenceReference(c.Evidence)))
                throw new InvalidOperationException($"Success criterion '{criterion.Text}' is marked met without durable evidence.");
            foreach (var precondition in content.Preconditions.Where(p => p.Status != PlanPreconditionStatus.Unverified
                && !HasEvidenceReference(p.Evidence)))
                throw new InvalidOperationException($"Precondition '{precondition.Description}' has a terminal status without durable evidence.");
            foreach (var risk in content.Risks.Where(r => r.Status == PlanRiskStatus.Mitigated
                && !HasEvidenceReference(r.Evidence)))
                throw new InvalidOperationException($"Risk '{risk.Description}' is marked mitigated without durable evidence.");

            foreach (var accepted in content.Risks.Where(r => r.Status == PlanRiskStatus.Accepted))
            {
                bool wasAlreadyAccepted = previous?.Risks.Any(old =>
                    string.Equals(old.Description, accepted.Description, StringComparison.OrdinalIgnoreCase)
                    && old.Status == PlanRiskStatus.Accepted && HasEvidenceReference(old.Evidence)) == true;
                if (!wasAlreadyAccepted && !material)
                    throw new InvalidOperationException($"Accepting risk '{accepted.Description}' is material and requires Klives' approval.");
            }
        }

        private static bool HasEvidenceReference(PlanEvidence? evidence) => evidence != null
            && !string.IsNullOrWhiteSpace(evidence.Summary)
            && (evidence.EventSequence is > 0 || evidence.ArtifactIDs.Any(x => !string.IsNullOrWhiteSpace(x))
                || !string.IsNullOrWhiteSpace(evidence.GateID));

        private static bool HasEvidenceReference(IEnumerable<PlanEvidence>? evidence) =>
            evidence?.Any(HasEvidenceReference) == true;

        private static void EnsureEvidenceReference(PlanEvidence evidence, string subject)
        {
            if (!HasEvidenceReference(evidence))
                throw new InvalidOperationException($"{subject} requires a concise summary and a durable event, artifact, or approval-gate reference.");
        }

        /// <summary>Renders structured content to canonical markdown for text consumers (wake seeds, Discord, get_grand_plan).</summary>
        public static string RenderMarkdown(GrandPlanContent c)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("## Mission").AppendLine(c.Mission.Trim()).AppendLine();
            if (c.Workstreams.Count > 0)
            {
                sb.AppendLine("## Workstreams");
                foreach (var w in c.Workstreams)
                    sb.AppendLine($"- **{w.Name}** — {w.Description}".TrimEnd(' ', '—'));
                sb.AppendLine();
            }
            if (c.Milestones.Count > 0)
            {
                sb.AppendLine("## Milestones");
                foreach (var m in c.Milestones)
                {
                    string box = m.Status switch
                    {
                        MilestoneStatus.Done => "[x]",
                        MilestoneStatus.InProgress => "[~]",
                        MilestoneStatus.Blocked => "[~]", // legacy value: treated as active work
                        _ => "[ ]",
                    };
                    string tail = string.IsNullOrWhiteSpace(m.Detail) ? "" : $" — {m.Detail}";
                    string target = string.IsNullOrWhiteSpace(m.Target) ? "" : $" (target: {m.Target})";
                    string owner = string.IsNullOrWhiteSpace(m.OwnerAgentID) ? "" : $" (owner: {m.OwnerAgentID})";
                    string blocked = string.IsNullOrWhiteSpace(m.BlockReason) ? "" : $" — OBSERVATION: {m.BlockReason}";
                    string deps = m.DependsOn.Count == 0 ? "" : $" (depends on: {string.Join(", ", m.DependsOn)})";
                    sb.AppendLine($"- {box} **{m.Title}**{tail}{target}{owner}{deps}{blocked}" +
                        (m.Evidence.Count > 0 ? $" [evidence: {m.Evidence.Count}]" : ""));
                }
                sb.AppendLine();
            }
            if (c.Preconditions.Count > 0)
            {
                sb.AppendLine("## Preconditions");
                foreach (var p in c.Preconditions)
                {
                    string box = p.Status == PlanPreconditionStatus.Verified ? "[x]"
                        : p.Status == PlanPreconditionStatus.Failed ? "[!]" : "[ ]";
                    sb.AppendLine($"- {box} **{p.Description}**" +
                        (string.IsNullOrWhiteSpace(p.Verification) ? "" : $" — verify: {p.Verification}") +
                        (p.Evidence.Count > 0 ? $" [evidence: {p.Evidence.Count}]" : ""));
                }
                sb.AppendLine();
            }
            if (c.Risks.Count > 0)
            {
                sb.AppendLine("## Risks");
                foreach (var r in c.Risks)
                    sb.AppendLine($"- **[{r.Severity}/{r.Status}]** {r.Description}" +
                        (string.IsNullOrWhiteSpace(r.Mitigation) ? "" : $" → {r.Mitigation}") +
                        (r.Evidence.Count > 0 ? $" [evidence: {r.Evidence.Count}]" : ""));
                sb.AppendLine();
            }
            if (c.SuccessCriteria.Count > 0)
            {
                sb.AppendLine("## Success criteria");
                foreach (var x in c.SuccessCriteria)
                    sb.AppendLine($"- {(x.Met ? "[x]" : "[ ]")} {x.Text}");
                sb.AppendLine();
            }
            if (!string.IsNullOrWhiteSpace(c.BudgetPlan))
                sb.AppendLine("## Budget plan").AppendLine(c.BudgetPlan.Trim());
            return sb.ToString().TrimEnd();
        }

        private static T CloneJson<T>(T v) => JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(v))!;

        private static GrandPlanVersion Clone(GrandPlanVersion v)
            => JsonConvert.DeserializeObject<GrandPlanVersion>(JsonConvert.SerializeObject(v))!;

        /// <summary>Set by the service: where a restored plan is reported, and what a plan with no readable
        /// backup is rebuilt from.</summary>
        public StewardEventLogStore? EventLog { get; set; }

        /// <summary>
        /// A damaged plan is restored from its backup, else rebuilt from the approval requests in the event
        /// log, so Klives is not asked to approve the same plan again. A plan that is only locked reads as
        /// empty, but a writer is refused: saving that empty document would erase every approved version
        /// and all milestone evidence.
        /// </summary>
        private GrandPlanDocument LoadLocked(string stewardID, bool forWrite = false)
        {
            CacheDeps.NoteRead(CacheKey(stewardID)); // before the read, per the never-stale contract
            string path = PathFor(stewardID);
            if (!StewardDurableFile.Exists(path)) return new GrandPlanDocument { StewardID = stewardID };
            try
            {
                var document = StewardDurableFile.LoadOrRecover(path, "StewardGrandPlanStore", log, out string? recovered,
                    startOver: () => RebuildFromEventLog(stewardID));
                NormalizeDocument(document, stewardID);
                if (recovered != null)
                {
                    CacheDeps.Bump(CacheKey(stewardID));
                    StewardDurableFile.ReportRecovery(EventLog, stewardID, "This Steward's Grand Plan file " + recovered, log);
                }
                return document;
            }
            catch (Exception ex)
            {
                StewardDurableFile.LogRefusal(path, "StewardGrandPlanStore", ex, log);
                if (forWrite)
                    throw new InvalidOperationException(
                        $"The Grand Plan for this Steward could not be read just now ({ex.Message}); nothing was changed. Try again shortly.", ex);
                return new GrandPlanDocument { StewardID = stewardID };
            }
        }

        /// <summary>Every plan version that went to Klives, with his answer, from the approval events: the
        /// request carries the whole plan. Amendments made without approval and progress since are not in
        /// the log, which the note tells the Commander.</summary>
        private (GrandPlanDocument Document, string Note) RebuildFromEventLog(string stewardID)
        {
            var document = new GrandPlanDocument { StewardID = stewardID };
            var byGate = new Dictionary<string, GrandPlanVersion>(StringComparer.Ordinal);
            foreach (var evt in EventLog?.EnumerateRange(stewardID, null, null) ?? [])
            {
                if (string.IsNullOrEmpty(evt.GateID)) continue;
                if (evt.Type == StewardEventTypes.ApprovalRequested && ReadProposedVersion(evt) is { } proposed)
                {
                    document.Versions.RemoveAll(v => v.Version == proposed.Version);
                    document.Versions.Add(byGate[evt.GateID] = proposed);
                }
                else if (evt.Type == StewardEventTypes.ApprovalResolved && byGate.TryGetValue(evt.GateID, out var version))
                {
                    bool approved = (evt.Text ?? "").StartsWith(nameof(GateDecision.Approve), StringComparison.Ordinal);
                    if (approved)
                        foreach (var older in document.Versions.Where(v => v.Status == GrandPlanVersionStatus.Approved))
                            older.Status = GrandPlanVersionStatus.Superseded;
                    version.Status = approved ? GrandPlanVersionStatus.Approved : GrandPlanVersionStatus.Rejected;
                    version.ResolvedAt = evt.Timestamp;
                }
            }
            return (document, document.Versions.FirstOrDefault(v => v.Status == GrandPlanVersionStatus.Approved) is { } live
                ? $"version {live.Version}, as Klives approved it, was rebuilt from the event log. Later amendments and progress are not in it: apply them again with amend_grand_plan (not material) and update_plan_progress. It needs no new approval"
                : "it was started again empty, because the event log holds no approved plan");
        }

        private static GrandPlanVersion? ReadProposedVersion(StewardEvent evt)
        {
            int number = 0;
            string? markdown = null;
            GrandPlanContent? content = null;
            try
            {
                // Read piece by piece: the log cuts a long payload off, and what comes before the cut still counts.
                using var reader = new JsonTextReader(new StringReader(evt.PayloadJson ?? "")) { DateParseHandling = DateParseHandling.None };
                while (reader.Read())
                {
                    if (reader.TokenType != JsonToken.PropertyName || reader.Depth != 1) continue;
                    string name = (string)reader.Value!;
                    if (!reader.Read()) break;
                    if (name == "version") number = Convert.ToInt32(reader.Value, System.Globalization.CultureInfo.InvariantCulture);
                    else if (name == "markdown") markdown = reader.Value as string;
                    else if (name == "content") content = JsonSerializer.CreateDefault().Deserialize<GrandPlanContent>(reader);
                    else reader.Skip();
                }
            }
            catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or InvalidCastException) { }
            if (number <= 0 || (content == null && string.IsNullOrWhiteSpace(markdown))) return null;
            string text = evt.Text ?? "";
            int colon = text.IndexOf(": ", StringComparison.Ordinal);
            return new GrandPlanVersion
            {
                Version = number,
                Content = content,
                Markdown = markdown ?? RenderMarkdown(content!),
                Summary = Trim(colon >= 0 ? text[(colon + 2)..] : text, MaxSummaryLength),
                GateID = evt.GateID,
                SubmittedByWakeID = evt.WakeID,
                SubmittedAt = evt.Timestamp,
            };
        }

        /// <summary>Old plan JSON predates several structured collections. Newtonsoft can also
        /// assign an explicit JSON null over a property initializer, so normalize every loaded or
        /// submitted graph before planning logic enumerates it.</summary>
        private static void NormalizeDocument(GrandPlanDocument document, string stewardID)
        {
            document.StewardID = string.IsNullOrWhiteSpace(document.StewardID) ? stewardID : document.StewardID;
            document.Versions ??= new();
            document.Versions = document.Versions.Where(v => v != null).ToList();
            foreach (var version in document.Versions)
            {
                version.Markdown ??= "";
                version.Summary ??= "";
                if (version.Content != null) NormalizeContent(version.Content);
            }
        }

        private static void NormalizeContent(GrandPlanContent content)
        {
            content.Mission ??= "";
            content.BudgetPlan ??= "";
            content.Workstreams ??= new();
            content.Milestones ??= new();
            content.Risks ??= new();
            content.Preconditions ??= new();
            content.SuccessCriteria ??= new();
            content.Workstreams = content.Workstreams.Where(x => x != null).ToList();
            content.Milestones = content.Milestones.Where(x => x != null).ToList();
            content.Risks = content.Risks.Where(x => x != null).ToList();
            content.Preconditions = content.Preconditions.Where(x => x != null).ToList();
            content.SuccessCriteria = content.SuccessCriteria.Where(x => x != null).ToList();
            foreach (var milestone in content.Milestones)
            {
                // Historical plans could mark a milestone Blocked. Preserve its narrative
                // observation, but keep it runnable so an agent cannot stop the Steward.
                if (milestone.Status == MilestoneStatus.Blocked)
                    milestone.Status = MilestoneStatus.InProgress;
                milestone.DependsOn ??= new();
                milestone.Evidence ??= new();
                NormalizeEvidence(milestone.Evidence);
            }
            foreach (var precondition in content.Preconditions)
            {
                precondition.Evidence ??= new();
                NormalizeEvidence(precondition.Evidence);
            }
            foreach (var risk in content.Risks)
            {
                // Historical risk metadata remains useful for reporting, but it has no
                // authority to gate a Steward's execution.
                risk.BlocksExecution = false;
                risk.Evidence ??= new();
                NormalizeEvidence(risk.Evidence);
            }
            foreach (var criterion in content.SuccessCriteria)
            {
                criterion.Evidence ??= new();
                NormalizeEvidence(criterion.Evidence);
            }
        }

        private static void NormalizeEvidence(List<PlanEvidence> evidence)
        {
            evidence.RemoveAll(x => x == null);
            foreach (var item in evidence)
            {
                item.Summary ??= "";
                item.RecordedBy ??= "";
                item.ArtifactIDs ??= new();
            }
        }

        private void SaveLocked(string stewardID, GrandPlanDocument doc)
        {
            doc.StewardID = stewardID;
            StewardDurableFile.WriteAllText(PathFor(stewardID), JsonConvert.SerializeObject(doc, Formatting.Indented), keepBackup: true);
            CacheDeps.Bump(CacheKey(stewardID)); // after the move — the write is now visible
        }
    }
}
