using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniBlox.Agents;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Marketing;
using Omnipotent.Services.OmniBlox.Roblox;

namespace Omnipotent.Services.OmniBlox.Pipeline
{
    /// <summary>
    /// Roblox's Maturity &amp; Compliance questionnaire, from the first question to the rating, with the owner's session.
    /// Sending the answers is not the end: Roblox gives the rating afterwards (a few days later when a person reviews it,
    /// as it does for accounts not verified as 18+) or refuses the answers. So what was sent is followed until Roblox
    /// has rated it, and answered again when it was refused or never arrived. The owner is asked only for what the
    /// studio cannot do (<see cref="OwnersPart"/>).
    /// </summary>
    public static partial class StorePageChores
    {
        /// <summary>The way of answering below; what an older studio stopped at is answered again.</summary>
        internal const int QuestionnaireRules = 2;
        /// <summary>How often Roblox is asked what became of the answers sent.</summary>
        internal static readonly TimeSpan FollowEvery = TimeSpan.FromMinutes(5);
        /// <summary>Roblox has a publication on record within seconds; without one by then it never arrived.</summary>
        internal static readonly TimeSpan PublishGrace = TimeSpan.FromMinutes(30);
        /// <summary>Roblox says a review takes a few days; after this the owner hears that it is taking longer.</summary>
        internal static readonly TimeSpan RatingOverdue = TimeSpan.FromDays(7);
        /// <summary>Answers Roblox refused this many times go to the owner: sending more of them can count against the account.</summary>
        internal const int MaxRefusals = 3;
        /// <summary>From this age on a rating is Roblox's Restricted, which no OmniBlox game is.</summary>
        private const int RestrictedAge = 17;
        /// <summary>The wait between looks for the second part, which Roblox opens a moment after the first is in.</summary>
        internal static TimeSpan SecondPartWait = TimeSpan.FromSeconds(1);

        /// <summary>The content notes the rating rests on, by hash (the monetization line's prices change without changing the content).</summary>
        internal static string NotesHash(IEnumerable<string> notes) =>
            MaturityQuestionnaire.FactsHash(string.Join("\n", notes.Where(n => !n.StartsWith("Monetization:", StringComparison.Ordinal))));

        private static string NotesHash(GameDossier game) => NotesHash(ComplianceChecker.Check(game.Store, game.Products, game.Brief).QuestionnaireNotes);

        /// <summary>The newest answering, when it was for the game's content as it is now.</summary>
        private static QuestionnaireRecord? CurrentAnswers(GameDossier game) =>
            game.Publish.Questionnaire is { } q && q.FactsHash == NotesHash(game) ? q : null;

        /// <summary>The answers are with Roblox and it has not rated the experience yet.</summary>
        private static bool AwaitingRating(GameDossier game, QuestionnaireRecord q) =>
            q.Published && q.RobloxState != QuestionnairePublishStatus.Assigned && PlayerReach.ShowsUnrated(game);

        /// <summary>Stopped for the owner's decision (what an older studio stopped at is not: it gave up on ratings that are fine).</summary>
        private static bool StoppedForOwner(QuestionnaireRecord q) => q is { Published: false, StoppedReason: not null, Rules: >= QuestionnaireRules };

        /// <summary>There is something to do: answer it, or see what became of the answers sent.</summary>
        internal static bool QuestionnairePending(GameDossier game)
        {
            if (game.Slot == null) return false;
            if (CurrentAnswers(game) is not { } q) return true;
            return q.Published ? AwaitingRating(game, q) : !StoppedForOwner(q);
        }

