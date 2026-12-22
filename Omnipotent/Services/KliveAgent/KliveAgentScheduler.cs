using Omnipotent.Data_Handling;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAgent.Models;
using System.Collections.Concurrent;
using System.Text;

namespace Omnipotent.Services.KliveAgent
{
    /// <summary>
    /// KliveAgent's prospective memory: durable future intentions that fire as FULL agent turns.
    /// The agent schedules them itself (schedule_task) — "check the deploy in 2h", "every morning
    /// summarise overnight errors" — and the firing turn runs with every tool available, then its
    /// answer is delivered to Klives on Discord. Tasks live one-per-file on disk (same pattern as
    /// memories), so they survive restarts; a task whose due time passed while Omnipotent was down
    /// fires on the next loop tick with an explicit lateness note, because a temporally honest
    /// agent must know it is acting late.
    /// </summary>
    public class KliveAgentScheduler
    {
        /// <summary>Floor for recurrence so a runaway recurring task can't hammer the LLM.</summary>
        public static readonly TimeSpan MinimumRepeatInterval = TimeSpan.FromMinutes(5);
        /// <summary>Firing more than this late gets an explicit "late" note in the wake message.</summary>
        public static readonly TimeSpan LatenessNoteThreshold = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan LoopInterval = TimeSpan.FromSeconds(20);
        private const int MaxActiveTasks = 64;
        /// <summary>Recurring runs allowed per UTC day across all tasks (OmniSettings; 0 = no limit), shared
        /// out by <see cref="DailyAllowances"/>. Each run may spend up to the per-run token cap, so this
        /// bounds what recurring work can cost. One-shot tasks always fire (MaxActiveTasks bounds them).</summary>
        internal const string RunsPerDaySetting = "KliveAgent_ScheduledRunsPerDay";
        internal const int DefaultRunsPerDay = 96;
        /// <summary>When above 0, a new recurring task given no end stops this many days after its first
        /// run (OmniSettings). 0 = it runs until cancelled.</summary>
        internal const string RecurringDaysSetting = "KliveAgent_RecurringTaskDefaultDays";
        internal const int DefaultRecurringDays = 0;

        private readonly KliveAgent service;
        private readonly ConcurrentDictionary<string, AgentScheduledTask> tasks = new();
        private readonly HashSet<string> firing = new(StringComparer.Ordinal);
        private readonly object firingLock = new();
        // Firings are serialized, so this is the task whose turn is running now: a task scheduled from
        // inside that turn inherits its creator.
        private volatile AgentScheduledTask? currentFiring;
        // Recurring runs started today (UTC), by task id. In memory: a restart starts the count again.
        private DateTime runDayUtc = DateTime.MinValue;
        private readonly Dictionary<string, int> runsToday = new(StringComparer.Ordinal);
        private readonly HashSet<string> heldNoticesToday = new(StringComparer.Ordinal);

        public KliveAgentScheduler(KliveAgent service)
        {
            this.service = service;
        }

