using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Services.OmniscienceV3.Modules.Monitors
{
    /// <summary>
    /// A problem with Omniscience's own data or machinery (X51). <c>kind</c>: source_down, source_stalled, backfill_stalled,
    /// llm_errors, llm_circuit, cache_floor, jobs_dead, tail_stalled (v2's messages have stopped arriving) or module_stalled
    /// (a module has work queued and has finished none for hours). Open while <c>resolvedMs</c> is null.
    /// </summary>
    [Api.ApiContract]
    public sealed record HealthIssueDto(string IssueId, string Kind, string? Subject, string Severity, JsonElement Detail, long FirstMs, long LastMs, long? ResolvedMs);

    [Api.ApiContract]
    public sealed record HealthListDto(IReadOnlyList<HealthIssueDto> Open, IReadOnlyList<HealthIssueDto> Resolved, bool Enabled, long? CheckedAtMs);

    public sealed partial class MonitorsModule
    {
        /// <summary>Statuses a source can be in on purpose (nothing to tell) or while working.</summary>
        private static readonly HashSet<string> Deliberate = new(StringComparer.OrdinalIgnoreCase) { "disabled", "paused", "stopped_by_user", "archived" };
        private static readonly HashSet<string> Working = new(StringComparer.OrdinalIgnoreCase) { "active", "ok", "connected", "idle", "running", "live", "syncing" };

        private sealed record Issue(string Id, string Kind, string? Subject, object Detail, string Severity);

        /// <summary>When this engine first checked its health (the stall checks count from here after a start).</summary>
        private long healthSinceMs;

        private async Task<string?> HealthAsync(JobContext job)
        {
            var ct = job.Cancellation;
            if (!Context.Settings.Get("monitors.health.enabled", true)) return Json(new { skipped = "switched off" });
            long now = Context.Clock.NowMs;
            var issues = new List<Issue>();
            var zone = Context.Settings.KlivesZone;

            // 1. Sources: down, or busy and suddenly silent. What arrived is counted per source and day as it arrives (by
            //    ingest sequence, so a pass reads only the new messages).
            await TrackIngestAsync(ct).ConfigureAwait(false);
            List<(string Id, string Platform, string Kind, string? Label, string Status, string? Detail)> sources;
            using (var corpus = Context.Stores.Corpus.OpenRead())
                sources = corpus.Query(null, "SELECT source_id, platform, kind, label, status, status_detail FROM sources ORDER BY source_id",
                    r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetStringOrNull(3), r.GetString(4), r.GetStringOrNull(5)));
            Dictionary<string, (long Last, Dictionary<string, int> Days)> ingest;
            using (var c = Context.Stores.Intel.OpenRead())
                ingest = c.Query(null, "SELECT source_id, last_ingest_ms, days_json FROM mon_sources", r => (r.GetString(0), r.GetInt64(1), r.GetString(2)))
                    .ToDictionary(x => x.Item1, x => (x.Item2, JsonSerializer.Deserialize<Dictionary<string, int>>(x.Item3) ?? new()), StringComparer.Ordinal);
            double stallHours = Context.Settings.Get("monitors.health.source_stall_hours", 12.0);
            int minDaily = Context.Settings.Get("monitors.health.source_min_daily", 20);
            var today = Zones.LocalDate(now, zone);
            foreach (var s in sources)
            {
                if (Deliberate.Contains(s.Status)) continue;
                if (!Working.Contains(s.Status))
                {
                    issues.Add(new Issue("source_down|" + s.Id, "source_down", s.Id, new { sourceId = s.Id, label = s.Label, platform = s.Platform, status = s.Status, detail = s.Detail }, NoticeSeverity.Attention));
                    continue;
                }
                if (!ingest.TryGetValue(s.Id, out var seen)) continue;
                double week = Enumerable.Range(1, 7).Sum(i => seen.Days.GetValueOrDefault(today.AddDays(-i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))) / 7.0;
                double silentHours = (now - seen.Last) / (double)Hour;
                if (week >= minDaily && silentHours >= stallHours)
                    issues.Add(new Issue("source_stalled|" + s.Id, "source_stalled", s.Id,
                        new { sourceId = s.Id, label = s.Label, platform = s.Platform, lastMessageMs = seen.Last, silentHours = Math.Round(silentHours, 1), usualPerDay = Math.Round(week, 1) }, NoticeSeverity.Attention));
            }

            // 2. Backfills that stopped moving.
            double backfillHours = Context.Settings.Get("monitors.health.backfill_stall_hours", 24.0);
            using (var corpus = Context.Stores.Corpus.OpenRead())
                foreach (var (source, n, oldest) in corpus.Query(null, """
                             SELECT source_id, COUNT(*), MIN(updated_at_ms) FROM ingest_cursors
                             WHERE backward_complete=0 AND COALESCE(state,'') NOT IN ('legacy','done','paused','disabled','complete') AND updated_at_ms < $cut GROUP BY source_id
                             """, r => (r.GetString(0), r.GetInt32(1), r.GetInt64(2)), ("$cut", now - (long)(backfillHours * Hour))))
                    issues.Add(new Issue("backfill_stalled|" + source, "backfill_stalled", source, new { sourceId = source, conversations = n, sinceMs = oldest }, NoticeSeverity.Attention));

            // 3. The model: failures in the last hour, the circuit breaker, and the cache efficiency of background work.
            List<(string Outcome, int N)> outcomes;
            using (var c = Context.Stores.Intel.OpenRead())
                outcomes = c.Query(null, "SELECT outcome, COUNT(*) FROM llm_calls WHERE at_ms >= $h GROUP BY outcome", r => (r.GetString(0), r.GetInt32(1)), ("$h", now - Hour));
            int calls = outcomes.Sum(o => o.N), failed = outcomes.Where(o => o.Outcome != "ok").Sum(o => o.N);
            if (calls >= 10 && failed / (double)calls >= Context.Settings.Get("monitors.health.llm_error_share", 0.3))
                issues.Add(new Issue("llm_errors", "llm_errors", null, new { calls, failed, byOutcome = outcomes.Where(o => o.Outcome != "ok").OrderByDescending(o => o.N).ToDictionary(o => o.Outcome, o => o.N) },
                    NoticeSeverity.Attention));
            if (Context.Llm?.CircuitOpen == true) issues.Add(new Issue("llm_circuit", "llm_circuit", null, new { reason = "The model refused Omniscience's credentials; background model work is paused." }, NoticeSeverity.Urgent));
            // Model calls refused by KliveLLM's own policy (paused from the KliveLLM page, over budget, not allowed to spend):
            // background work waits for it to be lifted, and says so here, instead of failing job after job.
            if (Context.Llm?.HeldReason is { } held)
                issues.Add(new Issue("llm_held", "llm_held", null, new { reason = held, sinceMs = Context.Llm.HeldSinceMs }, NoticeSeverity.Info));

            // The counts every page shows are still being made from a backlog: how far back they are complete.
            Modules.Rollups.RollupModule.RollupCoverageDto? coverage;
            using (var c = Context.Stores.Intel.OpenRead()) coverage = Modules.Rollups.RollupModule.Coverage(c);
            if (coverage != null)
                issues.Add(new Issue("counts_catching_up", "counts_catching_up", null,
                    new { phase = coverage.Phase, countedSinceMs = coverage.CountedSinceMs, backlogChanges = coverage.BacklogChanges, startedAtMs = coverage.StartedAtMs }, NoticeSeverity.Info));
            if (Context.Llm != null)
            {
                // Of what background work sent a second time, how much the provider served from cache: the part prompt
                // assembly decides. The plain hit rate also counts evidence read for the first time, which nothing can
                // serve from a cache, so it stood under this floor whenever extraction was simply busy.
                var (efficiency, samples) = Context.Llm.ResentEfficiency(TimeSpan.FromHours(6), "Background");
                double floor = Context.Settings.Get("monitors.health.cache_floor", 0.5);
                if (samples >= Context.Settings.Get("monitors.health.cache_min_calls", 20) && efficiency < floor)
                    issues.Add(new Issue("cache_floor", "cache_floor", null, new
                    {
                        efficiency = Math.Round(efficiency, 3), floor, calls = samples, hours = 6,
                        hitRate = Math.Round(Context.Llm.CacheEfficiency(TimeSpan.FromHours(6), "Background").Efficiency, 3),
                    }, NoticeSeverity.Attention));
            }

            // 4. Jobs that failed for good in the last day and whose work has not been done since, per module.
            using (var c = Context.Stores.Intel.OpenRead())
                foreach (var group in DeadAndNotRedone(c, now - Day).GroupBy(d => d.Module, StringComparer.Ordinal))
                {
                    var latest = group.OrderByDescending(d => d.FinishedMs).ThenByDescending(d => d.JobId).First();
                    issues.Add(new Issue("jobs_dead|" + group.Key, "jobs_dead", group.Key,
                        new { moduleId = group.Key, jobs = group.Count(), lastMs = latest.FinishedMs, lastError = latest.Error is { Length: > 300 } e ? e[..300] : latest.Error }, NoticeSeverity.Attention));
                }

            // 5. Work that is queued and going nowhere, from the job counters (a few dozen rows). Two days after launch the
            //    tail of v2's messages had not completed for nine hours and the deduction sweep not at all, each waiting
            //    behind another module's backlog, and nothing said so: every job in sight was merely "queued".
            double moduleStallHours = Context.Settings.Get("monitors.health.module_stall_hours", 6.0);
            double tailStallMinutes = Context.Settings.Get("monitors.health.tail_stall_minutes", 30.0);
            // Measured from the last success, or from this engine's first check when that is later: a module is given the
            // full time after every start before it is called stalled. A job that is running is not stalled (one that hangs
            // is stopped by the lane's own watch).
            if (healthSinceMs == 0) healthSinceMs = now;
            // Since when each module's next job has been ready to run. A job waiting for its start time (a schedule, a
            // retry backing off) is not waiting on anyone.
            var readySince = Context.Jobs.WaitingHeads().GroupBy(h => h.Module, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Min(h => h.ReadySinceMs), StringComparer.Ordinal);
            foreach (var (module, stats) in Context.Jobs.ModuleStats())
            {
                if (stats.Leased > 0) continue;
                long since = Math.Max(stats.LastSucceededMs ?? 0, healthSinceMs);
                if (module == Storage.Legacy.LegacyImportModule.ModuleId)
                {
                    // The only way messages reach this engine until Discord capture is switched on. It is due every two
                    // minutes, so with none completed for this long it has stopped, queued or not.
                    if (Context.Settings.Get(Storage.Legacy.LegacyImportModule.EnabledSetting, true) && now - since >= (long)(tailStallMinutes * 60_000))
                        issues.Add(new Issue("tail_stalled", "tail_stalled", module,
                            new { moduleId = module, lastSucceededMs = stats.LastSucceededMs, minutes = Math.Round((now - since) / 60_000.0), queued = stats.Queued }, NoticeSeverity.Urgent));
                    continue;
                }
                // Stalled: a job has been ready all that time, and the module finished nothing in it. (A backlog that is
                // being worked through has old jobs waiting too, but it keeps finishing others.)
                if (!readySince.TryGetValue(module, out long ready)) continue;
                long waiting = now - Math.Max(ready, since);
                if (waiting >= (long)(moduleStallHours * Hour))
                    issues.Add(new Issue("module_stalled|" + module, "module_stalled", module,
                        new { moduleId = module, queued = stats.Queued, lastSucceededMs = stats.LastSucceededMs, hours = Math.Round(waiting / (double)Hour, 1) }, NoticeSeverity.Attention));
            }

            // 6. What parts of the engine say stands in their own way (no room for a backup, handlers that would not stop).
            foreach (var p in Kernel.ModuleProblems.Open(Context.Stores.Intel))
            {
                object detail;
                try { detail = JsonSerializer.Deserialize<JsonElement>(p.DetailJson); }
                catch (JsonException) { detail = p.DetailJson; }
                issues.Add(new Issue($"module_problem|{p.ModuleId}|{p.Problem}", "module_problem", p.ModuleId,
                    new { moduleId = p.ModuleId, problem = p.Problem, sinceMs = p.SinceMs, lastMs = p.LastMs, detail }, p.Severity == NoticeSeverity.Urgent ? NoticeSeverity.Urgent : NoticeSeverity.Attention));
            }

            // Open what is new, keep what is still there, close what went away. A problem that comes back is told again.
            var open = new Dictionary<string, (long First, long? Resolved)>(StringComparer.Ordinal);
            using (var c = Context.Stores.Intel.OpenRead())
                foreach (var (id, first, resolved) in c.Query(null, "SELECT issue_id, first_ms, resolved_ms FROM mon_health", r => (r.GetString(0), r.GetInt64(1), r.GetInt64OrNull(2))))
                    open[id] = (first, resolved);
            bool IsOpen(Issue issue) => open.TryGetValue(issue.Id, out var row) && row.Resolved == null;
            await Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                var current = issues.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var issue in issues.Where(IsOpen))
                    c.Exec(tx, "UPDATE mon_health SET detail_json=$d, severity=$s, last_ms=$n WHERE issue_id=$i", ("$d", Json(issue.Detail)), ("$s", issue.Severity), ("$n", now), ("$i", issue.Id));
                foreach (var (id, row) in open.Where(o => o.Value.Resolved == null && !current.Contains(o.Key)))
                    c.Exec(tx, "UPDATE mon_health SET resolved_ms=$n WHERE issue_id=$i", ("$n", now), ("$i", id));
                SetState(c, tx, "health_checked_ms", now);
            }, ct).ConfigureAwait(false);
            int notified = 0;
            foreach (var issue in issues.Where(i => !IsOpen(i)))
            {
                // Told, then opened: an open problem is not told again, so one opened first and then not told never would be.
                // The id is this opening's, whichever pass tells it: it changes only once the problem was opened and resolved, so
                // a pass that failed after the notice was taken does not tell it again.
                long lastResolved = open.TryGetValue(issue.Id, out var before) ? before.Resolved ?? 0 : 0;
                if (await FireAsync($"x51|{issue.Id}|{lastResolved.ToString(CultureInfo.InvariantCulture)}", "data_health", null, null, null, null, now,
                        new { issueId = issue.Id, issue = issue.Kind, subject = issue.Subject, detail = issue.Detail }, issue.Severity, false, ct).ConfigureAwait(false))
                    notified++;
                await Context.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, """
                    INSERT INTO mon_health(issue_id, kind, subject, detail_json, severity, first_ms, last_ms, resolved_ms) VALUES($i,$k,$sub,$d,$s,$n,$n,NULL)
                    ON CONFLICT(issue_id) DO UPDATE SET detail_json=excluded.detail_json, severity=excluded.severity, first_ms=excluded.first_ms, last_ms=excluded.last_ms, resolved_ms=NULL
                    """, ("$i", issue.Id), ("$k", issue.Kind), ("$sub", issue.Subject), ("$d", Json(issue.Detail)), ("$s", issue.Severity), ("$n", now)), ct).ConfigureAwait(false);
            }
            return Json(new { open = issues.Count, notified });
        }

        /// <summary>Counts what each source brought per day (Klives's days, last eight kept), reading only messages that are new since the last pass.</summary>
        private async Task TrackIngestAsync(CancellationToken ct)
        {
            long now = Context.Clock.NowMs;
            var zone = Context.Settings.KlivesZone;
            long cursor = State("ingest_seq");
            if (cursor == 0)
                using (var corpus = Context.Stores.Corpus.OpenRead())
                    cursor = Math.Max(0, FirstChangeAtOrAfter(corpus, now - 8 * Day, ChangeLog.MaxSeq(corpus)) - 1);
            var tally = new Dictionary<string, (long Last, Dictionary<string, int> Days)>(StringComparer.Ordinal);
            using (var c = Context.Stores.Intel.OpenRead())
                foreach (var (id, last, days) in c.Query(null, "SELECT source_id, last_ingest_ms, days_json FROM mon_sources", r => (r.GetString(0), r.GetInt64(1), r.GetString(2))))
                    tally[id] = (last, JsonSerializer.Deserialize<Dictionary<string, int>>(days) ?? new());
            // What v2 hands over is counted where it is handed over: the tail reads v2's messages in the order v2 stored
            // them and keeps its place, so how far that place moved is how many messages v2 brought, and when it last
            // moved is when v2 last brought one. A message is credited to the best source that has it, and once
            // KliveBot captures Discord itself that is KliveBot for nearly everything v2 also brings: counted by credit,
            // v2 "fell silent" the day capture was switched on, with its tail completing every two minutes and
            // importing what the bot cannot see (22 Nov 2026: "silent for 16.7 hours", ten messages imported that day).
            var (legacyPlace, legacyAt) = LegacyHandOver();
            bool legacyByPlace = legacyPlace > 0;
            long legacySeen = legacyByPlace ? State("legacy_rowid") : 0;
            bool changed = false;
            for (int pass = 0; pass < 20; pass++)
            {
                ct.ThrowIfCancellationRequested();
                List<(string Source, long Seq, long At)> rows;
                using (var corpus = Context.Stores.Corpus.OpenRead())
                    rows = corpus.Query(null, "SELECT best_source_id, ingest_seq, ingested_at_ms FROM messages WHERE ingest_seq > $c ORDER BY ingest_seq LIMIT 20000",
                        r => (r.GetString(0), r.GetInt64(1), r.GetInt64(2)), ("$c", cursor));
                if (rows.Count == 0) break;
                foreach (var (source, _, at) in rows)
                {
                    if (legacyByPlace && source == CorpusIds.LegacySourceId) continue;
                    var t = tally.TryGetValue(source, out var known) ? known : (Last: 0L, Days: new Dictionary<string, int>(StringComparer.Ordinal));
                    string day = Zones.LocalDate(at, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    t.Days[day] = t.Days.GetValueOrDefault(day) + 1;
                    tally[source] = (Math.Max(t.Last, at), t.Days);
                }
                cursor = rows[^1].Seq;
                changed = true;
                if (rows.Count < 20000) break;
            }
            if (legacyByPlace)
            {
                var t = tally.TryGetValue(CorpusIds.LegacySourceId, out var known) ? known : (Last: 0L, Days: new Dictionary<string, int>(StringComparer.Ordinal));
                // The first look only takes the place: everything before it was the migration, not a day's messages.
                if (legacySeen > 0 && legacyPlace > legacySeen)
                {
                    string day = Zones.LocalDate(legacyAt, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    t.Days[day] = (int)Math.Min(int.MaxValue, t.Days.GetValueOrDefault(day) + (legacyPlace - legacySeen));
                }
                if (legacyPlace != legacySeen || legacyAt > t.Last)
                {
                    tally[CorpusIds.LegacySourceId] = (Math.Max(t.Last, legacyAt), t.Days);
                    changed = true;
                }
            }
            if (!changed && State("ingest_seq") != 0) return;
            string oldest = Zones.LocalDate(now, zone).AddDays(-8).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            long final = cursor;
            await Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                foreach (var (source, (last, days)) in tally)
                {
                    var kept = days.Where(d => string.CompareOrdinal(d.Key, oldest) >= 0).ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal);
                    c.Exec(tx, "INSERT INTO mon_sources(source_id, last_ingest_ms, days_json) VALUES($s,$l,$d) ON CONFLICT(source_id) DO UPDATE SET last_ingest_ms=excluded.last_ingest_ms, days_json=excluded.days_json",
                        ("$s", source), ("$l", last), ("$d", JsonSerializer.Serialize(kept)));
                }
                SetState(c, tx, "ingest_seq", Math.Max(final, 1));
                if (legacyByPlace) SetState(c, tx, "legacy_rowid", legacyPlace);
            }, ct).ConfigureAwait(false);
        }

        /// <summary>How far the tail of v2's messages has read (v2's own row number) and when it last read one; zeros
        /// when it has never read any.</summary>
        private (long Place, long AtMs) LegacyHandOver()
        {
            using var corpus = Context.Stores.Corpus.OpenRead();
            return corpus.Query(null, "SELECT last_rowid, updated_at_ms FROM legacy_import_state WHERE table_name='messages'", r => (r.GetInt64(0), r.GetInt64(1))).FirstOrDefault();
        }

        /// <summary>How many later jobs of a kind are looked at for one that did a dead job's work again.</summary>
        private const int RedoneLookAhead = 200;

        /// <summary>
        /// The jobs that failed for good since <paramref name="sinceMs"/> and whose work has not been done since. A job
        /// of a recurring kind (a sweep, a sample, a nightly build) carries the same key every time it is queued: when a
        /// later one with that key has succeeded, the work the dead one stood for is done, and "failed for good" is no
        /// longer true of it. It used to be told for a day all the same (22 Nov 2026: the classifier's sampling job,
        /// dead at 07:10, done again five times by the afternoon and still a problem on the Health page).
        /// </summary>
        private static List<(string Module, long JobId, long FinishedMs, string? Error)> DeadAndNotRedone(SqliteConnection intel, long sinceMs)
        {
            var dead = intel.Query(null, "SELECT job_id, module_id, kind, dedupe_key, finished_at_ms, error_message FROM jobs WHERE state='dead' AND finished_at_ms >= $d ORDER BY job_id",
                r => (Id: r.GetInt64(0), Module: r.GetString(1), Kind: r.GetString(2), Key: r.GetStringOrNull(3), Finished: r.GetInt64(4), Error: r.GetStringOrNull(5)), ("$d", sinceMs));
            var open = new List<(string, long, long, string?)>();
            foreach (var d in dead)
            {
                // Later jobs of the same kind, in the order they were queued, through the index that holds exactly that;
                // a bounded look, so a kind with a job per attachment costs no more than a recurring one.
                bool redone = d.Key != null && intel.Scalar<long?>(null, """
                    SELECT 1 FROM (SELECT state, dedupe_key, finished_at_ms FROM jobs WHERE module_id=$m AND kind=$k AND job_id > $id ORDER BY job_id LIMIT $n)
                    WHERE state='succeeded' AND dedupe_key=$key AND finished_at_ms >= $f LIMIT 1
                    """, ("$m", d.Module), ("$k", d.Kind), ("$id", d.Id), ("$n", RedoneLookAhead), ("$key", d.Key), ("$f", d.Finished)) != null;
                if (!redone) open.Add((d.Module, d.Id, d.Finished, d.Error));
            }
            return open;
        }

        public HealthListDto Health()
        {
            long now = Context.Clock.NowMs;
            using var c = Context.Stores.Intel.OpenRead();
            var rows = c.Query(null, "SELECT issue_id, kind, subject, severity, detail_json, first_ms, last_ms, resolved_ms FROM mon_health WHERE resolved_ms IS NULL OR resolved_ms >= $w ORDER BY first_ms DESC, issue_id",
                r =>
                {
                    using var doc = JsonDocument.Parse(r.GetString(4));
                    return new HealthIssueDto(r.GetString(0), r.GetString(1), r.GetStringOrNull(2), r.GetString(3), doc.RootElement.Clone(), r.GetInt64(5), r.GetInt64(6), r.GetInt64OrNull(7));
                }, ("$w", now - 7 * Day));
            long? checkedAt = c.Scalar<long?>(null, "SELECT value FROM mon_state WHERE name='health_checked_ms'");
            return new HealthListDto(rows.Where(r => r.ResolvedMs == null).ToList(), rows.Where(r => r.ResolvedMs != null).ToList(), Context.Settings.Get("monitors.health.enabled", true), checkedAt);
        }
    }
}