        /// <summary>
        /// Answers the questionnaire for the game and sends it to be rated, or follows up on what was sent. True when
        /// the answers for the game's current content are with Roblox (or rated).
        /// </summary>
        public static async Task<bool> QuestionnaireAsync(StudioContext ctx, string gameId, CancellationToken ct)
        {
            string key = QuestionnaireKey(gameId);
            var game = ctx.Game(gameId)!;
            if (game.Slot is not { } slot) return false;
            var prior = CurrentAnswers(game);
            var session = ctx.Session is { HasSession: true } s ? s : null;

            if (prior is { Published: true })
            {
                if (!AwaitingRating(game, prior)) { Succeeded(ctx, key); return true; }
                bool refused = session != null && await FollowAsync(ctx, session, gameId, slot, prior, ct);
                SettleQuestionnaireTask(ctx, gameId);
                return !refused; // refused: answered again once the wait after a failure is over
            }
            if (session == null || prior != null && StoppedForOwner(prior))
            {
                SettleQuestionnaireTask(ctx, gameId);
                return false;
            }
            if (!Due(ctx, key)) return false;

            var compliance = ComplianceChecker.Check(game.Store, game.Products, game.Brief);
            QuestionnaireRecord record;
            try
            {
                record = await AnswerAsync(ctx, session, game, slot, compliance, prior?.RefusedReason, ct);
            }
            catch (RobloxSessionException ex)
            {
                SessionRefused(ctx, ex);
                return false;
            }
            catch (Exception ex) when (ex is QuestionnaireException or RobloxApiException or HttpRequestException or TimeoutException or Newtonsoft.Json.JsonException)
            {
                var state = Failed(ctx, key, ex.Message);
                ctx.Event(EventLevel.Warning, "store.questionnaire", $"The maturity questionnaire is not done yet ({ex.Message}); retrying {RetryIn(state, ctx.Clock())}.", gameId);
                SettleQuestionnaireTask(ctx, gameId);
                return false;
            }

            record.FactsHash = NotesHash(compliance.QuestionnaireNotes);
            record.Rules = QuestionnaireRules;
            record.Refusals = prior?.Refusals ?? 0;
            ctx.Update(gameId, g => g.Publish.Questionnaire = record);
            Succeeded(ctx, SessionKey); // the session worked, whatever the answers came to
            Succeeded(ctx, key);
            if (record.Published)
            {
                ctx.Event(EventLevel.Success, "store.questionnaire", $"Answered Roblox's maturity questionnaire for \"{game.Store.Title}\" and sent it to be rated" +
                    (record.AgeRating == null ? "." : $"; Roblox's preview has it rated {record.AgeRating}" + (record.MinimumAge is int age ? $" (ages {age}+)." : ".")), gameId);
                return true;
            }
            SettleQuestionnaireTask(ctx, gameId);
            ctx.Event(EventLevel.Warning, "store.questionnaire", $"Did not send the questionnaire for \"{game.Store.Title}\": {record.StoppedReason}", gameId);
            return false;
        }

        /// <summary>The owner asked for it now: no wait after a failure, and what was left to them is answered afresh.</summary>
        internal static void ReopenQuestionnaire(StudioContext ctx, string gameId)
        {
            MakeDue(ctx, QuestionnaireKey(gameId));
            if (ctx.Game(gameId)?.Publish.Questionnaire is not { Published: false, StoppedReason: not null }) return;
            ctx.Update(gameId, g =>
            {
                if (g.Publish.Questionnaire is not { } q) return;
                q.StoppedReason = null;
                q.Refusals = 0;
            });
        }

        // ─────────────── after the answers are sent ───────────────

