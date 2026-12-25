using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using System.Text;

namespace Omnipotent.Services.OmniDefence
{
    /// <summary>
    /// The overview's windowed counts, carried from one build to the next. Each build used to walk the
    /// last seven days of the request log, the last 24 hours of it twice more, and all of auth_events,
    /// every 15 seconds. A build now reads the rows added since the one before it, and the rows that
    /// have aged out of a window since then.
    ///
    /// Source of truth: the tables <c>requests</c> and <c>auth_events</c>. Nothing but the overview page
    /// reads these counts: gate, scoring and blocking never do.
    ///
    /// Who changes those tables, and how it gets here:
    /// - Inserts (InsertRequestsAsync, InsertRequestAsync, InsertAuthEventAsync). Ids only grow and one
    ///   writer commits at a time, so "id above the last one counted" finds every new row, whatever
    ///   its utc_ts; the row is then counted in the windows its utc_ts falls in.
    /// - The retention pass (DeleteOldRequestsAsync), the only delete. It may take a row before it was
    ///   subtracted here, so it moves <see cref="OmniDefenceStore.RequestLogDeletes"/> and the next
    ///   build counts in full, unless the pass only took rows older than the counted week
    ///   (<see cref="OmniDefenceStore.RequestLogDeletedBefore"/>): those are in no window.
    /// - Updates: the query scrub, the body scrub and the body strip touch no counted column (utc_ts,
    ///   route, status_code, deny_reason, request_origin, profile_id, client_page). The settings scrub
    ///   clears client_page, but only while the store opens, before anything is counted.
    /// - Anything outside this process: a highest id lower than the one counted is seen at once, any
    ///   other change by the full count every <see cref="RecountEvery"/>, which is compared with the
    ///   running counts, logged when they differ, and takes their place.
    ///
    /// The counts are also saved, in the table <c>overview_counts</c> of the same database, so that a
    /// start carries them on instead of counting the week again. Written only by <see cref="SaveAsync"/>:
    /// after a full count, every <see cref="SaveEvery"/> and when the service stops. Removed in the same
    /// transaction by whatever would make them wrong: the retention pass with its first rows, and the
    /// settings scrub. Used at most <see cref="RecountEvery"/> after the full count they stem from, and
    /// refused when anything about them does not fit the log (<see cref="LoadSaved"/>). The way back to
    /// the tables alone is the setting OmniDefence_OverviewRunningCounts: off, nothing here is read.
    /// </summary>
    internal sealed class OmniDefenceOverviewCounts
    {
        internal const string AddedRequestsSql =
            "SELECT utc_ts, " + DeniedSql + ", CAST(route AS BLOB), CAST(" + OmniDefenceRoutes.DerivedRequestOriginSql + " AS BLOB) FROM requests NOT INDEXED WHERE id > $after";
        internal const string LeftTheDaySql =
            "SELECT " + DeniedSql + ", CAST(route AS BLOB), CAST(" + OmniDefenceRoutes.DerivedRequestOriginSql + " AS BLOB) FROM requests INDEXED BY ix_requests_ts WHERE utc_ts >= $from AND utc_ts < $to AND id <= $through";
        internal const string LeftTheWeekSql =
            "SELECT utc_ts, " + DeniedSql + " FROM requests INDEXED BY ix_requests_ts WHERE utc_ts >= $from AND utc_ts < $to AND id <= $through";
        internal const string AddedAuthSql =
            "SELECT COUNT(*), COALESCE(SUM(CASE WHEN utc_ts >= $day AND " + OmniDefenceRoutes.UnauthEventSql + " THEN 1 ELSE 0 END), 0) FROM auth_events NOT INDEXED WHERE id > $after";
        internal const string AuthLeftTheDaySql =
            "SELECT COUNT(*) FROM auth_events INDEXED BY ix_auth_ts WHERE utc_ts >= $from AND utc_ts < $to AND id <= $through AND " + OmniDefenceRoutes.UnauthEventSql;