        public async Task InitializeAsync()
        {
            var dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentScheduledTasksDirectory);
            if (!Directory.Exists(dir))
            {
                await service.GetDataHandler().CreateDirectory(dir);
                return;
            }
            int loaded = 0;
            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    var task = await service.GetDataHandler().ReadAndDeserialiseDataFromFile<AgentScheduledTask>(file);
                    if (task == null || string.IsNullOrWhiteSpace(task.Id)) continue;
                    tasks[task.Id] = task;
                    loaded++;
                }
                catch { }
            }
            if (loaded > 0)
            {
                int due = tasks.Values.Count(t => t.Enabled && t.DueAtUtc <= DateTime.UtcNow);
                await service.ServiceLog($"[KliveAgent] Restored {loaded} scheduled task(s){(due > 0 ? $"; {due} came due while offline and will fire now" : "")}.");
            }
        }

        /// <summary>Starts the firing loop. Call once, after the agent is ready to take messages.</summary>
        public void StartLoop(CancellationToken cancellationToken = default)
        {
            _ = Task.Run(async () =>
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(LoopInterval, cancellationToken);
                        if (!service.TryGetApiAvailability(out _, out _)) continue;

                        var now = DateTime.UtcNow;
                        var due = tasks.Values
                            .Where(t => t.Enabled && t.DueAtUtc <= now && !IsFiring(t.Id))
                            .OrderBy(t => t.DueAtUtc)
                            .ToList();
                        // Serialize firings: parallel scheduled turns would contend for shared
                        // conversations and stack LLM load for no benefit.
                        foreach (var task in due)
                            await FireAsync(task);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        try { await service.ServiceLogError(ex, "[KliveAgent] Scheduler loop iteration failed (non-fatal)."); } catch { }
                    }
                }
            }, cancellationToken);
        }

        private bool IsFiring(string id) { lock (firingLock) return firing.Contains(id); }

        private async Task FireAsync(AgentScheduledTask task)
        {
            lock (firingLock)
            {
                if (!firing.Add(task.Id)) return;
            }
            try
            {
                var (hold, revoked) = CheckCreatorAccess(task);
                if (hold) return; // can't check its creator yet; it stays due
                if (revoked != null)
                {
                    task.Enabled = false;
                    task.LastOutcome = $"switched off {TemporalFormat.NowStamp()}: {revoked}";
                    await PersistAsync(task);
                    await ReportToKlivesAsync($"⏰⚠️ Scheduled task switched off without running: {revoked}. It was: {Truncate(task.Instruction, 160)}");
                    return;
                }
                // A recurring task over its share of today's budget stays due and fires after 00:00 UTC
                // (skipping the slots it missed); the other due tasks still fire.
                if (!await TryTakeDailyRunAsync(task)) return;

                var now = DateTime.UtcNow;
                currentFiring = task;
                string message = ComposeFireMessage(task, now);
                string conversationId = string.IsNullOrWhiteSpace(task.ConversationId)
                    ? OwnConversationPrefix(task.Id)
                    : task.ConversationId;

                AgentChatResponse response;
                try
                {
                    // A real run (stall watchdog, live view, a closed conversation if the server restarts
                    // under it), queued for a model slot as background work.
                    // It keeps to what the task may do (TaskGrants), so while its conversation has a run
                    // working it gets a conversation of its own instead of steering that run.
                    response = await service.RunDurableAsync(message, conversationId, "Scheduler", background: true, firedTask: task);
                    if (response.ConversationBusy)
                        response = await service.RunDurableAsync(message, OwnConversationPrefix(task.Id) + "-" + (task.FiredCount + 1), "Scheduler", background: true, firedTask: task);
                }
                catch (Exception ex)
                {
                    response = new AgentChatResponse { Success = false, Response = $"(scheduled turn crashed: {ex.Message})" };
                }

                task.LastFiredAt = now;
                task.FiredCount++;
                task.LastOutcome = Truncate(response?.Response, 500);
                string? ended = null;
                if (task.RepeatEvery.HasValue)
                {
                    task.DueAtUtc = AdvanceRecurrence(task.DueAtUtc, task.RepeatEvery.Value, DateTime.UtcNow);
                    ended = RecurrenceEnded(task);
                    if (ended != null) task.Enabled = false;
                }
                else
                    task.Enabled = false;
                await PersistAsync(task);

                // Report to Klives — a scheduled action he never hears about is a silent success or
                // a silent failure, and both erode trust in delegation.
                string header = response?.Success == true ? "⏰" : "⏰⚠️";
                string by = string.IsNullOrWhiteSpace(task.CreatedBy) ? "" : $" (asked for by {task.CreatedBy})";
                await ReportToKlivesAsync(
                    $"{header} Scheduled task fired ({TemporalFormat.Stamp(now)}){by}: {Truncate(task.Instruction, 160)}\n{Truncate(response?.Response, 1200)}"
                    + (ended == null ? "" : $"\nIt has now ended ({ended}); ask the agent to schedule it again to keep it going."));
            }
            finally
            {
                currentFiring = null;
                lock (firingLock) firing.Remove(task.Id);
            }
        }

        private static string OwnConversationPrefix(string taskId) => "scheduled-" + taskId;

        /// <summary>Whether a conversation is one the task fires in or was made from.</summary>
        internal static bool IsConversationOf(AgentScheduledTask task, string? conversationId) =>
            !string.IsNullOrWhiteSpace(conversationId)
            && (string.Equals(task.ConversationId, conversationId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(conversationId, OwnConversationPrefix(task.Id), StringComparison.OrdinalIgnoreCase)
                || conversationId.StartsWith(OwnConversationPrefix(task.Id) + "-", StringComparison.OrdinalIgnoreCase));

        private async Task ReportToKlivesAsync(string text)
        {
            try
            {
                await service.ExecuteServiceMethod<Services.KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", text);
            }
            catch { }
        }

        /// <summary>Why a recurring task, already advanced to its next slot, should stop now; null to keep it.</summary>
        internal static string? RecurrenceEnded(AgentScheduledTask task)
        {
            if (task.MaxFires is int max && task.FiredCount >= max) return $"it has fired {task.FiredCount} of {max} times";
            if (task.EndsAtUtc is DateTime end && task.DueAtUtc > end) return $"its end date {TemporalFormat.Stamp(end)} has passed";
            return null;
        }

        /// <summary>
        /// A task runs as a full agent turn with every tool, on behalf of whoever asked for it. When that
        /// was a profile, it must still exist and still hold kliveagent.chat.use at fire time. Hold = the
        /// profiles are not loaded, so it can't be checked yet (the task waits rather than run unchecked);
        /// Revoked = why it must not run. Tasks with no recorded profile (older ones, Discord) are not checked.
        /// </summary>
        private (bool Hold, string? Revoked) CheckCreatorAccess(AgentScheduledTask task)
        {
            if (string.IsNullOrWhiteSpace(task.CreatedByProfileId)) return (false, null);
            var profiles = service.GetActiveServices().OfType<Omnipotent.Profiles.KMProfileManager>().FirstOrDefault();
            if (profiles == null || !profiles.IsLoaded) return (true, null);
            var profile = profiles.GetProfileByIDFast(task.CreatedByProfileId);
            if (profile == null) return (false, $"{task.CreatedBy ?? "its creator"}'s profile no longer exists");
            if (!AccessEvaluator.Can(profile, KliveAgentPerms.ChatUse)) return (false, $"{profile.Name} no longer has access to the agent");
            return (false, null);
        }

        /// <summary>Counts one run of a recurring task against its share of today's budget; false (and one
        /// notice per task a day) once the share is spent.</summary>
        private async Task<bool> TryTakeDailyRunAsync(AgentScheduledTask task)
        {
            if (!task.RepeatEvery.HasValue) return true;
            int limit = await RunsPerDayAsync();
            if (TryTakeDailyRun(task, tasks.Values, limit, DateTime.UtcNow)) return true;
            bool notify;
            lock (firingLock) notify = heldNoticesToday.Add(task.Id);
            if (notify)
                await ReportToKlivesAsync($"⏰⚠️ A recurring task has used its share of today's {limit} recurring runs ({RunsPerDaySetting}) and continues after 00:00 UTC; other tasks are not affected. It is: {Truncate(task.Instruction, 160)}");
            return false;
        }

        internal bool TryTakeDailyRun(AgentScheduledTask task, IEnumerable<AgentScheduledTask> allTasks, int limit, DateTime nowUtc)
        {
            if (!task.RepeatEvery.HasValue) return true;
            lock (firingLock)
            {
                if (runDayUtc != nowUtc.Date)
                {
                    runDayUtc = nowUtc.Date;
                    runsToday.Clear();
                    heldNoticesToday.Clear();
                }
                int ran = runsToday.GetValueOrDefault(task.Id);
                if (limit > 0 && ran >= DailyAllowances(allTasks, runsToday, limit).GetValueOrDefault(task.Id, 1)) return false;
                runsToday[task.Id] = ran + 1;
                return true;
            }
        }

        /// <summary>
        /// How many runs each active recurring task may have today. The least frequent tasks get all the
        /// runs their interval needs first, and the frequent ones share what is left evenly, so a 5-minute
        /// task can't use up a daily one's run. Runs spent by tasks that have since ended still count, and
        /// every task gets at least one.
        /// </summary>
        internal static Dictionary<string, int> DailyAllowances(
            IEnumerable<AgentScheduledTask> allTasks, IReadOnlyDictionary<string, int> ranToday, int limit)
        {
            var active = allTasks.Where(t => t.Enabled && t.RepeatEvery.HasValue)
                .Select(t => (t.Id, Wanted: RunsWantedPerDay(t.RepeatEvery!.Value)))
                .OrderBy(t => t.Wanted).ThenBy(t => t.Id, StringComparer.Ordinal)
                .ToList();
            var activeIds = active.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            int left = limit - ranToday.Where(r => !activeIds.Contains(r.Key)).Sum(r => r.Value);
            var allowances = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < active.Count; i++)
            {
                int allowance = Math.Max(1, Math.Min(active[i].Wanted, left / (active.Count - i)));
                allowances[active[i].Id] = allowance;
                left -= allowance;
            }
            return allowances;
        }

        private static int RunsWantedPerDay(TimeSpan interval) =>
            (int)Math.Ceiling(TimeSpan.FromDays(1) / (interval < MinimumRepeatInterval ? MinimumRepeatInterval : interval));

        private async Task<int> RunsPerDayAsync()
        {
            try { return await service.GetIntOmniSetting(RunsPerDaySetting, DefaultRunsPerDay); }
            catch { return DefaultRunsPerDay; }
        }

        private async Task<int> RecurringDefaultDaysAsync()
        {
            try { return Math.Max(0, await service.GetIntOmniSetting(RecurringDaysSetting, DefaultRecurringDays)); }
            catch { return DefaultRecurringDays; }
        }

        /// <summary>The message the agent's future self receives — self-explanatory with full temporal context.</summary>
        internal static string ComposeFireMessage(AgentScheduledTask task, DateTime nowUtc)
        {
            string late = nowUtc - task.DueAtUtc > LatenessNoteThreshold
                ? $" It is firing {TemporalFormat.Span(nowUtc - task.DueAtUtc)} LATE (Omnipotent was likely offline at the due time, or the task had used its share of the day's runs) — judge whether the instruction is still relevant before acting."
                : "";
            string repeat = task.RepeatEvery.HasValue
                ? $" This task repeats every {TemporalFormat.Span(task.RepeatEvery.Value)} (firing #{task.FiredCount + 1}" + (task.MaxFires is int max ? $" of {max}" : "") +
                  (task.EndsAtUtc is DateTime end ? $", ends {TemporalFormat.Stamp(end)}" : "") + ")."
                : "";
            string by = string.IsNullOrWhiteSpace(task.CreatedBy) ? "" : $" at {task.CreatedBy}'s request";
            return $"⏰ SCHEDULED TASK {ShortId(task.Id)} FIRED — you set this for yourself{by} {TemporalFormat.StampWithAge(task.CreatedAt)}, due {TemporalFormat.Stamp(task.DueAtUtc)}.{late}{repeat}\n" +
                   $"Carry it out NOW with your tools and finish with a report of the outcome (it is delivered to Klives): {task.Instruction}";
        }

        /// <summary>
        /// Next due time for a recurring task: advances past now WITHOUT firing once per missed
        /// interval — if Omnipotent slept through five occurrences, the task fires once (late) and
        /// then resumes its rhythm at the next future slot.
        /// </summary>
        internal static DateTime AdvanceRecurrence(DateTime dueAtUtc, TimeSpan interval, DateTime nowUtc)
        {
            if (interval <= TimeSpan.Zero) interval = MinimumRepeatInterval;
            var next = dueAtUtc;
            while (next <= nowUtc) next += interval;
            return next;
        }

        // ── agent-facing operations (returns are model-readable strings) ──

        /// <param name="requestedBy">Who asked for it; by default the sender of the conversation's current run.</param>
        /// <param name="endsAtText">Recurring only: when to stop (a UTC date-time or a delay such as "30d").</param>
        /// <param name="maxFires">Recurring only: stop after this many firings.</param>
        public Task<string> ScheduleAsync(string instruction, string dueAtText, string repeatEveryText = null, string conversationId = null,
            string? requestedBy = null, string? endsAtText = null, int? maxFires = null) =>
            ScheduleAsync(V2.ActionKinds.None, klivesWroteIt: false, instruction, dueAtText, repeatEveryText, conversationId, requestedBy, endsAtText, maxFires);

        /// <summary>Schedules a task that may do <paramref name="allowed"/> when it fires. What the instruction says never
        /// stops it being scheduled: an action it has no permission for is skipped, and reported, when it is tried.</summary>
        /// <param name="allowed">What the run that schedules it may do itself.</param>
        /// <param name="klivesWroteIt">Klives made it himself (his own page or route): its words are his request too.</param>
        internal async Task<string> ScheduleAsync(V2.ActionKinds allowed, bool klivesWroteIt, string instruction, string dueAtText, string repeatEveryText = null,
            string conversationId = null, string? requestedBy = null, string? endsAtText = null, int? maxFires = null)
        {
            if (string.IsNullOrWhiteSpace(instruction))
                return "Error: 'instruction' is required — tell your future self exactly what to do.";
            var now = DateTime.UtcNow;
            if (!TemporalParse.TryParseFutureInstant(dueAtText, now, out var dueAt))
                return $"Error: could not parse dueAt '{dueAtText}'. Use a UTC date-time like '2026-07-15 09:00' or a relative delay like 'in 2h30m' / '45m'. Current time: {TemporalFormat.NowStamp()}.";
            if (dueAt <= now)
                return $"Error: dueAt {TemporalFormat.Stamp(dueAt)} is in the past — current time is {TemporalFormat.NowStamp()}. Schedule a future instant.";

            TimeSpan? repeat = null;
            if (!string.IsNullOrWhiteSpace(repeatEveryText))
            {
                if (!TemporalParse.TryParseDuration(repeatEveryText, out var interval))
                    return $"Error: could not parse repeatEvery '{repeatEveryText}'. Use a duration like '1d', '2h30m', '45m'.";
                if (interval < MinimumRepeatInterval)
                    return $"Error: repeatEvery must be at least {TemporalFormat.Span(MinimumRepeatInterval)} (got {TemporalFormat.Span(interval)}).";
                repeat = interval;
            }

            DateTime? endsAt = null;
            if (repeat.HasValue)
            {
                if (!string.IsNullOrWhiteSpace(endsAtText))
                {
                    if (!TemporalParse.TryParseFutureInstant(endsAtText, now, out var end) || end <= dueAt)
                        return $"Error: could not use endsAt '{endsAtText}'. Give a UTC date-time or delay after the first due time {TemporalFormat.Stamp(dueAt)}.";
                    endsAt = end;
                }
                if (maxFires is int m && m < 1) return "Error: maxFires must be at least 1.";
                if (endsAt == null && maxFires == null)
                {
                    int days = await RecurringDefaultDaysAsync();
                    if (days > 0) endsAt = dueAt.AddDays(days);
                }
            }

            if (tasks.Values.Count(t => t.Enabled) >= MaxActiveTasks)
                return $"Error: {MaxActiveTasks} scheduled tasks already active — cancel stale ones first (list_scheduled_tasks / cancel_scheduled_task).";

            var (createdBy, createdByProfileId) = ResolveCreator(requestedBy, conversationId);
            var task = new AgentScheduledTask
            {
                Instruction = instruction.Trim(),
                DueAtUtc = dueAt,
                RepeatEvery = repeat,
                ConversationId = conversationId,
                CreatedBy = createdBy,
                CreatedByProfileId = createdByProfileId,
                EndsAtUtc = endsAt,
                MaxFires = repeat.HasValue ? maxFires : null,
            };
            V2.TaskGrants.Give(task, allowed, klivesWroteIt);
            tasks[task.Id] = task;
            await PersistAsync(task);
            string budgetNote = "";
            if (repeat.HasValue)
            {
                int limit = await RunsPerDayAsync();
                int wanted = RunsWantedPerDay(repeat.Value);
                if (limit > 0 && wanted > limit)
                    budgetNote = $" It would fire {wanted} times a day, but recurring tasks share {limit} runs a day ({RunsPerDaySetting}): once its share is used it waits until 00:00 UTC.";
            }
            return $"Scheduled task {ShortId(task.Id)}: fires {TemporalFormat.StampWithAge(dueAt)}" +
                   (repeat.HasValue ? $", repeating every {TemporalFormat.Span(repeat.Value)}" : " (one-shot)") +
                   (task.MaxFires is int max ? $", at most {max} times" : "") +
                   (endsAt.HasValue ? $", until {TemporalFormat.Stamp(endsAt.Value)}" : "") +
                   ". It runs as a full agent turn (all tools) and the outcome is reported to Klives." + V2.TaskGrants.Describe(task) + budgetNote;
        }

        /// <summary>
        /// Who a new task acts for: the given sender, else the sender of the conversation's current run. A
        /// task scheduled from inside a scheduled turn keeps that task's creator. A sender that is a
        /// profile's name (unique) is recorded with the profile's id so fire time can check it.
        /// Known gap: a talk-mode turn is queued as "Klives" whoever is speaking (KliveAgentTalkBackend).
        /// </summary>
        private (string? Name, string? ProfileId) ResolveCreator(string? requestedBy, string? conversationId)
        {
            string? name = requestedBy;
            if (string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(conversationId))
            {
                try
                {
                    var runs = service.GetPendingApiResponses(conversationId);
                    name = (runs.FirstOrDefault(r => r.CompletedAt == null) ?? runs.FirstOrDefault())?.SenderName;
                    if (string.Equals(name, "System", StringComparison.Ordinal))
                    {
                        // A run continued after a restart. In a scheduled task's own conversation it acts for
                        // that task's creator, elsewhere for the last person who wrote.
                        var resumed = tasks.Values.FirstOrDefault(t => string.Equals(conversationId, $"scheduled-{t.Id}", StringComparison.OrdinalIgnoreCase));
                        if (resumed != null) return (resumed.CreatedBy, resumed.CreatedByProfileId);
                        name = LastPersonToWrite(runs.Select(r => r.SenderName));
                    }
                }
                catch { }
            }
            if (string.Equals(name, "Scheduler", StringComparison.Ordinal) && currentFiring is { } parent)
                return (parent.CreatedBy, parent.CreatedByProfileId);
            if (string.IsNullOrWhiteSpace(name)) return (null, null);

            var profiles = service.GetActiveServices().OfType<Omnipotent.Profiles.KMProfileManager>().FirstOrDefault();
            var profile = profiles?.Profiles.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            return (name, profile?.UserID);
        }

        /// <summary>The newest sender that is a person rather than the platform itself; null if there is none.</summary>
        internal static string? LastPersonToWrite(IEnumerable<string?> sendersNewestFirst) =>
            sendersNewestFirst.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s) && s is not ("System" or "Scheduler"));

        public async Task<string> CancelAsync(string idOrPrefix)
        {
            if (string.IsNullOrWhiteSpace(idOrPrefix)) return "Error: 'id' is required (from list_scheduled_tasks).";
            var matches = tasks.Values
                .Where(t => t.Enabled && t.Id.StartsWith(idOrPrefix.Trim(), StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 0) return $"No active scheduled task matches '{idOrPrefix}'.";
            if (matches.Count > 1) return $"'{idOrPrefix}' is ambiguous ({matches.Count} matches) — use a longer prefix.";
            var task = matches[0];
            task.Enabled = false;
            task.LastOutcome = $"cancelled at {TemporalFormat.NowStamp()}";
            await PersistAsync(task);
            return $"Cancelled scheduled task {ShortId(task.Id)} (\"{Truncate(task.Instruction, 80)}\", was due {TemporalFormat.StampWithAge(task.DueAtUtc)}).";
        }

        public string Describe()
        {
            var active = tasks.Values.Where(t => t.Enabled).OrderBy(t => t.DueAtUtc).ToList();
            var done = tasks.Values.Where(t => !t.Enabled).OrderByDescending(t => t.LastFiredAt ?? t.CreatedAt).Take(5).ToList();
            if (active.Count == 0 && done.Count == 0)
                return "No scheduled tasks. Create one with schedule_task to act at a future time.";
            var sb = new StringBuilder();
            if (active.Count > 0)
            {
                sb.AppendLine($"{active.Count} active scheduled task(s) (now: {TemporalFormat.NowStamp()}):");
                foreach (var t in active)
                    sb.AppendLine($"[{ShortId(t.Id)}] due {TemporalFormat.StampWithAge(t.DueAtUtc)}" +
                        (t.RepeatEvery.HasValue ? $" · repeats every {TemporalFormat.Span(t.RepeatEvery.Value)}" : "") +
                        (t.RepeatEvery.HasValue && t.EndsAtUtc.HasValue ? $" until {TemporalFormat.Stamp(t.EndsAtUtc.Value)}" : "") +
                        (t.RepeatEvery.HasValue && t.MaxFires.HasValue ? $" (at most {t.MaxFires}×)" : "") +
                        (string.IsNullOrWhiteSpace(t.CreatedBy) ? "" : $" · for {t.CreatedBy}") +
                        (t.FiredCount > 0 ? $" · fired {t.FiredCount}× (last {TemporalFormat.StampWithAge(t.LastFiredAt!.Value)})" : "") +
                        $" — {Truncate(t.Instruction, 140)}");
            }
            if (done.Count > 0)
            {
                sb.AppendLine("Recent completed/cancelled:");
                foreach (var t in done)
                    sb.AppendLine($"[{ShortId(t.Id)}] {(t.FiredCount > 0 ? $"fired {TemporalFormat.StampWithAge(t.LastFiredAt!.Value)}" : "never fired")} — {Truncate(t.Instruction, 100)}" +
                        (string.IsNullOrWhiteSpace(t.LastOutcome) ? "" : $" → {Truncate(t.LastOutcome, 120)}"));
            }
            return sb.ToString().TrimEnd();
        }

        public List<AgentScheduledTask> ListActive() =>
            tasks.Values.Where(t => t.Enabled).OrderBy(t => t.DueAtUtc).ToList();

        /// <summary>For the website: every active task (soonest first), the most recent finished ones, and
        /// which are firing right now. Until 2026-11-11 only the agent's own tools could see these.</summary>
        public object Snapshot(int recentLimit = 20) => BuildSnapshot(tasks.Values, IsFiring, recentLimit);

        internal static object BuildSnapshot(IEnumerable<AgentScheduledTask> source, Func<string, bool> isFiring, int recentLimit)
        {
            var all = source.ToList();
            object View(AgentScheduledTask t) => new
            {
                id = t.Id,
                instruction = t.Instruction,
                dueAtUtc = t.DueAtUtc,
                repeatEverySeconds = t.RepeatEvery.HasValue ? (long?)t.RepeatEvery.Value.TotalSeconds : null,
                createdAt = t.CreatedAt,
                conversationId = t.ConversationId,
                enabled = t.Enabled,
                firing = isFiring(t.Id),
                lastFiredAt = t.LastFiredAt,
                firedCount = t.FiredCount,
                lastOutcome = t.LastOutcome,
                createdBy = t.CreatedBy,
                endsAtUtc = t.EndsAtUtc,
                maxFires = t.MaxFires,
            };
            return new
            {
                active = all.Where(t => t.Enabled).OrderBy(t => t.DueAtUtc).Select(View).ToList(),
                recent = all.Where(t => !t.Enabled)
                    .OrderByDescending(t => t.LastFiredAt ?? t.CreatedAt)
                    .Take(Math.Clamp(recentLimit, 0, 100))
                    .Select(View).ToList(),
                maxActive = MaxActiveTasks,
            };
        }

        /// <summary>Cancels one task by its full id (the page always has it). False when it is not active.</summary>
        public async Task<bool> CancelByIdAsync(string id, string by)
        {
            if (string.IsNullOrWhiteSpace(id) || !tasks.TryGetValue(id.Trim(), out var task) || !task.Enabled) return false;
            task.Enabled = false;
            task.LastOutcome = $"cancelled by {by} at {TemporalFormat.NowStamp()}";
            await PersistAsync(task);
            return true;
        }

        private async Task PersistAsync(AgentScheduledTask task)
        {
            try
            {
                var path = Path.Combine(
                    OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentScheduledTasksDirectory),
                    $"{task.Id}.json");
                await service.GetDataHandler().SerialiseObjectToFile(path, task);
            }
            catch (Exception ex)
            {
                try { await service.ServiceLogError(ex, "[KliveAgent] Failed to persist scheduled task.", false); } catch { }
            }
        }

        private static string ShortId(string id) => string.IsNullOrEmpty(id) || id.Length <= 8 ? id : id[..8];
        private static string Truncate(string s, int max) =>
            string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");
    }
}