        /// <summary>Asks Roblox what became of the answers sent. True when it refused them, or has no record of them: they are answered again, and after <see cref="MaxRefusals"/> the owner decides.</summary>
        private static async Task<bool> FollowAsync(StudioContext ctx, RobloxSessionClient session, string gameId, ExperienceSlot slot, QuestionnaireRecord sent, CancellationToken ct)
        {
            var now = ctx.Clock();
            if (sent.CheckedUtc is DateTime at && now - at < FollowEvery) return false;
            QuestionnairePublishStatus? latest;
            try
            {
                // Roblox may start over on the row of an earlier refusal instead of adding one: its time tells them apart.
                latest = (await session.GetPublishStatusesAsync(slot.UniverseId, ct))
                    .Where(x => x.Id > sent.StatusIdBefore || sent.StatusUtcBefore != null && x.UpdatedUtc > sent.StatusUtcBefore).MaxBy(x => (x.UpdatedUtc, x.Id));
            }
            catch (RobloxSessionException ex) { SessionRefused(ctx, ex); return false; }
            catch (Exception ex) when (ex is RobloxApiException or HttpRequestException or TimeoutException or Newtonsoft.Json.JsonException)
            {
                ctx.Log($"[OmniBlox] {gameId}: could not ask Roblox about the maturity rating ({ex.Message}).");
                return false;
            }
            string? refusal =
                latest is { Refused: true } ? $"Roblox {(latest.State == "rejected" ? "rejected" : "could not process")} the answers sent on {sent.Utc:yyyy-MM-dd HH:mm} UTC" + (latest.Error != null ? ": " + latest.Error : "") :
                latest == null && now - sent.Utc >= PublishGrace ? $"Roblox has no record of the answers sent on {sent.Utc:yyyy-MM-dd HH:mm} UTC" : null;
            int refusals = sent.Refusals + (refusal != null ? 1 : 0);
            ctx.Update(gameId, g =>
            {
                if (g.Publish.Questionnaire is not { } q || q.Utc != sent.Utc) return;
                q.CheckedUtc = now;
                q.RobloxState = latest?.State;
                if (refusal == null) return;
                q.Published = false;
                q.RefusedReason = refusal;
                q.Refusals = refusals;
                q.Rules = QuestionnaireRules;
                q.StoppedReason = refusals >= MaxRefusals ? $"Roblox has refused the answers {refusals} times. The last time: {refusal}." : null;
            });
            if (refusal == null) return false;
            if (refusals >= MaxRefusals)
                ctx.Event(EventLevel.Warning, "store.questionnaire", $"{refusal}; that is {refusals} times, so it is yours to look at.", gameId);
            else
            {
                var state = Failed(ctx, QuestionnaireKey(gameId), refusal);
                ctx.Event(EventLevel.Warning, "store.questionnaire", $"{refusal}; answering it again {RetryIn(state, ctx.Clock())}.", gameId);
            }
            return true;
        }

        /// <summary>Roblox told the owner's session it rated the answers for the game's current content.</summary>
        internal static bool RatedByRoblox(GameDossier game) => CurrentAnswers(game) is { Published: true, RobloxState: QuestionnairePublishStatus.Assigned };

        /// <summary>What an unrated experience waits for, in the owner's words (a launch shows it as what the game waits for; "make it public" refuses with it).</summary>
        internal static string RatingWait(StudioContext ctx, GameDossier game)
        {
            const string waiting = "waiting for the maturity rating: ";
            if (CurrentAnswers(game) is { Published: true } sent)
                return waiting + $"the studio sent Roblox the answers on {sent.Utc:yyyy-MM-dd HH:mm} UTC and Roblox is working on the rating (it can take a few days when the account is not verified as 18+)";
            if (OwnersPart(ctx, game) != null)
                return waiting + "Roblox lets nobody play an unrated experience, and this questionnaire needs you (see its task)";
            var chore = ctx.Store.Read(s => s.Studio.Chores.TryGetValue(QuestionnaireKey(game.GameId), out var c) ? (c.LastError, c.NextAttemptUtc) : default);
            return waiting + (chore.LastError != null
                ? $"the questionnaire did not go through yet ({chore.LastError}); the studio tries again by itself"
                : "the studio answers Roblox's questionnaire next");
        }

        // ─────────────── what is left for the owner ───────────────