        private const string DeniedSql = "(deny_reason IS NOT NULL OR status_code >= 400)";
        private const string AllRoutesSql =
            "SELECT CAST(route AS BLOB), COUNT(*) FROM requests INDEXED BY ix_requests_ts WHERE utc_ts >= $t GROUP BY route";
        private const string AllOriginsSql =
            "SELECT CAST(origin AS BLOB), COUNT(*) FROM (SELECT " + OmniDefenceRoutes.DerivedRequestOriginSql + " AS origin FROM requests INDEXED BY ix_requests_ts WHERE utc_ts >= $t) GROUP BY origin";

        /// <summary>
        /// Most distinct routes of the last 24 hours kept in memory, and most characters of them: anyone
        /// can request made-up paths. Past either, "busiest routes today" is read from the log as before
        /// until a full count finds fewer; every other count is still carried.
        /// </summary>
        internal const int MaxRoutes = 50_000;
        internal const long MaxRouteChars = 8_000_000;

        /// <summary>What a build shows. The lists are shaped as OmniDefenceStore.QueryAsync returns them.</summary>
        internal sealed record View(OmniDefenceRoutes.RequestWindow Window, List<Dictionary<string, object?>> AuthCounts,
            List<Dictionary<string, object?>> TopRoutes, List<Dictionary<string, object?>> Origins);

        private sealed class Counts
        {
            public long Deletes, ThroughId, AuthThroughId, Week, Day;
            /// <summary>The lowest id in the log: it moves when the oldest rows are deleted.</summary>
            public long FirstId;
            /// <summary>When the log was last counted in full, in Unix milliseconds: it must mean the same after a restart.</summary>
            public long CountedAtMs;
            public long Requests7d, Requests24h, Denied24h, AuthEvents, Unauth24h;
            public readonly SortedDictionary<long, (long Requests, long Denied)> Hours = new();
            public readonly Dictionary<string, long> Origins = new(StringComparer.Ordinal);
            /// <summary>Null once there were too many to keep.</summary>
            public Dictionary<string, long>? Routes = new(StringComparer.Ordinal);
            public long RouteChars;
        }

        private readonly OmniDefenceStore store;
        private readonly SemaphoreSlim gate = new(1, 1);
        private Counts? counts;

        public OmniDefenceOverviewCounts(OmniDefenceStore store) => this.store = store;

        /// <summary>
        /// How long the counts are carried, restarts included, before the log is counted in full and
        /// compared. It was 3 hours; one such count can take minutes on a busy disk.
        /// </summary>
        internal TimeSpan RecountEvery { get; set; } = TimeSpan.FromHours(24);
        /// <summary>How often the carried counts are saved. A start reads the rows added since: a few hundred an hour.</summary>
        internal TimeSpan SaveEvery { get; set; } = TimeSpan.FromHours(1);
        /// <summary>Most bytes saved. Past it the routes are left out and counted once, over their one day, after a start.</summary>
        internal int MaxSavedBytes { get; set; } = 256 * 1024;
        /// <summary>
        /// Full counts wait for this. At a start it is the loading of the fingerprints, which share the
        /// background read slot: requests are classified only once those are in, the page can wait.
        /// </summary>
        internal Task FullCountsAfter { get; set; } = Task.CompletedTask;
        internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;
        internal int RouteLimit { get; set; } = MaxRoutes;

        /// <summary>Builds that counted the log in full.</summary>
        public long FullCounts { get; private set; }
        /// <summary>Times the running counts were found wrong, and what was wrong the last time.</summary>
        public long Differences { get; private set; }
        public string? LastDifference { get; private set; }
        /// <summary>Request rows the last build read to carry the counts forward; 0 if it counted in full.</summary>
        public long LastRowsRead { get; private set; }

        // The saved counts are looked at once, by the first build after a start.
        private bool savedLookedAt;

        /// <summary>Drops the counts; the next read counts in full.</summary>
        public void Forget()
        {
            savedLookedAt = true;
            Volatile.Write(ref counts, null);
        }

