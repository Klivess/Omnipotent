using System.Collections.Concurrent;
using System.Text;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.Demiurge
{
    public enum GateDecision { Approve, Deny, Discuss }

    public record GateResolution(GateDecision Decision, string Comment, string ResolvedBy);

    /// <summary>
    /// What approving a gate does, kept with the gate. The agent that asked waits only a short while, so the
    /// answer often comes when nobody is waiting for it any more; this is what lets the service carry it out then.
    /// </summary>
    public class StewardGateEffect
    {
        public const string Plan = "plan", Budget = "budget", MoneySpend = "money-spend", Complete = "complete",
            AskFirstSite = "ask-first-site", DesktopAction = "desktop-action", HostCode = "host-code";

        public string Kind { get; set; } = "";
        /// <summary>The agent that wants the approval, when the Commander asked on its behalf.</summary>
        public string? AgentID { get; set; }
        /// <summary>Plan: the version. </summary>
        public int Version { get; set; }
        /// <summary>Budget: the new limit. Money: the amount.</summary>
        public double Amount { get; set; }
        /// <summary>Budget: tokens, money or agents. Money: what was bought. Site: the domain. Desktop and host code: the approval key.</summary>
        public string Subject { get; set; } = "";
        /// <summary>Money: the arguments the spend was recorded with.</summary>
        public string? ArgsJson { get; set; }
    }

    /// <summary>A pending approval gate: an agent action suspended awaiting Klives' decision (§8).</summary>
    public class StewardGate
    {
        public string GateID { get; set; } = "";
        public string StewardID { get; set; } = "";
        public string? WakeID { get; set; }
        public string? AgentID { get; set; }
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public string Rationale { get; set; } = "";
        /// <summary>Kind: "action" | "budget" | "money" — lets the UI/Discord style the card.</summary>
        public string Kind { get; set; } = "action";
        public string? ProposalJson { get; set; }
        public bool Resolved { get; set; }
        public string? Decision { get; set; }
        public string? Comment { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? ResolvedAt { get; set; }
        /// <summary>
        /// How many times Klives has commented on this gate without approving or denying it. Discussion
        /// used to release the waiting agent and then leave nothing on the gate at all, so the comment lived
        /// only in the event log and the request looked untouched.
        /// </summary>
        public int DiscussionCount { get; set; }
        public DateTime? LastDiscussedAt { get; set; }
        public List<string> DiscussionComments { get; set; } = new();
        /// <summary>
        /// Identity of the REQUEST rather than of this gate, so a second identical ask can be recognised as
        /// the same question. Without it the Commander — which never saw its own pending approvals — could
        /// open a fresh "Complete the Steward?" card next to the one still waiting.
        /// </summary>
        public string DedupeHash { get; set; } = "";
        /// <summary>What an approval sets in motion; null for a plain yes/no question and for older gates.</summary>
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public StewardGateEffect? Effect { get; set; }
        /// <summary>The agent that asked was still waiting when the answer came, and acts on it itself.</summary>
        [JsonIgnore] public bool AnsweredLive { get; set; }

        /// <summary>The work is finished and only Klives' confirmation is missing.</summary>
        [JsonIgnore] public bool IsCompletion => EffectOrLegacy?.Kind == StewardGateEffect.Complete;

        /// <summary>The effect, or for a card opened before effects were stored, what the card itself says.</summary>
        [JsonIgnore]
        public StewardGateEffect? EffectOrLegacy
        {
            get
            {
                if (Effect != null) return Effect;
                static double Number(string s) => double.TryParse(s.Replace(',', '.'), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double n) && n > 0 ? n : 0;
                switch (Kind)
                {
                    case "action" when Title == "Complete the Steward?":
                        return new StewardGateEffect { Kind = StewardGateEffect.Complete };
                    case "plan" when !string.IsNullOrWhiteSpace(ProposalJson):
                        try { return new StewardGateEffect { Kind = StewardGateEffect.Plan, Version = (int?)Newtonsoft.Json.Linq.JObject.Parse(ProposalJson)["version"] ?? 0 }; }
                        catch { return null; }
                    case "budget":
                        var limit = System.Text.RegularExpressions.Regex.Match(Title, @"^Budget increase: (tokens|money|agents) → ([\d.,]+)$");
                        return limit.Success && Number(limit.Groups[2].Value) is > 0 and var to
                            ? new StewardGateEffect { Kind = StewardGateEffect.Budget, Subject = limit.Groups[1].Value, Amount = to } : null;
                    case "money":
                        var spend = System.Text.RegularExpressions.Regex.Match(Title, @"^Approve real-money spend: \$([\d.,]+)$");
                        return spend.Success && Number(spend.Groups[1].Value) is > 0 and var usd
                            ? new StewardGateEffect { Kind = StewardGateEffect.MoneySpend, Subject = Description, Amount = usd } : null;
                    default: return null;
                }
            }
        }
    }

    /// <summary>
    /// Approval-gate machinery for Demiurge, cloned in spirit from Stratum's
    /// RegisterGateWaiter/ResolveGate: an agent opens a gate and awaits a
    /// TaskCompletionSource that either the website or Discord (P5) resolves — first responder
    /// wins. Gates are persisted so the UI can render pending ones and so an unresolved gate
    /// survives to the log; the in-memory waiter is re-established on the next wake if needed.
    /// </summary>
    public class StewardGateManager
    {
        private readonly StewardEventLogStore eventLog;
        private readonly string dir;
        private readonly Action<string> log;
        private readonly ConcurrentDictionary<string, TaskCompletionSource<GateResolution?>> waiters = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, object> locks = new(StringComparer.Ordinal);

        /// <summary>Raised when a gate opens, so a surface (Discord P5) can present it alongside the website.</summary>
        public event Action<StewardGate>? GateOpened;
        /// <summary>Raised after a persisted first-wins resolution, including resolutions of gates
        /// whose original in-memory waiter was lost in a restart.</summary>
        public event Action<StewardGate, GateResolution>? GateResolved;

        public StewardGateManager(StewardEventLogStore eventLog, Action<string> log)
        {
            this.eventLog = eventLog;
            this.log = log ?? (_ => { });
            dir = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "Gates");
            Directory.CreateDirectory(dir);
        }

        private readonly ConcurrentDictionary<string, int> pendingCounts = new(StringComparer.Ordinal);

        private object LockFor(string stewardID) => locks.GetOrAdd(stewardID, _ => new object());
        private string GatePath(string stewardID) => Path.Combine(dir, stewardID + ".gates.json");

        // Pending approvals are read by /demiurge/list and the detail page, so gate writes have to
        // invalidate those cached responses.
        private static string CacheKey(string stewardID) => "demiurge:gates:" + stewardID;

        /// <summary>
        /// Opens a gate and awaits its resolution. The calling agent's turn suspends here until
        /// Klives approves/denies/discusses (or <paramref name="ct"/> cancels the wake).
        /// </summary>
        public async Task<GateResolution> OpenGateAndWaitAsync(StewardGate gate, CancellationToken ct)
            => (await OpenGateAsync(gate, Timeout.InfiniteTimeSpan, ct))!;

        /// <summary>How long an agent waits for an answer before it goes on with other work. Long enough that an
        /// answer Klives gives straight away still continues the same thought.</summary>
        public TimeSpan AnswerGrace { get; set; } = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Opens a gate and waits <see cref="AnswerGrace"/> for the answer. Null means it is still open: the
        /// agent carries on, and <see cref="GateResolved"/> hands the answer over whenever it comes. Waiting
        /// without a limit froze the whole Commander, messages from Klives included, until one card was answered.
        /// </summary>
        public Task<GateResolution?> OpenGateAsync(StewardGate gate, CancellationToken ct) => OpenGateAsync(gate, AnswerGrace, ct);

        /// <summary>Lets every agent of a Steward stop waiting for an answer now, because Klives wrote to it. The gates stay open.</summary>
        public void ReleaseWaiters(string stewardID)
        {
            foreach (var gate in ListPending(stewardID))
                if (waiters.TryRemove(gate.GateID, out var tcs)) tcs.TrySetResult(null);
        }

        /// <summary>The open gate this agent is standing still for right now, if any.</summary>
        public StewardGate? WaitingOn(string stewardID, string agentID) =>
            waiters.IsEmpty ? null : ListPending(stewardID).FirstOrDefault(g => waiters.ContainsKey(g.GateID)
                && string.Equals(g.Effect?.AgentID ?? g.AgentID ?? "commander", agentID, StringComparison.OrdinalIgnoreCase));

        /// <summary>Closes a gate whose question no longer exists (a newer plan replaced the one it asks about).
        /// Nobody answered it, so no decision is recorded and nothing it asked for happens.</summary>
        public bool Withdraw(string stewardID, string gateID, string reason)
        {
            StewardGate? gate;
            lock (LockFor(stewardID))
            {
                var gates = LoadLocked(stewardID, forWrite: true);
                gate = gates.FirstOrDefault(g => g.GateID == gateID && !g.Resolved);
                if (gate == null) return false;
                gate.Resolved = true;
                gate.Decision = "Withdrawn";
                gate.Comment = reason;
                gate.ResolvedAt = DateTime.UtcNow;
                SaveLocked(stewardID, gates);
            }
            if (waiters.TryRemove(gateID, out var tcs)) tcs.TrySetResult(null);
            eventLog.Append(new StewardEvent
            {
                StewardID = stewardID,
                WakeID = gate.WakeID,
                AgentID = gate.AgentID,
                Type = StewardEventTypes.ApprovalResolved,
                Author = "system",
                Text = $"Withdrawn: '{gate.Title}'. {reason}",
                GateID = gateID,
            });
            try { GateWithdrawn?.Invoke(gate); } catch { }
            return true;
        }

        /// <summary>Takes back an open "Complete the Steward?" card because Klives asked for something more.
        /// The Commander asks again once that is done.</summary>
        public void WithdrawCompletion(string stewardID)
        {
            foreach (var gate in ListPending(stewardID).Where(g => g.IsCompletion))
                Withdraw(stewardID, gate.GateID, "Klives had something more to say first. Deal with that, then request completion again.");
        }

        /// <summary>Raised after a gate is withdrawn unanswered.</summary>
        public event Action<StewardGate>? GateWithdrawn;

        private async Task<GateResolution?> OpenGateAsync(StewardGate gate, TimeSpan grace, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(gate.GateID)) gate.GateID = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(gate.DedupeHash)) gate.DedupeHash = ComputeDedupeHash(gate.Kind, gate.Title, gate.Description);
            var tcs = new TaskCompletionSource<GateResolution?>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters[gate.GateID] = tcs;
            try { Persist(gate); }
            catch
            {
                waiters.TryRemove(gate.GateID, out _);
                throw;
            }

            eventLog.Append(new StewardEvent
            {
                StewardID = gate.StewardID,
                WakeID = gate.WakeID,
                AgentID = gate.AgentID,
                Type = StewardEventTypes.ApprovalRequested,
                Author = "commander",
                Text = $"{gate.Title}: {gate.Description}",
                GateID = gate.GateID,
                PayloadJson = gate.ProposalJson,
            });

            using var reg = ct.Register(() =>
            {
                waiters.TryRemove(gate.GateID, out _);
                tcs.TrySetCanceled(ct);
            });
            try { GateOpened?.Invoke(gate); } catch { /* surfaces must not break the gate */ }
            if (grace == Timeout.InfiniteTimeSpan) return await tcs.Task;
            using var graceOver = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (await Task.WhenAny(tcs.Task, Task.Delay(grace, graceOver.Token)) != tcs.Task
                && !ct.IsCancellationRequested
                && waiters.TryRemove(gate.GateID, out _)) // whoever removes the waiter owns the answer
                return null;
            graceOver.Cancel();
            return await tcs.Task;
        }

        /// <summary>Resolves a pending gate (called from the website route or Discord bridge). First wins.</summary>
        public bool ResolveGate(string stewardID, string gateID, GateResolution resolution)
        {
            if (resolution.Decision == GateDecision.Discuss) return false;

            StewardGate? gate;
            lock (LockFor(stewardID))
            {
                var gates = LoadLocked(stewardID, forWrite: true);
                gate = gates.FirstOrDefault(g => g.GateID == gateID);
                if (gate == null || gate.Resolved) return false;
                gate.Resolved = true;
                gate.Decision = resolution.Decision.ToString();
                gate.Comment = resolution.Comment;
                gate.ResolvedAt = DateTime.UtcNow;
                SaveLocked(stewardID, gates);
            }

            eventLog.Append(new StewardEvent
            {
                StewardID = gate.StewardID,
                WakeID = gate.WakeID,
                AgentID = gate.AgentID,
                Type = StewardEventTypes.ApprovalResolved,
                Author = "klives",
                Text = $"{resolution.Decision}: {resolution.Comment}",
                GateID = gate.GateID,
            });

            gate.AnsweredLive = waiters.TryRemove(gateID, out var tcs) && tcs.TrySetResult(resolution);
            try { GateResolved?.Invoke(gate, resolution); }
            catch (Exception ex) { log($"StewardGateManager: the answer to '{gate.Title}' of {stewardID} was saved but not acted on: {ex.Message}"); }
            return true;
        }

        /// <summary>Releases a live agent to discuss without resolving the persisted approval.
        /// The consequential action remains blocked; a later Approve/Deny is still first-wins.</summary>
        public bool BeginDiscussion(string stewardID, string gateID, string comment)
        {
            StewardGate? gate;
            lock (LockFor(stewardID))
            {
                var gates = LoadLocked(stewardID, forWrite: true);
                gate = gates.FirstOrDefault(g => g.GateID == gateID && !g.Resolved);
                if (gate == null) return false;
                // Persist the discussion. It used to be released to the waiting agent and then dropped, so
                // an unresolved-but-discussed gate was indistinguishable from an untouched one and Klives'
                // comment survived only as a log line that scrolled out of the seed.
                gate.DiscussionCount++;
                gate.LastDiscussedAt = DateTime.UtcNow;
                if (!string.IsNullOrWhiteSpace(comment))
                {
                    gate.DiscussionComments.Add(comment.Trim());
                    if (gate.DiscussionComments.Count > MaxDiscussionComments)
                        gate.DiscussionComments.RemoveAt(0);
                }
                SaveLocked(stewardID, gates);
            }
            var resolution = new GateResolution(GateDecision.Discuss, comment, "klives");
            if (waiters.TryRemove(gateID, out var tcs)) tcs.TrySetResult(resolution);
            eventLog.Append(new StewardEvent
            {
                StewardID = stewardID,
                WakeID = gate.WakeID,
                AgentID = gate.AgentID,
                Type = StewardEventTypes.KlivesMessage,
                Author = "klives",
                Text = $"Discussion requested for approval '{gate.Title}': {comment}",
                GateID = gateID,
            });
            // Resting on this card would leave what he said undone.
            if (gate.IsCompletion) WithdrawCompletion(stewardID);
            return true;
        }

        /// <summary>How many of Klives' comments on one gate are kept.</summary>
        private const int MaxDiscussionComments = 6;

        /// <summary>How many recently resolved approvals the wake seed recalls.</summary>
        private const int SeededResolvedGates = 4;
        private const int SeededRefusals = 10;
        private static readonly TimeSpan RefusalsRemembered = TimeSpan.FromDays(60);

        /// <summary>
        /// Identity of the request being asked, so the same question opens one gate rather than several.
        /// Normalised on kind + title + description, since those are what Klives actually reads on the card.
        /// </summary>
        public static string ComputeDedupeHash(string? kind, string? title, string? description)
        {
            string normalized = string.Join("", new[] { kind, title, description }
                .Select(x => System.Text.RegularExpressions.Regex.Replace(x ?? "", @"\s+", " ").Trim().ToLowerInvariant()));
            return Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16].ToLowerInvariant();
        }

        /// <summary>
        /// An unresolved gate asking the same thing, if one exists. Callers use this to answer "you already
        /// asked" instead of opening a duplicate card.
        /// </summary>
        public StewardGate? TryFindOpenDuplicate(string stewardID, string dedupeHash)
        {
            if (string.IsNullOrWhiteSpace(dedupeHash)) return null;
            lock (LockFor(stewardID))
            {
                return LoadLocked(stewardID).FirstOrDefault(g => !g.Resolved
                    && string.Equals(g.DedupeHash, dedupeHash, StringComparison.OrdinalIgnoreCase));
            }
        }

        /// <summary>
        /// Pending and recently resolved approvals for the wake seed. The Commander previously had no view of
        /// its own approval state at all: a request it had already made, and a decision Klives had already
        /// given, were both only event-log lines that aged out of the recent window.
        /// </summary>
        public string DescribeForWake(string stewardID, DateTime? nowUtc = null)
        {
            DateTime now = nowUtc ?? DateTime.UtcNow;
            List<StewardGate> gates;
            lock (LockFor(stewardID)) gates = LoadLocked(stewardID);
            if (gates.Count == 0) return "";

            var sb = new StringBuilder();
            foreach (var gate in gates.Where(g => !g.Resolved).OrderBy(g => g.CreatedAt))
            {
                // Absolute stamps throughout this block: it is seeded high in every wake, so a
                // recomputed relative age would change its bytes on every wake and cost a re-prefill
                // of the whole seed behind it even when no approval had moved. The agent reads
                // staleness off the seed's 'Now:' line. See PromptPrefixStability.
                sb.AppendLine($"PENDING: \"{gate.Title}\" ({gate.Kind}) opened {TemporalFormat.StampMinute(gate.CreatedAt)}" +
                    (gate.DiscussionCount > 0
                        ? $"; Klives has commented {gate.DiscussionCount}× without deciding: \"{string.Join("\" / \"", gate.DiscussionComments.TakeLast(2))}\""
                        : "; no response from Klives yet"));
                sb.AppendLine("  → Do NOT re-open this request. Address his comment, or work another step and use reply_to_klives.");
            }
            var recent = gates.Where(g => g.Resolved).OrderByDescending(g => g.ResolvedAt ?? g.CreatedAt).ToList();
            foreach (var gate in recent.Take(SeededResolvedGates))
            {
                sb.AppendLine($"RESOLVED: \"{gate.Title}\" — {gate.Decision} {TemporalFormat.StampMinute(gate.ResolvedAt ?? gate.CreatedAt)}" +
                    (string.IsNullOrWhiteSpace(gate.Comment) ? "" : $": \"{gate.Comment}\""));
            }
            // What he agreed to is done and forgotten. What he refused stays refused, and four approvals later nothing
            // said so any more.
            foreach (var gate in recent.Skip(SeededResolvedGates)
                .Where(g => g.Decision == nameof(GateDecision.Deny) && now - (g.ResolvedAt ?? g.CreatedAt) < RefusalsRemembered)
                .DistinctBy(g => g.Title, StringComparer.OrdinalIgnoreCase).Take(SeededRefusals))
            {
                sb.AppendLine($"KLIVES SAID NO: \"{gate.Title}\" on {TemporalFormat.StampMinute(gate.ResolvedAt ?? gate.CreatedAt)}" +
                    (string.IsNullOrWhiteSpace(gate.Comment) ? "" : $": \"{gate.Comment}\"") + ". That stands until he says otherwise.");
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>Read the persisted decision time, including the interval after the pending
        /// flag is cleared but before its event/continuation is published. Approval wait time
        /// must not become apparent execution silence as soon as Klives answers.</summary>
        public DateTime? LastResolutionAt(string stewardID, string? agentID = null)
        {
            lock (LockFor(stewardID))
                return LoadLocked(stewardID)
                    .Where(g => g.Resolved && (agentID == null || g.AgentID == agentID))
                    .Select(g => g.ResolvedAt).Max();
        }

        public List<StewardGate> ListPending(string stewardID)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            lock (LockFor(stewardID))
            {
                var pending = LoadLocked(stewardID).Where(g => !g.Resolved).ToList();
                pendingCounts[stewardID] = pending.Count;
                return pending;
            }
        }

        /// <summary>How many approvals are waiting on Klives, served from memory. The fleet list
        /// shows only the number, and asking for it must not mean parsing every Steward's gate
        /// file on every refresh.</summary>
        public int CountPending(string stewardID)
        {
            CacheDeps.NoteRead(CacheKey(stewardID));
            if (pendingCounts.TryGetValue(stewardID, out int cached)) return cached;
            return ListPending(stewardID).Count;
        }

        private void Persist(StewardGate gate)
        {
            lock (LockFor(gate.StewardID))
            {
                var gates = LoadLocked(gate.StewardID, forWrite: true);
                gates.RemoveAll(g => g.GateID == gate.GateID);
                gates.Add(gate);
                SaveLocked(gate.StewardID, gates);
            }
        }

        /// <summary>
        /// A damaged gate file is restored from its backup (or started again when there is none), so
        /// approvals and completion never wait for a repair by hand. A file that is only locked reads as
        /// empty, but writers are refused: persisting that empty list would drop every pending approval.
        /// </summary>
        private List<StewardGate> LoadLocked(string stewardID, bool forWrite = false)
        {
            string path = GatePath(stewardID);
            if (!StewardDurableFile.Exists(path)) return new();
            try
            {
                var gates = StewardDurableFile.LoadOrRecover(path, "StewardGateManager", log, out string? recovered,
                    startOver: () => (new List<StewardGate>(), "it was started again empty: approvals that were still waiting must be asked for again if they are still needed, and answers Klives already gave are in the event log"));
                if (recovered != null)
                {
                    pendingCounts[stewardID] = gates.Count(g => !g.Resolved);
                    CacheDeps.Bump(CacheKey(stewardID));
                    StewardDurableFile.ReportRecovery(eventLog, stewardID, "This Steward's approvals file " + recovered, log);
                }
                foreach (var gate in gates)
                {
                    gate.DiscussionComments ??= new();
                    // Backfill for gates written before dedupe existed, so an already-pending request from
                    // an older build still suppresses a duplicate ask.
                    if (string.IsNullOrWhiteSpace(gate.DedupeHash))
                        gate.DedupeHash = ComputeDedupeHash(gate.Kind, gate.Title, gate.Description);
                }
                return gates;
            }
            catch (Exception ex)
            {
                StewardDurableFile.LogRefusal(path, "StewardGateManager", ex, log);
                if (forWrite)
                    throw new InvalidOperationException(
                        $"This Steward's approvals could not be read just now ({ex.Message}); no approval was changed. Try again shortly.", ex);
                return new();
            }
        }

        /// <summary>Resolved approvals older than this are dropped on the next write; the wake seed
        /// recalls only the last few, and the event log keeps the full record.</summary>
        private static readonly TimeSpan ResolvedGateRetention = TimeSpan.FromDays(30);

        private void SaveLocked(string stewardID, List<StewardGate> gates)
        {
            string path = GatePath(stewardID);
            DateTime cutoff = DateTime.UtcNow - ResolvedGateRetention;
            var keepResolved = gates.Where(g => g.Resolved)
                .OrderByDescending(g => g.ResolvedAt ?? g.CreatedAt).Take(SeededResolvedGates)
                .ToHashSet();
            gates.RemoveAll(g => g.Resolved && (g.ResolvedAt ?? g.CreatedAt) < cutoff && !keepResolved.Contains(g));
            StewardDurableFile.WriteAllText(path, JsonConvert.SerializeObject(gates, Formatting.Indented), keepBackup: true);
            // Single write chokepoint: opening and resolving both land here, so the count and the
            // cached responses that show it are refreshed together.
            pendingCounts[stewardID] = gates.Count(g => !g.Resolved);
            CacheDeps.Bump(CacheKey(stewardID));
        }
    }
}
