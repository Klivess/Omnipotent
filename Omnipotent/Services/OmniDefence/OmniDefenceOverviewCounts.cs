using Microsoft.Data.Sqlite;
using System.Text;

namespace Omnipotent.Services.OmniDefence
{
    /// <summary>
    /// The overview's windowed counts, carried from one build to the next. Each build used to walk the
    /// last seven days of the request log, the last 24 hours of it twice more, and all of auth_events,
    /// every 15 seconds. A build now reads the rows added since the one before it, and the rows that
    /// have aged out of a window since then.
    ///
    /// Source of truth: the tables <c>requests</c> and <c>auth_events</c>. Nothing here is saved, and
    /// nothing but the overview page reads it: gate, scoring and blocking never do.
    ///
    /// Who changes those tables, and how it gets here:
    /// - Inserts (InsertRequestsAsync, InsertRequestAsync, InsertAuthEventAsync). Ids only grow and one
    ///   writer commits at a time, so "id above the last one counted" finds every new row, whatever
    ///   its utc_ts; the row is then counted in the windows its utc_ts falls in.
    /// - The retention pass (DeleteOldRequestsAsync), the only delete. It may take a row before it was
    ///   subtracted here, so it moves <see cref="OmniDefenceStore.RequestLogDeletes"/> and the next
    ///   build counts in full.
    /// - Updates: the query scrub, the body scrub and the body strip touch no counted column (utc_ts,
    ///   route, status_code, deny_reason, request_origin, profile_id, client_page). The settings scrub
    ///   clears client_page, but only while the store opens, before anything is counted.
    /// - Anything outside this process: a highest id lower than the one counted is seen at once, any
    ///   other change by the full count every <see cref="RecountEvery"/>, which is compared with the
    ///   running counts, logged when they differ, and takes their place.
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
            public long Deletes, ThroughId, AuthThroughId, Week, Day, CountedAtMs;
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

        /// <summary>How long the counts are carried before the log is counted in full and compared.</summary>
        internal TimeSpan RecountEvery { get; set; } = TimeSpan.FromHours(3);
        internal int RouteLimit { get; set; } = MaxRoutes;

        /// <summary>Builds that counted the log in full.</summary>
        public long FullCounts { get; private set; }
        /// <summary>Times the running counts were found wrong, and what was wrong the last time.</summary>
        public long Differences { get; private set; }
        public string? LastDifference { get; private set; }
        /// <summary>Request rows the last build read to carry the counts forward; 0 if it counted in full.</summary>
        public long LastRowsRead { get; private set; }

        /// <summary>Drops the counts; the next read counts in full.</summary>
        public void Forget() => Volatile.Write(ref counts, null);

        public async Task<View> ReadAsync(long week, long day)
        {
            await gate.WaitAsync();
            try { return await store.WithReadAsync(conn => ReadAsync(conn, week, day)); }
            finally { gate.Release(); }
        }

        private async Task<View> ReadAsync(SqliteConnection conn, long week, long day)
        {
            // Taken out while they change: a read that fails half-way leaves none, and the next counts in full.
            Counts? held = Interlocked.Exchange(ref counts, null);
            LastRowsRead = 0;

            // Every read below sees the log as it was at the first one. The delete counter is read on
            // both sides of that moment: equal and even means no delete pass was under way at it.
            long deletes = store.RequestLogDeletes;
            using var transaction = conn.BeginTransaction(deferred: true);
            long maxId = Scalar(conn, "SELECT COALESCE(MAX(id), 0) FROM requests");
            long maxAuthId = Scalar(conn, "SELECT COALESCE(MAX(id), 0) FROM auth_events");
            bool settled = deletes % 2 == 0 && store.RequestLogDeletes == deletes;

            // A clock set back would bring rows back into the windows: count again.
            bool carried = held != null && settled && held.Deletes == deletes
                && maxId >= held.ThroughId && maxAuthId >= held.AuthThroughId && day >= held.Day && week >= held.Week;
            if (carried && !Advance(conn, held!, maxId, maxAuthId, week, day))
            {
                Report("a count fell below zero");
                carried = false;
            }
            if (!carried || Environment.TickCount64 - held!.CountedAtMs >= RecountEvery.TotalMilliseconds)
            {
                Counts fresh = await CountAsync(conn, maxId, maxAuthId, week, day);
                fresh.Deletes = deletes;
                if (carried && Difference(held!, fresh) is string difference) Report(difference);
                held = fresh;
            }

            View view = Show(conn, held!);
            if (settled) Volatile.Write(ref counts, held);
            return view;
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
            var c = new Counts { ThroughId = maxId, AuthThroughId = maxAuthId, Week = week, Day = day, CountedAtMs = Environment.TickCount64 };
            var window = await OmniDefenceRoutes.ReadRequestWindowAsync(conn, week, day);
            c.Requests7d = window.Requests7d;
            c.Requests24h = window.Requests24h;
            c.Denied24h = window.Denied24h;
            foreach (var hour in window.Hourly) c.Hours[hour.H] = (hour.Requests, hour.Denied);
            using (var reader = Read(conn, AllRoutesSql, ("$t", day)))
                while (c.Routes != null && reader.Read()) AddRoute(c, Key(reader, 0), reader.GetInt64(1));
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