        public async Task<View> ReadAsync(long week, long day)
        {
            await gate.WaitAsync();
            try
            {
                // Taken out while they change: a read that fails half-way leaves none, and the next counts in full.
                Counts? held = Interlocked.Exchange(ref counts, null);
                LastRowsRead = 0;

                // Which slot is chosen before one is taken. Carrying on is short and uses the slots people
                // read with; a full count can take minutes and uses the background one. A carry that fails
                // has given its slot back before the count asks for the other: neither is held for both.
                View? view = null;
                if (held != null ? !IsDue(held.CountedAtMs) : !savedLookedAt)
                {
                    view = await store.WithReadAsync(conn => Task.FromResult(CarryOn(conn, held, week, day)));
                    savedLookedAt = true;
                    if (view == null) held = null;
                }
                if (view == null)
                {
                    await FullCountsAfter;
                    view = await store.WithBackgroundReadAsync(conn => CountInFullAsync(conn, held, week, day));
                }
                await SaveIfDueAsync();
                return view;
            }
            finally { gate.Release(); }
        }

        /// <summary>A clock set back makes the age negative: count again rather than carry for longer than allowed.</summary>
        private bool IsDue(long countedAtMs)
        {
            double age = UtcNow().ToUnixTimeMilliseconds() - countedAtMs;
            return age < 0 || age >= RecountEvery.TotalMilliseconds;
        }

        /// <summary>The log as one transaction sees it. <c>Settled</c>: no delete pass was under way when it began.</summary>
        private readonly record struct LogState(long FirstId, long MaxId, long MaxAuthId, long Deletes, long DeletedBefore, bool Settled);

        private LogState Look(SqliteConnection conn)
        {
            // Every read of the transaction sees the log as it was at the first one. The delete counter is
            // read on both sides of that moment: equal and even means no delete pass was under way at it.
            long deletes = store.RequestLogDeletes;
            long maxId = Scalar(conn, "SELECT COALESCE(MAX(id), 0) FROM requests");
            long firstId = Scalar(conn, "SELECT COALESCE(MIN(id), 0) FROM requests");
            long maxAuthId = Scalar(conn, "SELECT COALESCE(MAX(id), 0) FROM auth_events");
            bool settled = deletes % 2 == 0 && store.RequestLogDeletes == deletes;
            // Set before a pass deletes its first row, so it covers every delete this transaction can see.
            return new LogState(firstId, maxId, maxAuthId, deletes, store.RequestLogDeletedBefore, settled);
        }

        /// <summary>Whether these counts can be moved to this state of the log. A clock set back would bring rows back into the windows.</summary>
        private static bool CanCarry(Counts held, LogState log, long week, long day)
            => ((log.Settled && held.Deletes == log.Deletes) || log.DeletedBefore <= held.Week)
                && log.MaxId >= held.ThroughId && log.MaxAuthId >= held.AuthThroughId && day >= held.Day && week >= held.Week;

        /// <summary>The held counts, or after a start the saved ones, moved to the log as it is now. Null: count in full.</summary>
        private View? CarryOn(SqliteConnection conn, Counts? held, long week, long day)
        {
            using var transaction = conn.BeginTransaction(deferred: true);
            LogState log = Look(conn);
            bool saved = held == null;
            held ??= LoadSaved(conn, log, week, day);
            if (held == null || !CanCarry(held, log, week, day)) return null;
            if (!Advance(conn, held, log.MaxId, log.MaxAuthId, week, day))
            {
                Report("a count fell below zero");
                return null;
            }
            if (saved && held.Routes == null) CountRoutes(conn, held, day);
            View view = Show(conn, held);
            Keep(held, log);
            return view;
        }

        /// <summary>Counts the windows from the log, and compares <paramref name="held"/> with what it finds.</summary>
        private async Task<View> CountInFullAsync(SqliteConnection conn, Counts? held, long week, long day)
        {
            using var transaction = conn.BeginTransaction(deferred: true);
            LogState log = Look(conn);
            bool carried = held != null && CanCarry(held, log, week, day);
            if (carried && !Advance(conn, held!, log.MaxId, log.MaxAuthId, week, day))
            {
                Report("a count fell below zero");
                carried = false;
            }
            Counts fresh = await CountAsync(conn, log.MaxId, log.MaxAuthId, week, day);
            if (carried && Difference(held!, fresh) is string difference) Report(difference);
            LastRowsRead = 0;
            View view = Show(conn, fresh);
            Keep(fresh, log);
            return view;
        }