        /// <summary>Why the owner is needed for the rating, or null when the studio does it (or waits for Roblox) itself.</summary>
        internal static string? OwnersPart(StudioContext ctx, GameDossier game)
        {
            var now = ctx.Clock();
            var q = CurrentAnswers(game);
            if (q is { Published: true })
                return PlayerReach.ShowsUnrated(game) && now - q.Utc >= RatingOverdue
                    ? $"The studio sent the answers on {q.Utc:yyyy-MM-dd HH:mm} UTC and Roblox has still not rated the experience. Its Content ratings page in the Creator Dashboard may say why; otherwise Roblox support can."
                    : null;
            if (ctx.Session is not { HasSession: true }) return "Roblox has no API key for the questionnaire; it needs a signed-in session.\n" + SessionHint;
            if (q != null && StoppedForOwner(q))
                return $"The studio answered the questionnaire but did not get it rated: {q.StoppedReason}\n" +
                       $"Its answers are saved in the Creator Dashboard for experience {game.Slot?.UniverseId}: check them there and submit, or change them.\n\nAnswers given:\n- " + string.Join("\n- ", q.Answers.Take(60));
            return ctx.Store.Read(s => s.Studio.Chores.TryGetValue(QuestionnaireKey(game.GameId), out var c) && Stuck(c, now)
                ? $"The studio has not managed to submit it since {c.FirstFailureUtc:yyyy-MM-dd HH:mm} UTC: {c.LastError}\nIt keeps trying; you can also answer it in the Creator Dashboard for experience {game.Slot?.UniverseId}."
                : null);
        }

        /// <summary>
        /// Files the owner's questionnaire task when only they can help, saying why, and closes it when they are not needed:
        /// answers the studio can give itself, or that Roblox is still rating, are nobody's to-do.
        /// </summary>
        internal static void SettleQuestionnaireTask(StudioContext ctx, string gameId)
        {
            if (ctx.Game(gameId) is not { } game) return;
            if (OwnersPart(ctx, game) is { } why) FileQuestionnaireTask(ctx, game, why);
            else ctx.Store.Mutate(s => s.ResolveOwnerTasks(QuestionnaireKey(gameId), ctx.Clock()));
        }

        /// <summary>
        /// The task itself, with the prepared answers. While Roblox shows the experience unrated it says what that costs:
        /// nobody but the owner can play the game (the first launched game sat unplayable for four days behind a
        /// routine-looking task).
        /// </summary>
        private static void FileQuestionnaireTask(StudioContext ctx, GameDossier game, string how)
        {
            var compliance = ComplianceChecker.Check(game.Store, game.Products, game.Brief);
            string prepared = "Prepared honest answers:\n- " + string.Join("\n- ", compliance.QuestionnaireNotes);
            bool unrated = PlayerReach.ShowsUnrated(game);
            bool sent = CurrentAnswers(game) is { Published: true };
            string title = sent
                ? $"Roblox has not rated \"{game.Store.Title}\" yet: see whether its Creator Dashboard says why"
                : unrated
                ? $"Answer the maturity questionnaire: nobody can play \"{game.Store.Title}\" until you do"
                : $"Answer the maturity questionnaire for \"{game.Store.Title}\"";
            string stakes = unrated && !sent
                ? $"Roblox shows experience {game.Slot?.UniverseId} as unrated, and it lets nobody but the creator play an unrated experience: the game gets no players at all until this is answered " +
                  "(Creator Dashboard → the experience → Maturity & Compliance questionnaire). The studio sees the rating appear by itself and closes this task.\n\n"
                : "";
            ctx.Store.Mutate(s =>
            {
                var task = s.FileOwnerTask(OwnerTaskKind.Questionnaire, QuestionnaireKey(game.GameId), title, $"{stakes}{how}\n\n{prepared}", game.GameId, ctx.Clock());
                if (task.Title != title)
                {
                    task.Title = title;
                    s.MarkStudio();
                }
            });
        }

        // ─────────────── answering ───────────────

