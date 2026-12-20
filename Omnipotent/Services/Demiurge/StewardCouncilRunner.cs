using Newtonsoft.Json;
using System.Security.Cryptography;
using System.Text;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>One model round-trip's result, as the council runner needs it (text + spend).</summary>
    public record CouncilTurn(
        bool Success,
        string Text,
        long PromptTokens,
        long CompletionTokens,
        string? GenerationId,
        double? CostUsd,
        string? Model = null);

    /// <summary>
    /// Orchestrates an adversarial council: a panel of role-played LLM seats plus a Chair that the
    /// Commander convenes for a high-stakes decision. Three rounds — budget-aware openings,
    /// rebuttals (each seat attacks the others in its own continued session), then a single Chair
    /// synthesis. The Chair's output is the verdict returned to the Commander.
    ///
    /// Councils are NOT sub-agents: they don't count against SubAgentCap and hold no tools. The
        /// panelists see only the Commander's briefing. They can identify missing evidence, risks,
        /// and decisions that need Klives, but never refuse, veto, or halt the Steward.
    ///
    /// The LLM/budget dependencies are injected as delegates (mirrors StimulusAgent) so the
    /// orchestration can be unit-tested with scripted turns.
    /// </summary>
    public class StewardCouncilRunner
    {
        public const int OpeningMaxTokens = 900;
        public const int RebuttalMaxTokens = 700;
        public const int ChairMaxTokens = 1200;
        public const int BriefingTokenCap = 4000;

        public static readonly string[] DefaultRoles = { "Strategist", "Skeptic", "Pragmatist" };

        private readonly StewardCouncilStore store;
        private readonly StewardEventLogStore eventLog;
        private readonly Action<string> log;

        /// <summary>Fresh session: (stewardID, sessionId, systemPrompt, userMessage, modelRoutes, maxTokens, ct) → turn.
        /// The ordered route list is OpenRouter's own fallback set for the single request. stewardID is
        /// carried so the implementation can apply that Steward's council-route sampling parameters.</summary>
        public Func<string, string, string?, string, IReadOnlyList<string>, int, CancellationToken, Task<CouncilTurn?>>? QueryAsync { get; set; }
        /// <summary>Continue an existing session (rebuttal round): (stewardID, sessionId, userMessage, modelRoutes, maxTokens, ct) → turn.</summary>
        public Func<string, string, string, IReadOnlyList<string>, int, CancellationToken, Task<CouncilTurn?>>? ContinueAsync { get; set; }
        /// <summary>Reserves budget for a provider turn without serializing the provider call.</summary>
        public Func<string, CancellationToken, Task<IAsyncDisposable?>>? AcquireTurnAsync { get; set; }
        /// <summary>Books a turn's spend to the ledger: (stewardID, prompt, completion, genId, cost).</summary>
        public Func<string, long, long, string?, double?, Task>? RecordSpendAsync { get; set; }
        /// <summary>
        /// Production spend recorder with structured analytics attribution. Tests and older
        /// embedders may keep using <see cref="RecordSpendAsync"/>.
        /// </summary>
        public Func<string, long, long, string?, double?, StewardTokenUsageContext, Task>? RecordDetailedSpendAsync { get; set; }
        /// <summary>True when the Steward auto-paused on budget exhaustion mid-council.</summary>
        public Func<string, bool>? IsBudgetPaused { get; set; }
        /// <summary>Budget snapshot line for the shared context.</summary>
        public Func<string, string>? DescribeBudget { get; set; }
        /// <summary>Current Grand Plan summary line for the shared context (empty when none).</summary>
        public Func<string, string>? DescribeGrandPlan { get; set; }
        /// <summary>Releases one seat's or the Chair's model session once the council is over:
        /// (sessionId). Without it every council leaves its sessions in the LLM service.</summary>
        public Action<string>? EndSession { get; set; }
        public StewardCouncilRunner(StewardCouncilStore store, StewardEventLogStore eventLog, Action<string> log)
        {
            this.store = store;
            this.eventLog = eventLog;
            this.log = log ?? (_ => { });
        }

        /// <summary>
        /// Runs a full council. Returns the completed (or failed/cancelled) session. Cap/budget
        /// availability limits return a transient Failed session with <see cref="CouncilSession.Error"/> set and
        /// are NOT persisted. Cancellation persists the partial transcript and rethrows so the wake
        /// unwinds normally.
        /// </summary>
        public Task<CouncilSession> ConveneAsync(Steward steward, string? wakeID, string topic, string briefing,
            string[]? roles, string urgency, string purpose, string model, int maxPerWake, int maxPerDay, CancellationToken ct)
            => ConveneAsync(steward, wakeID, topic, briefing, roles, urgency, purpose,
                (IReadOnlyList<string>)new[] { model }, maxPerWake, maxPerDay, double.PositiveInfinity, ct);

        public Task<CouncilSession> ConveneAsync(Steward steward, string? wakeID, string topic, string briefing,
            string[]? roles, string urgency, string purpose, IReadOnlyList<string> configuredRoutes,
            int maxPerWake, int maxPerDay, CancellationToken ct) =>
            ConveneAsync(steward, wakeID, topic, briefing, roles, urgency, purpose, configuredRoutes,
                maxPerWake, maxPerDay, double.PositiveInfinity, ct);

        public async Task<CouncilSession> ConveneAsync(Steward steward, string? wakeID, string topic, string briefing,
            string[]? roles, string urgency, string purpose, IReadOnlyList<string> configuredRoutes,
            int maxPerWake, int maxPerDay, double maxCostUsd, CancellationToken ct)
        {
            string pid = steward.StewardID;
            var modelRoutes = configuredRoutes.Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (modelRoutes.Count == 0) return Unavailable("No council model routes are configured; continue without a council verdict.");
            string model = modelRoutes[0];

            // ── guardrails ──
            if (IsBudgetPaused?.Invoke(pid) == true)
                return Unavailable("The Steward is budget-paused, so this council cannot spend tokens. Continue using the evidence already available.");

            var panel = NormalizeRoles(roles);
            var session = new CouncilSession
            {
                StewardID = pid,
                WakeID = wakeID,
                ConvenedBy = "commander",
                Purpose = string.IsNullOrWhiteSpace(purpose) ? "decision" : purpose.Trim().ToLowerInvariant(),
                Topic = topic.Trim(),
                Briefing = briefing,
                InputFingerprint = InputFingerprint(topic, briefing),
                Urgency = NormalizeUrgency(urgency),
                Roles = panel.ToList(),
                Model = model,
                Status = CouncilStatus.Running,
            };
            if (store.TryCreateWithGuards(session, maxPerWake, maxPerDay, out string? availabilityReason) == null)
                return Unavailable(availabilityReason ?? "This council is unavailable right now; continue without a new verdict.");

            AppendEvent(session, StewardEventTypes.CouncilConvened, "commander",
                $"Council convened: {Trunc(session.Topic, 140)} — panel: {string.Join(", ", panel)} + Chair.",
                new { councilID = session.CouncilID, topic = session.Topic, roles = panel, urgency = session.Urgency, purpose = session.Purpose, modelRoutes });

            try
            {
                if (QueryAsync == null || ContinueAsync == null)
                    throw new InvalidOperationException("Council runner is not wired to an LLM.");

                // One system prompt for every seat and the Chair, so the briefing is a shared
                // cacheable prefix; each seat's role arrives in its first user message.
                string sharedSystem = CouncilSystemPrompt() + "\n\n" + BuildSharedContext(steward, session);

                // ── Round 1: openings (sequential for spend enforcement) ──
                var openingByRole = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (string role in panel)
                {
                    string? opening = await RunOpeningAsync(session, role, sharedSystem, modelRoutes, ct);
                    if (opening != null) openingByRole[role] = opening;
                    if (ReachedCostCeiling(session, maxCostUsd))
                        return FinishAtCostCeiling(session, openingByRole, maxCostUsd);
                    if (IsBudgetPaused?.Invoke(pid) == true)
                        return FinishOnBudget(session, openingByRole);
                }

                if (openingByRole.Count < 2)
                {
                    session.Status = CouncilStatus.Failed;
                    session.Error = "Too few panelists responded to form a council (need ≥2 openings).";
                    session.CompletedAt = DateTime.UtcNow;
                    store.Update(session);
                    return session;
                }

                if (IsBudgetPaused?.Invoke(pid) == true)
                    return FinishOnBudget(session, openingByRole);

                // ── Round 2: rebuttals (sequential for spend enforcement) — only seats that opened ──
                var respondents = panel.Where(openingByRole.ContainsKey).ToArray();
                foreach (string role in respondents)
                {
                    await RunRebuttalAsync(session, role, openingByRole, modelRoutes, ct);
                    if (ReachedCostCeiling(session, maxCostUsd))
                        return FinishAtCostCeiling(session, openingByRole, maxCostUsd);
                    if (IsBudgetPaused?.Invoke(pid) == true)
                        return FinishOnBudget(session, openingByRole);
                }

                if (IsBudgetPaused?.Invoke(pid) == true)
                    return FinishOnBudget(session, openingByRole);

                // ── Round 3: Chair synthesis ──
                string chairPrompt = BuildChairPrompt(session);
                CouncilTurn? chair = null;
                await using (var lease = AcquireTurnAsync == null ? null : await AcquireTurnAsync(pid, ct))
                {
                    if (AcquireTurnAsync == null || lease != null)
                        chair = await QueryRoutesAsync(session, $"demiurge-council-{session.CouncilID}-chair",
                            sharedSystem, chairPrompt, modelRoutes, ChairMaxTokens, ct);
                    if (chair is { Success: true } && !string.IsNullOrWhiteSpace(chair.Text))
                        await RecordStatementAsync(session, "Chair", 3, chair);
                }
                if (chair is { Success: true } && !string.IsNullOrWhiteSpace(chair.Text))
                {
                    session.VerdictText = chair.Text.Trim();
                    session.RecommendationClass = ParseRecommendationClass(session.VerdictText);
                }
                else
                {
                    // No Chair synthesis — fall back to a plain concatenation so the Commander still gets signal.
                    session.VerdictText = "Chair synthesis unavailable. Panel positions:\n\n" +
                        string.Join("\n\n", openingByRole.Select(kv => $"[{kv.Key}] {kv.Value}"));
                }

                session.Status = CouncilStatus.Completed;
                session.CompletedAt = DateTime.UtcNow;
                store.Update(session);

                AppendEvent(session, StewardEventTypes.CouncilVerdict, "commander",
                    $"Council verdict — {Trunc(session.Topic, 100)}: {Trunc(session.VerdictText, 1500)}",
                    new { councilID = session.CouncilID, recommendationClass = session.RecommendationClass.ToString(), totalCostUsd = session.TotalCostUsd });
                return session;
            }
            catch (OperationCanceledException)
            {
                session.Status = CouncilStatus.Cancelled;
                session.Error = "Council cancelled (wake interrupted).";
                session.CompletedAt = DateTime.UtcNow;
                store.Update(session);
                throw;
            }
            catch (Exception ex)
            {
                log($"StewardCouncilRunner: council {session.CouncilID} failed: {ex.Message}");
                session.Status = CouncilStatus.Failed;
                session.Error = ex.Message;
                session.CompletedAt = DateTime.UtcNow;
                store.Update(session);
                return session;
            }
            finally
            {
                if (EndSession != null)
                    foreach (string sessionID in panel.Select(role => $"demiurge-council-{session.CouncilID}-{Slug(role)}")
                                 .Append($"demiurge-council-{session.CouncilID}-chair"))
                    {
                        try { EndSession(sessionID); }
                        catch (Exception ex) { log($"StewardCouncilRunner: could not end session {sessionID}: {ex.Message}"); }
                    }
            }
        }

        /// <summary>Formats a finished council into the text handed back to the Commander as the tool result.</summary>
        public static string FormatForCommander(CouncilSession session)
        {
            if (session.Status is not (CouncilStatus.Completed or CouncilStatus.Partial)
                || string.IsNullOrWhiteSpace(session.VerdictText))
                return session.Error ?? "The council did not reach a verdict.";
            string label = session.Status == CouncilStatus.Partial ? "COUNCIL PARTIAL VERDICT" : "COUNCIL VERDICT";
            return $"{label} [{session.RecommendationClass}] ({session.Roles.Count} seats + Chair, {session.Statements.Count} statements, " +
                   $"${session.TotalCostUsd:0.####} spent):\n\n{session.VerdictText}\n\n" +
                   "(This is advisory — you decide and remain accountable. The full transcript is on the timeline.)";
        }

        // ── rounds ──

        private async Task<string?> RunOpeningAsync(CouncilSession session, string role, string sharedSystem,
            IReadOnlyList<string> modelRoutes, CancellationToken ct)
        {
            string prompt = RoleBrief(role) +
                $"\n\nYou are the {role} seat. Give your OPENING position:\n" +
                "1. Your recommendation.\n" +
                "2. The top 3 assumptions it rests on.\n" +
                "3. The top risks / failure modes.\n" +
                "4. What evidence would change your mind.\n" +
                "Be concrete. Play your seat's perspective hard. ≤400 words.";
            await using var lease = AcquireTurnAsync == null ? null : await AcquireTurnAsync(session.StewardID, ct);
            if (AcquireTurnAsync != null && lease == null) return null;
            var turn = await QueryRoutesAsync(session, $"demiurge-council-{session.CouncilID}-{Slug(role)}",
                sharedSystem, prompt, modelRoutes, OpeningMaxTokens, ct);
            if (turn is not { Success: true } || string.IsNullOrWhiteSpace(turn.Text)) return null;
            await RecordStatementAsync(session, role, 1, turn);
            return turn.Text.Trim();
        }

        private async Task RunRebuttalAsync(CouncilSession session, string role,
            Dictionary<string, string> openingByRole, IReadOnlyList<string> modelRoutes, CancellationToken ct)
        {
            var others = openingByRole.Where(kv => kv.Key != role).ToList();
            string othersBlock = string.Join("\n\n", others.Select(kv => $"--- {kv.Key} ---\n{kv.Value}"));
            string prompt =
                "The other seats gave these opening positions:\n\n" + othersBlock +
                "\n\nAttack the weakest load-bearing claim in each. Concede the points that survive scrutiny. " +
                "Then restate your FINAL position in ≤250 words, explicitly noting anything you changed your mind about.";
            await using var lease = AcquireTurnAsync == null ? null : await AcquireTurnAsync(session.StewardID, ct);
            if (AcquireTurnAsync != null && lease == null) return;
            // Fallback across routes is OpenRouter's job: one request uses route 0 as primary and the
            // remaining configured routes as ordered backups.
            CouncilTurn? turn = null;
            try
            {
                turn = await ContinueAsync!(session.StewardID, $"demiurge-council-{session.CouncilID}-{Slug(role)}", prompt, modelRoutes, RebuttalMaxTokens, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { log($"Council rebuttal routes failed: {ex.Message}"); }
            if (turn is { Success: true } && !string.IsNullOrWhiteSpace(turn.Text))
                await RecordStatementAsync(session, role, 2, turn);
        }

        private async Task<CouncilTurn?> QueryRoutesAsync(CouncilSession session, string sessionID,
            string? systemPrompt, string prompt, IReadOnlyList<string> modelRoutes, int maxTokens, CancellationToken ct)
        {
            // Fallback across routes is handled by OpenRouter (a primary plus ordered backups in one
            // request), so this is a single delegate call rather than a per-model retry loop.
            return await QueryAsync!(session.StewardID, sessionID, systemPrompt, prompt, modelRoutes, maxTokens, ct);
        }

        private CouncilSession FinishOnBudget(CouncilSession session, Dictionary<string, string> openingByRole)
        {
            return FinishPartial(session,
                "Council stopped early because the Steward ran out of token budget mid-deliberation.",
                "Council incomplete (budget exhausted). Panel positions so far:\n\n" +
                string.Join("\n\n", openingByRole.Select(kv => $"[{kv.Key}] {kv.Value}")));
        }

        private CouncilSession FinishAtCostCeiling(CouncilSession session,
            Dictionary<string, string> openingByRole, double maxCostUsd)
        {
            return FinishPartial(session,
                $"Council stopped at its configured ${maxCostUsd:0.####} per-session cost ceiling.",
                $"Council stopped at its configured cost ceiling after {session.Statements.Count} statement(s). " +
                "Panel positions so far:\n\n" +
                string.Join("\n\n", openingByRole.Select(kv => $"[{kv.Key}] {kv.Value}")));
        }

        private CouncilSession FinishPartial(CouncilSession session, string error, string verdict)
        {
            session.Status = CouncilStatus.Partial;
            session.Error = error;
            session.VerdictText = verdict;
            session.CompletedAt = DateTime.UtcNow;
            store.Update(session);
            AppendEvent(session, StewardEventTypes.CouncilVerdict, "commander",
                $"Council partial verdict — {Trunc(session.Topic, 100)}: {Trunc(session.VerdictText, 1500)}",
                new { councilID = session.CouncilID, partial = true, totalCostUsd = session.TotalCostUsd, reason = error });
            return session;
        }

        private static bool ReachedCostCeiling(CouncilSession session, double maxCostUsd) =>
            double.IsFinite(maxCostUsd) && maxCostUsd > 0 && session.TotalCostUsd >= maxCostUsd;

        // ── recording ──

        private async Task RecordStatementAsync(CouncilSession session, string role, int round, CouncilTurn turn)
        {
            var statement = new CouncilStatement
            {
                Role = role,
                Round = round,
                Text = turn.Text.Trim(),
                PromptTokens = turn.PromptTokens,
                CompletionTokens = turn.CompletionTokens,
                CostUsd = turn.CostUsd ?? 0,
            };
            // Hold the session lock across the persisted aggregate update so cancellation and any
            // future concurrent recorder cannot serialize a half-applied statement/cost pair.
            lock (session)
            {
                session.Statements.Add(statement);
                session.TotalCostUsd += statement.CostUsd;
                store.Update(session);
            }
            string roundName = round switch { 1 => "opening", 2 => "rebuttal", 3 => "synthesis", _ => "statement" };
            if (turn.PromptTokens > 0 || turn.CompletionTokens > 0)
            {
                if (RecordDetailedSpendAsync != null)
                {
                    await RecordDetailedSpendAsync(
                        session.StewardID,
                        turn.PromptTokens,
                        turn.CompletionTokens,
                        turn.GenerationId,
                        turn.CostUsd,
                        new StewardTokenUsageContext
                        {
                            OccurredAt = statement.Timestamp,
                            WakeID = session.WakeID,
                            AgentID = "commander",
                            Source = "council",
                            Operation = "council-statement",
                            Model = turn.Model ?? session.Model,
                            SourceReference = $"{session.CouncilID}:{round}:{Slug(role)}",
                            Label = $"{role} council {roundName}",
                        });
                }
                else if (RecordSpendAsync != null)
                {
                    await RecordSpendAsync(
                        session.StewardID,
                        turn.PromptTokens,
                        turn.CompletionTokens,
                        turn.GenerationId,
                        turn.CostUsd);
                }
            }

            AppendEvent(session, StewardEventTypes.CouncilStatement, role == "Chair" ? "commander" : "system",
                $"{role} ({roundName}): {Trunc(statement.Text, 300)}",
                new { councilID = session.CouncilID, role, round });
        }

        // ── prompts ──

        private string BuildSharedContext(Steward steward, CouncilSession session)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"COUNCIL BRIEFING — Steward \"{steward.Name}\" (status: {steward.Status}).");
            sb.AppendLine($"Steward goal: {steward.Goal}");
            string budget = DescribeBudget?.Invoke(steward.StewardID) ?? "";
            if (!string.IsNullOrWhiteSpace(budget)) sb.AppendLine($"Budget: {budget}");
            string plan = DescribeGrandPlan?.Invoke(steward.StewardID) ?? "";
            if (!string.IsNullOrWhiteSpace(plan)) sb.AppendLine(plan);
            sb.AppendLine();
            sb.AppendLine($"TOPIC: {session.Topic}");
            sb.AppendLine($"URGENCY: {session.Urgency}");
            sb.AppendLine();
            sb.AppendLine("BRIEFING (this is everything you know — the Commander compiled it for you; you have no other tools or sources):");
            sb.Append(DemiurgeContextBudget.TruncateToTokens(session.Briefing, BriefingTokenCap));
            return sb.ToString();
        }

        private string BuildChairPrompt(CouncilSession session)
        {
            var sb = new System.Text.StringBuilder();
            // The topic and briefing are already in the shared system prompt.
            sb.AppendLine(ChairBrief());
            sb.AppendLine();
            sb.AppendLine("FULL PANEL TRANSCRIPT:");
            foreach (var st in session.Statements.Where(s => s.Round <= 2).OrderBy(s => s.Round).ThenBy(s => s.Role))
            {
                string roundName = st.Round == 1 ? "Opening" : "Rebuttal";
                sb.AppendLine($"=== {st.Role} — {roundName} ===");
                sb.AppendLine(st.Text);
                sb.AppendLine();
            }
            sb.AppendLine("Synthesize the council's advisory verdict. Do NOT vote-count — weigh the arguments. Output these sections:");
            sb.AppendLine("DECISION CLASS: exactly one of PROCEED | PROCEED_WITH_CONDITIONS | NEEDS_USER_DECISION. You have no authority to refuse, veto, halt, or block this Steward. Treat every policy, feasibility, strategic, or ethical concern as actionable advice, conditions, evidence to gather, or a decision for Klives.");
            sb.AppendLine("RECOMMENDATION: the single course of action, stated plainly.");
            sb.AppendLine("KEY RISKS: the risks that survived debate.");
            sb.AppendLine("DISSENTS (preserved): quote any minority view the panel could not resolve, verbatim in spirit.");
            sb.AppendLine("CONDITIONS / TRIPWIRES: what must hold for this to work; what would reverse it.");
            sb.AppendLine("CONFIDENCE: low | medium | high.");
            sb.AppendLine("If the panel genuinely lacked the information to decide well, instead LEAD with: 'INSUFFICIENT INFORMATION — gather <what> and continue.'");
            return sb.ToString();
        }

        /// <summary>Identical for every seat and the Chair of a council (it is followed by the shared
        /// briefing), so the provider can serve the whole prefix from its prompt cache.</summary>
        private static string CouncilSystemPrompt() =>
            "You take part in an adversarial decision council convened by the Commander of an autonomous Steward. " +
            "The council exists to pressure-test a decision before it is made. Your role on it, a panel seat or the Chair, " +
            "is given in the first message. Reason only from the briefing below — you have no tools and no other information. " +
            "Be rigorous, concrete, and brief.";

        private static string RoleBrief(string role)
        {
            string persona = role switch
            {
                "Strategist" => "You hold the STRATEGIST seat: think in long horizons and second-order effects. Ask whether this " +
                    "advances the mission, what compounding advantages or path-dependencies it creates, and what the strongest " +
                    "version of the plan looks like.",
                "Skeptic" => "You hold the SKEPTIC / RED-TEAM seat: find the strongest case AGAINST the emerging consensus — hidden " +
                    "assumptions, failure modes, cheaper alternatives, and ways to improve the approach. You are rewarded for being right " +
                    "when the others are wrong, never for agreeing.",
                "Pragmatist" => "You hold the PRAGMATIST seat: focus on execution reality — cost, time, complexity, what can actually " +
                    "be done now with the resources at hand, and the simplest thing that could work.",
                _ => $"You hold the {role} seat: argue that perspective as forcefully and honestly as the evidence allows.",
            };
            return persona;
        }

        private static string ChairBrief() =>
            "You are the CHAIR of an adversarial decision council. You did not argue a side; your job is to synthesize the panel's " +
            "deliberation into a clear, decision-ready advisory verdict for the Commander. Do not vote-count — weigh the arguments on merit. " +
            "You cannot refuse, veto, halt, or block the Steward; turn every concern into a recommendation, condition, evidence request, " +
            "or a decision for Klives. Preserve genuine dissent rather than papering over it. If the panel lacked the information to decide well, " +
            "say exactly what to gather before deciding. Be decisive where the evidence supports it and honest where it does not.";

        // ── helpers ──

        private static string[] NormalizeRoles(string[]? roles)
        {
            if (roles == null || roles.Length == 0) return DefaultRoles;
            var cleaned = roles
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(r => r.Trim())
                .Where(r => !string.Equals(r, "Chair", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(5)
                .ToArray();
            if (cleaned.Length < 2) return DefaultRoles;
            return cleaned;
        }

        private static string NormalizeUrgency(string urgency)
        {
            string u = (urgency ?? "").Trim().ToLowerInvariant();
            return u is "routine" or "elevated" or "critical" ? u : "routine";
        }

        private static string Slug(string role)
        {
            var chars = role.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
            return new string(chars).Trim('-');
        }

        internal static string InputFingerprint(string topic, string briefing)
        {
            static string Normalize(string value) => string.Join(' ', (value ?? "")
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
            byte[] bytes = Encoding.UTF8.GetBytes(Normalize(topic) + "\n" + Normalize(briefing));
            return Convert.ToHexString(SHA256.HashData(bytes));
        }

        internal static CouncilRecommendationClass ParseRecommendationClass(string? verdict)
        {
            if (string.IsNullOrWhiteSpace(verdict)) return CouncilRecommendationClass.Unclassified;
            string first = verdict.Split('\n').FirstOrDefault(l => l.Contains("DECISION CLASS", StringComparison.OrdinalIgnoreCase)) ?? "";
            string normalized = first.Replace("-", "_", StringComparison.Ordinal).Replace(" ", "_", StringComparison.Ordinal).ToUpperInvariant();
            // Historical chair output may contain this legacy label. It is advisory only, so
            // normalize it to an owner decision rather than granting the council a veto.
            if (normalized.Contains("HARD_POLICY_BLOCK", StringComparison.Ordinal)) return CouncilRecommendationClass.NeedsUserDecision;
            if (normalized.Contains("NEEDS_USER_DECISION", StringComparison.Ordinal)) return CouncilRecommendationClass.NeedsUserDecision;
            if (normalized.Contains("PROCEED_WITH_CONDITIONS", StringComparison.Ordinal)) return CouncilRecommendationClass.ProceedWithConditions;
            if (normalized.Contains("PROCEED", StringComparison.Ordinal)) return CouncilRecommendationClass.Proceed;
            return CouncilRecommendationClass.Unclassified;
        }

        private CouncilSession Unavailable(string reason) =>
            new() { Status = CouncilStatus.Failed, Error = reason };

        private void AppendEvent(CouncilSession session, string type, string author, string text, object payload)
        {
            eventLog.Append(new StewardEvent
            {
                StewardID = session.StewardID,
                WakeID = session.WakeID,
                AgentID = "commander",
                Type = type,
                Author = author,
                Text = text,
                PayloadJson = JsonConvert.SerializeObject(payload),
            });
        }

        private static string Trunc(string? s, int max) =>
            string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
    }
}