        /// <summary>Holds the counts for the next build, unless a delete pass was changing their windows while they were read.</summary>
        private void Keep(Counts c, LogState log)
        {
            c.FirstId = log.FirstId;
            c.Deletes = log.Deletes;
            if (log.Settled || log.DeletedBefore <= c.Week) Volatile.Write(ref counts, c);
        }

        // -------- Saving --------

        private const int SavedVersion = 1;
        private static readonly TimeSpan SaveRetryDelay = TimeSpan.FromMinutes(5);
        // A route can be any text a caller sends, "$type" included: every key is only a key.
        private static readonly JsonSerializerSettings SavedJson = new() { MetadataPropertyHandling = MetadataPropertyHandling.Ignore };

        /// <summary>The counts as saved. Hours are [start, requests, denied]. No routes: too many, count them after the load.</summary>
        private sealed class Saved
        {
            public int Version;
            public long FirstId, ThroughId, AuthThroughId, Week, Day, CountedAtMs;
            public long Requests7d, Requests24h, Denied24h, AuthEvents, Unauth24h;
            public List<long[]>? Hours;
            public Dictionary<string, long>? Origins;
            public Dictionary<string, long>? Routes;
        }

        // What the last save held and when it was, and when a failed one may be tried again.
        private long savedCountedAtMs = -1, savedDeletes = -1, savedTick, saveRetryTick = long.MinValue;

        private async Task SaveIfDueAsync()
        {
            Counts? c = Volatile.Read(ref counts);
            long tick = Environment.TickCount64;
            if (c == null || tick < saveRetryTick) return;
            // A finished delete pass has removed the saved copy, so it is written again.
            if (c.CountedAtMs == savedCountedAtMs && c.Deletes == savedDeletes && tick - savedTick < SaveEvery.TotalMilliseconds) return;
            try { await SaveAsync(c); }
            catch (Exception ex)
            {
                // The overview itself is fine; only the next start would have to count again.
                saveRetryTick = tick + (long)SaveRetryDelay.TotalMilliseconds;
                try { Omnipotent.Logging.OmniLogging.LogErrorStatic("OmniDefence", ex, "The overview's running counts could not be saved; tried again in 5 minutes."); } catch { }
            }
        }

        /// <summary>Saves the counts as the service stops. Never waits for a build that is still counting: the last hourly save then stands.</summary>
        internal async Task SaveOnStopAsync()
        {
            if (!await gate.WaitAsync(TimeSpan.FromSeconds(1))) return;
            try { if (Volatile.Read(ref counts) is { } c) await SaveAsync(c); }
            finally { gate.Release(); }
        }

        /// <summary>The caller holds <see cref="gate"/>, so the counts do not move while they are written out.</summary>
        private async Task SaveAsync(Counts c)
        {
            if (c.Deletes % 2 != 0 || store.RequestLogDeletes != c.Deletes) return; // a delete pass: the next build tries again
            string text = c.RouteChars > MaxSavedBytes ? "" : Write(c, withRoutes: true);
            if (text.Length == 0 || Encoding.UTF8.GetByteCount(text) > MaxSavedBytes) text = Write(c, withRoutes: false);
            if (Encoding.UTF8.GetByteCount(text) <= MaxSavedBytes && !await store.SaveOverviewCountsAsync(text, c.Deletes)) return;
            savedCountedAtMs = c.CountedAtMs;
            savedDeletes = c.Deletes;
            savedTick = Environment.TickCount64;
        }

        private static string Write(Counts c, bool withRoutes) => JsonConvert.SerializeObject(new Saved
        {
            Version = SavedVersion,
            FirstId = c.FirstId, ThroughId = c.ThroughId, AuthThroughId = c.AuthThroughId, Week = c.Week, Day = c.Day, CountedAtMs = c.CountedAtMs,
            Requests7d = c.Requests7d, Requests24h = c.Requests24h, Denied24h = c.Denied24h, AuthEvents = c.AuthEvents, Unauth24h = c.Unauth24h,
            Hours = c.Hours.Select(hour => new[] { hour.Key, hour.Value.Requests, hour.Value.Denied }).ToList(),
            Origins = c.Origins,
            Routes = withRoutes ? c.Routes : null,
        }, SavedJson);