        /// <summary>
        /// The dashboard's own order: the first part is submitted, Roblox opens the second, that is submitted, Roblox
        /// previews the rating of both, and they are published together. Submitted answers are a draft until then.
        /// </summary>
        private static async Task<QuestionnaireRecord> AnswerAsync(StudioContext ctx, RobloxSessionClient session, GameDossier game, ExperienceSlot slot, ComplianceReport compliance, string? refusedBefore, CancellationToken ct)
        {
            long universe = slot.UniverseId;
            await CompleteDetailsAsync(ctx, session, game, slot, ct);
            var (mainId, legacy) = await session.GetLatestQuestionnaireAsync(universe, ct);
            var forms = new List<Questionnaire> { await session.GetQuestionnaireAsync(mainId, ct) };
            if (!legacy) legacy = await session.GetAdditionalQuestionnaireAsync(universe, ct) is { Form: null, NotYet: false };

            async Task<QuestionnaireCheck> Submit(Questionnaire form, IReadOnlyList<QuestionnaireAnswer> answers) => legacy
                ? await session.ValidateAsync(form.Id, answers, ct) // submitting is what rates a one-part questionnaire: only checked here
                : await session.SubmitAsync(universe, form.Id, answers, ct);

            using var answerer = new QuestionnaireConversation(ctx, game, compliance, refusedBefore, Submit);
            await answerer.AnswerAsync(forms[0], ct);
            if (!legacy)
            {
                Questionnaire? second = null;
                for (int look = 0; second == null; look++)
                {
                    if (look >= 5) throw new QuestionnaireException("Roblox took the first part of the questionnaire but has not opened the second");
                    if (look > 0) await Task.Delay(SecondPartWait, ct);
                    second = (await session.GetAdditionalQuestionnaireAsync(universe, ct)).Form;
                }
                forms.Add(second);
                await answerer.AnswerAsync(second, ct);
            }

            var ids = forms.Select(f => f.Id).ToList();
            int ceiling = MaturityQuestionnaire.AgeCeiling(compliance.QuestionnaireNotes);
            QuestionnairePreview preview;
            string? concern;
            for (int recheck = 0; ; recheck++)
            {
                preview = legacy ? await session.PreviewAsync(universe, mainId, answerer.Answers(forms[0]), ct) : await session.PreviewSubmittedAsync(universe, ids, ct);
                concern = Concern(preview, ceiling);
                if (concern == null || recheck == 2 || !await answerer.RecheckAsync(forms, concern, ct)) break;
            }

            var record = new QuestionnaireRecord
            {
                Utc = ctx.Clock(),
                QuestionnaireIds = ids,
                Answers = forms.SelectMany(answerer.Readable).ToList(),
                AgeRating = preview.AgeRating,
                MinimumAge = preview.MinimumAge,
            };
            if (Unacceptable(preview) is { } refused) throw new QuestionnaireException(refused);
            if (IsRestricted(preview))
            {
                record.StoppedReason = concern;
                return record;
            }
            // Stricter than expected but the model stands by its answers: they are honest, and an unrated game has no
            // players at all, so it is sent. Fewer players may see it than hoped; the event says so.
            if (concern != null) ctx.Event(EventLevel.Warning, "store.questionnaire", $"{concern} The answers were checked again against the game's content and stand, so they are sent as they are.", game.GameId);

            try
            {
                var earlier = await session.GetPublishStatusesAsync(universe, ct);
                record.StatusIdBefore = earlier.Select(x => x.Id).DefaultIfEmpty(0).Max();
                record.StatusUtcBefore = earlier.Max(x => x.UpdatedUtc);
            }
            catch (RobloxApiException ex) { ctx.Log($"[OmniBlox] {game.GameId}: could not read earlier rating requests ({ex.Message})."); }
            if (legacy) await session.SubmitSingleAsync(universe, mainId, answerer.Answers(forms[0]), ct);
            else await session.PublishAsync(universe, ids, ct);
            record.Published = true;
            return record;
        }