        /// <summary>
        /// The saved counts, or null when there are none or they do not fit this log. Read in the same
        /// transaction as the log: a copy that is still there says no delete pass has touched the log
        /// since, as a pass removes it before its first row goes. The lowest id says the same about a
        /// build of this service that does not know the copy.
        /// </summary>
        private Counts? LoadSaved(SqliteConnection conn, LogState log, long week, long day)
        {
            if (!log.Settled) return null;
            Saved? saved;
            using (var reader = Read(conn, OmniDefenceStore.SavedOverviewCountsSql))
            {
                if (!reader.Read() || reader.IsDBNull(0)) return null;
                try { saved = JsonConvert.DeserializeObject<Saved>(reader.GetString(0), SavedJson); }
                catch { return null; } // not readable: count in full
            }
            if (saved is not { Version: SavedVersion, Hours: not null, Origins: not null }
                || saved.Hours.Any(hour => hour is not { Length: 3 })
                || IsDue(saved.CountedAtMs)
                || log.FirstId != saved.FirstId || log.MaxId < saved.ThroughId || log.MaxAuthId < saved.AuthThroughId
                || day < saved.Day || week < saved.Week) return null;

            var c = new Counts
            {
                Deletes = log.Deletes, FirstId = saved.FirstId, ThroughId = saved.ThroughId, AuthThroughId = saved.AuthThroughId,
                Week = saved.Week, Day = saved.Day, CountedAtMs = saved.CountedAtMs,
                Requests7d = saved.Requests7d, Requests24h = saved.Requests24h, Denied24h = saved.Denied24h,
                AuthEvents = saved.AuthEvents, Unauth24h = saved.Unauth24h,
            };
            foreach (long[] hour in saved.Hours) c.Hours[hour[0]] = (hour[1], hour[2]);
            foreach (var (origin, hits) in saved.Origins) c.Origins[origin] = hits;
            if (saved.Routes == null) c.Routes = null;
            else foreach (var (route, hits) in saved.Routes) AddRoute(c, route, hits);
            return c;
        }

        // -------- Carrying forward --------

        /// <summary>Moves the counts to the log and windows as they are now. False if they turn out not to add up.</summary>
        private bool Advance(SqliteConnection conn, Counts c, long maxId, long maxAuthId, long week, long day)
        {
            long rows = 0;
            // First what left the windows, from the rows already counted: a row added since with an old
            // utc_ts was never in them.
            if (week > c.Week)
            {
                using var reader = Read(conn, LeftTheWeekSql, ("$from", c.Week), ("$to", week), ("$through", c.ThroughId));
                while (reader.Read())
                {
                    rows++;
                    if (!AddToWeek(c, reader.GetInt64(0), IsTrue(reader, 1), -1)) return false;
                }
            }
            if (day > c.Day)
            {
                using (var reader = Read(conn, LeftTheDaySql, ("$from", c.Day), ("$to", day), ("$through", c.ThroughId)))
                {
                    while (reader.Read())
                    {
                        rows++;
                        if (!AddToDay(c, IsTrue(reader, 0), Key(reader, 1), Key(reader, 2), -1)) return false;
                    }
                }
                c.Unauth24h -= Scalar(conn, AuthLeftTheDaySql, ("$from", c.Day), ("$to", day), ("$through", c.AuthThroughId));
                if (c.Unauth24h < 0) return false;
            }

            if (maxId > c.ThroughId)
            {
                using var reader = Read(conn, AddedRequestsSql, ("$after", c.ThroughId));
                while (reader.Read())
                {
                    rows++;
                    long ts = reader.GetInt64(0);
                    bool denied = IsTrue(reader, 1);
                    if (ts >= week) AddToWeek(c, ts, denied, 1);
                    if (ts >= day) AddToDay(c, denied, Key(reader, 2), Key(reader, 3), 1);
                }
            }
            if (maxAuthId > c.AuthThroughId)
            {
                using var reader = Read(conn, AddedAuthSql, ("$after", c.AuthThroughId), ("$day", day));
                reader.Read();
                c.AuthEvents += reader.GetInt64(0);
                c.Unauth24h += reader.GetInt64(1);
            }

            c.ThroughId = maxId;
            c.AuthThroughId = maxAuthId;
            c.Week = week;
            c.Day = day;
            LastRowsRead = rows;
            return true;
        }

        private static bool AddToWeek(Counts c, long ts, bool denied, int change)
        {
            c.Requests7d += change;
            long hour = ts - ts % 3600;
            c.Hours.TryGetValue(hour, out var was);
            var now = (Requests: was.Requests + change, Denied: was.Denied + (denied ? change : 0));
            if (now.Requests == 0) c.Hours.Remove(hour);
            else c.Hours[hour] = now;
            return now.Requests >= 0 && now.Denied >= 0 && now.Denied <= now.Requests;
        }

        private bool AddToDay(Counts c, bool denied, string route, string origin, int change)
        {
            c.Requests24h += change;
            if (denied) c.Denied24h += change;
            return Add(c.Origins, origin, change) && AddRoute(c, route, change) && c.Denied24h >= 0;
        }

        private static bool Add(Dictionary<string, long> to, string key, long change)
        {
            to.TryGetValue(key, out long was);
            if (was + change == 0) to.Remove(key);
            else to[key] = was + change;
            return was + change >= 0;
        }

        private bool AddRoute(Counts c, string route, long change)
        {
            if (c.Routes == null) return true;
            int before = c.Routes.Count;
            bool addsUp = Add(c.Routes, route, change);
            c.RouteChars += (c.Routes.Count - before) * (long)route.Length;
            // The SQL shows a route with a NUL in it by its own rules: leave it to the SQL.
            if (c.Routes.Count > RouteLimit || c.RouteChars > MaxRouteChars || route.Contains('\0')) c.Routes = null;
            return addsUp;
        }

        // -------- Counting in full --------

        private async Task<Counts> CountAsync(SqliteConnection conn, long maxId, long maxAuthId, long week, long day)
        {
            var c = new Counts { ThroughId = maxId, AuthThroughId = maxAuthId, Week = week, Day = day, CountedAtMs = UtcNow().ToUnixTimeMilliseconds() };
            var window = await OmniDefenceRoutes.ReadRequestWindowAsync(conn, week, day);
            c.Requests7d = window.Requests7d;
            c.Requests24h = window.Requests24h;
            c.Denied24h = window.Denied24h;
            foreach (var hour in window.Hourly) c.Hours[hour.H] = (hour.Requests, hour.Denied);
            CountRoutes(conn, c, day);
            using (var reader = Read(conn, AllOriginsSql, ("$t", day)))
                while (reader.Read()) Add(c.Origins, Key(reader, 0), reader.GetInt64(1));
            using (var reader = Read(conn, OmniDefenceRoutes.OverviewAuthSql, ("$day", day)))
            {
                reader.Read();
                c.AuthEvents = reader.GetInt64(0);
                c.Unauth24h = reader.GetInt64(1);
            }
            FullCounts++;
            return c;
        }

        private void CountRoutes(SqliteConnection conn, Counts c, long day)
        {
            c.Routes = new(StringComparer.Ordinal);
            c.RouteChars = 0;
            using var reader = Read(conn, AllRoutesSql, ("$t", day));
            while (c.Routes != null && reader.Read()) AddRoute(c, Key(reader, 0), reader.GetInt64(1));
        }

        /// <summary>What the carried counts got wrong, or null. Both were read from the same view of the log.</summary>
        private static string? Difference(Counts carried, Counts full)
        {
            var wrong = new List<string>();
            void Check(string name, long had, long has) { if (had != has) wrong.Add($"{name} {had}, counted {has}"); }
            Check("requests in 7 days", carried.Requests7d, full.Requests7d);
            Check("requests in 24 hours", carried.Requests24h, full.Requests24h);
            Check("denied in 24 hours", carried.Denied24h, full.Denied24h);
            Check("auth events", carried.AuthEvents, full.AuthEvents);
            Check("unauthorised in 24 hours", carried.Unauth24h, full.Unauth24h);
            if (!carried.Hours.SequenceEqual(full.Hours)) wrong.Add("the hourly counts");
            if (!Same(carried.Origins, full.Origins)) wrong.Add("the origins");
            if (carried.Routes != null && full.Routes != null && !Same(carried.Routes, full.Routes)) wrong.Add("the routes");
            return wrong.Count == 0 ? null : string.Join("; ", wrong);
        }