        /// <summary>
        /// Roblox rates an experience only once it has a name, description and genre. The launch sets the first two; the
        /// genre was never set, and its lack shows only here. Whatever cannot be filled in is left to Roblox's own refusal.
        /// </summary>
        private static async Task CompleteDetailsAsync(StudioContext ctx, RobloxSessionClient session, GameDossier game, ExperienceSlot slot, CancellationToken ct)
        {
            try
            {
                if (await session.DetailsCompleteAsync(slot.UniverseId, ct) != false) return;
                if (await session.GetGenreAsync(slot.UniverseId, ct) == null)
                {
                    string genre = RobloxGenre.For(game);
                    await session.SetGenreAsync(slot.UniverseId, genre, ct);
                    ctx.Event(EventLevel.Info, "store.genre", $"Set the genre of \"{game.Store.Title}\" on Roblox to {genre.Replace('_', ' ')}: Roblox does not rate an experience without one.", game.GameId);
                }
                if (ctx.Cloud.HasKey && game.Store.Title.Length > 0 && await session.DetailsCompleteAsync(slot.UniverseId, ct) == false)
                    await ctx.Cloud.UpdatePlaceAsync(slot.UniverseId, slot.PlaceId, Cut(game.Store.Title, ComplianceChecker.TitleMax), Cut(game.Store.Description, ComplianceChecker.DescriptionMax), ct);
            }
            catch (Exception ex) when (ex is RobloxApiException or HttpRequestException or TimeoutException or Newtonsoft.Json.JsonException)
            {
                ctx.Log($"[OmniBlox] {game.GameId}: could not complete the experience's details before the questionnaire ({ex.Message}).");
            }
        }

        private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];

        /// <summary>Roblox's preview does not let these answers be submitted (null when it does).</summary>
        private static string? Unacceptable(QuestionnairePreview preview) =>
            preview.Error != null ? "Roblox's preview reported a problem: " + preview.Error :
            preview.SubmitDisabled ? "Roblox's preview does not allow these answers to be submitted" + (preview.Warning != null ? ": " + preview.Warning : ".") : null;

        private static bool IsRestricted(QuestionnairePreview preview) =>
            preview.MinimumAge >= RestrictedAge || string.Equals(preview.AgeRating, "Restricted", StringComparison.OrdinalIgnoreCase);

        /// <summary>Why the answers behind a previewed rating deserve a second look (null when it fits the game's content).</summary>
        internal static string? Concern(QuestionnairePreview preview, int ceiling)
        {
            if (Unacceptable(preview) is { } refused) return refused;
            if (!IsRestricted(preview) && !(preview.MinimumAge > ceiling)) return null;
            return $"Roblox would rate the game {preview.AgeRating ?? "?"}" + (preview.MinimumAge is int age ? $" (ages {age}+)" : "") +
                   $", above what its content notes suggest ({(ceiling < 9 ? "all ages" : "9+ at most")})" + (preview.Descriptors.Count > 0 ? $", for: {string.Join(", ", preview.Descriptors.Take(8))}" : "") + ".";
        }

        /// <summary>
        /// One conversation with the model over a game's questionnaire: it maps the game's facts onto Roblox's questions.
        /// Every question shown must be answered with its own options and Roblox must take the part, or the model is told
        /// what to fix.
        /// </summary>
        private sealed class QuestionnaireConversation : IDisposable
        {
            private readonly StudioContext ctx;
            private readonly GameDossier game;
            private readonly Func<Questionnaire, IReadOnlyList<QuestionnaireAnswer>, Task<QuestionnaireCheck>> submit;
            private readonly string session;
            private readonly Dictionary<string, ChosenAnswer> picks = new(StringComparer.Ordinal);
            private readonly Dictionary<string, QuestionnaireResolution> taken = new(StringComparer.Ordinal);
            private string? opening;

            public QuestionnaireConversation(StudioContext ctx, GameDossier game, ComplianceReport compliance, string? refusedBefore,
                Func<Questionnaire, IReadOnlyList<QuestionnaireAnswer>, Task<QuestionnaireCheck>> submit)
            {
                this.ctx = ctx;
                this.game = game;
                this.submit = submit;
                session = "omniblox-questionnaire-" + game.GameId + "-" + Guid.NewGuid().ToString("N")[..6];
                opening = "FACTS\n" + MaturityQuestionnaire.Facts(game, compliance) + "\n\n" +
                          (refusedBefore != null ? $"An earlier set of answers was refused. {refusedBefore}. Answer afresh, with extra care that each answer matches the facts.\n\n" : "");
                ctx.Llm.StartSession(session, AgentPrompts.QuestionnaireAnswerer);
            }