        private static bool Same(Dictionary<string, long> a, Dictionary<string, long> b)
            => a.Count == b.Count && a.All(pair => b.TryGetValue(pair.Key, out long hits) && hits == pair.Value);

        private void Report(string difference)
        {
            Differences++;
            LastDifference = difference;
            try
            {
                Omnipotent.Logging.OmniLogging.LogErrorStatic("OmniDefence",
                    new InvalidOperationException("Overview running counts: " + difference + "."),
                    "The overview's running counts did not match the request log and were replaced by a full count.");
            }
            catch { }
        }

        // -------- Showing --------

        private static View Show(SqliteConnection conn, Counts c)
        {
            var hourly = new List<OmniDefenceRoutes.HourOfRequests>(c.Hours.Count);
            foreach (var (hour, n) in c.Hours) hourly.Add(new OmniDefenceRoutes.HourOfRequests(hour, n.Requests, n.Denied));
            // The orders of OverviewTopRoutesSql and OverviewOriginsSql.
            var topRoutes = c.Routes == null
                ? TopRoutesFromTheLog(conn, c.Day)
                : c.Routes.OrderByDescending(r => r.Value).ThenBy(r => r.Key, SqlOrder).Take(10).Select(r => Row("route", r)).ToList();
            var origins = c.Origins.OrderByDescending(o => o.Value).ThenByDescending(o => o.Key, SqlOrder).Select(o => Row("origin", o)).ToList();
            var auth = new List<Dictionary<string, object?>> { new() { ["totalAuthEvents"] = c.AuthEvents, ["unauth24h"] = c.Unauth24h } };
            return new View(new OmniDefenceRoutes.RequestWindow(c.Requests7d, c.Requests24h, c.Denied24h, hourly), auth, topRoutes, origins);
        }

        private static Dictionary<string, object?> Row(string name, KeyValuePair<string, long> entry)
            => new() { [name] = Text(entry.Key), ["hits"] = entry.Value };

        private static List<Dictionary<string, object?>> TopRoutesFromTheLog(SqliteConnection conn, long day)
        {
            var rows = new List<Dictionary<string, object?>>(10);
            using var reader = Read(conn, OmniDefenceRoutes.OverviewTopRoutesSql, ("$t", day));
            while (reader.Read())
                rows.Add(new() { ["route"] = reader.IsDBNull(0) ? null : reader.GetString(0), ["hits"] = reader.GetInt64(1) });
            return rows;
        }

        // -------- Text as SQLite groups and sorts it --------
        // SQLite compares text by its UTF-8 bytes. A key holds one character per byte, so ordinal
        // equality and order here are SQLite's. No byte is U+FFFF, which stands for NULL.

        private const string NullKey = "\uFFFF";

        private static readonly Comparer<string> SqlOrder = Comparer<string>.Create((a, b) =>
            a == b ? 0 : a == NullKey ? -1 : b == NullKey ? 1 : string.CompareOrdinal(a, b));

        private static string Key(SqliteDataReader reader, int column)
            => reader.IsDBNull(column) ? NullKey : Encoding.Latin1.GetString(reader.GetFieldValue<byte[]>(column));

        private static string? Text(string key) => key == NullKey ? null : Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(key));

        private static bool IsTrue(SqliteDataReader reader, int column) => !reader.IsDBNull(column) && reader.GetInt64(column) != 0;

        private static SqliteDataReader Read(SqliteConnection conn, string sql, params (string Name, long Value)[] parameters)
        {
            // Closing the connection disposes its commands.
            var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
            return cmd.ExecuteReader();
        }

        private static long Scalar(SqliteConnection conn, string sql, params (string Name, long Value)[] parameters)
        {
            using var reader = Read(conn, sql, parameters);
            return reader.Read() ? reader.GetInt64(0) : 0;
        }
    }
}