            public IReadOnlyList<QuestionnaireAnswer> Answers(Questionnaire form) => taken[form.Id].Answers;
            public IEnumerable<string> Readable(Questionnaire form) => taken[form.Id].Readable;

            /// <summary>Has the questionnaire answered from the facts, and submits it.</summary>
            public async Task AnswerAsync(Questionnaire form, CancellationToken ct)
            {
                ctx.Llm.AppendUser(session, opening + MaturityQuestionnaire.Render(form) + "\n\nAnswer every question shown in this questionnaire.");
                opening = null;
                await ReadAsync(ct);
                await SubmitAsync(form, ct);
            }

            /// <summary>Has the answers looked at again because of the rating they give. False when the model stands by all of them.</summary>
            public async Task<bool> RecheckAsync(IReadOnlyList<Questionnaire> forms, string concern, CancellationToken ct)
            {
                var before = forms.ToDictionary(f => f.Id, f => Key(taken[f.Id]), StringComparer.Ordinal);
                ctx.Llm.AppendUser(session, concern + "\nGo through your answers again. Where an answer says more than the FACTS do, correct it. Never change an answer the facts support just to get a lower rating. " +
                    "Reply in the same JSON shape with only the questions that change, or with { \"answers\": [] } when every answer stands.");
                await ReadAsync(ct);
                bool changed = false;
                foreach (var form in forms)
                {
                    // Once an earlier part changed, the later one is sent again with it.
                    if (!changed && MaturityQuestionnaire.Resolve(form, picks) is { Ok: true } same && Key(same) == before[form.Id]) continue;
                    await SubmitAsync(form, ct);
                    changed |= Key(taken[form.Id]) != before[form.Id];
                }
                return changed;
            }

            private static string Key(QuestionnaireResolution r) => string.Join("\n", r.Answers.Select(a => a.QuestionId + "=" + a.Value));

            private async Task ReadAsync(CancellationToken ct)
            {
                var turn = await ctx.Llm.QueryAsync(session, Array.Empty<ToolDefinition>(), new LlmCallOptions { MaxTokens = 8000, Thinking = "medium", WorkClass = AIRouterWorkClass.OneShot }, ct);
                ctx.AddUsage(game.GameId, new CycleReport { Turns = 1, PromptTokens = turn.PromptTokens, CachedTokens = turn.CachedTokens, CompletionTokens = turn.CompletionTokens });
                if (!turn.Success) throw new QuestionnaireException("the model call failed: " + turn.Error);
                // A correction may resend only the questions that change.
                foreach (var (id, pick) in MaturityQuestionnaire.ParseReply(turn.Text)) picks[id] = pick;
            }

            private async Task SubmitAsync(Questionnaire form, CancellationToken ct)
            {
                for (int round = 1; ; round++)
                {
                    var resolved = MaturityQuestionnaire.Resolve(form, picks);
                    var problems = resolved.Problems.ToList();
                    if (problems.Count == 0 && resolved.Answers.Count == 0) problems.Add("no answers were readable; reply with the JSON object only");
                    if (problems.Count == 0)
                    {
                        var check = await submit(form, resolved.Answers);
                        if (check.Valid) { taken[form.Id] = resolved; return; }
                        problems.AddRange(check.Failures.Count > 0 ? check.Failures.Select(f => $"Roblox refused the answer to {f.QuestionId}: {f.Reason}") : new[] { $"Roblox refused the answers to {form.Id} without saying why" });
                    }
                    if (round == 3) throw new QuestionnaireException("the answers were still not complete after three tries: " + string.Join("; ", problems.Take(5)));
                    ctx.Llm.AppendUser(session, "These answers cannot be submitted yet:\n- " + string.Join("\n- ", problems.Take(40)) +
                        "\nReply with the corrected answers in the same JSON shape (you may send only the questions that change).");
                    await ReadAsync(ct);
                }
            }

            public void Dispose() => ctx.Llm.EndSession(session);
        }
    }
}
