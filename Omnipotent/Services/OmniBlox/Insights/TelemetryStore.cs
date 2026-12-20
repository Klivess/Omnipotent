using System.Globalization;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.OmniBlox.Insights
{
    public sealed class TelemetrySummary
    {
        public DateTime SinceUtc { get; set; }
        public long Events { get; set; }
        public long Sessions { get; set; }
        public double AvgSessionSeconds { get; set; }
        public double MedianSessionSeconds { get; set; }
        public double DeathsPerSession { get; set; }
        public long Purchases { get; set; }
        public long PurchaseRobux { get; set; }
        public Dictionary<string, long> PurchasesByKey { get; set; } = new();
        public Dictionary<int, long> FeedbackByRating { get; set; } = new();
        public Dictionary<string, long> FeedbackByReason { get; set; } = new();
        public List<(string Message, long Count)> TopErrors { get; set; } = new();
        /// <summary>Funnel name → step → sessions that reached it (Obby stages, Quests, Zones, FirstMinutes…).</summary>
        public Dictionary<string, SortedDictionary<int, long>> Funnels { get; set; } = new();
        /// <summary>Funnel name → step → the step's name, as the game reported it.</summary>
        public Dictionary<string, Dictionary<int, string>> FunnelStepNames { get; set; } = new();
        /// <summary>One funnel's steps for views that show a single funnel: the obby's, else the one most sessions entered.</summary>
        public SortedDictionary<int, long> Funnel { get; set; } = new();
        public string? FunnelName { get; set; }
        public Dictionary<string, long> EventCounts { get; set; } = new();
        public long PeakPlayersPerServer { get; set; }
        public Dictionary<string, long> SessionsByDay { get; set; } = new();
        public DateTime? LastEventUtc { get; set; }
    }

    /// <summary>
    /// Receives the anonymous gameplay feed each game's Analytics module posts (sessions, funnels, economy,
    /// purchases, deaths, errors, feedback) and answers "how is this game doing" for maintenance and
    /// post-mortems. Per-game rate limits keep a misbehaving server from flooding it; data older than
    /// 90 days is pruned.
    /// </summary>
    public sealed class TelemetryStore : IDisposable
    {
        public const int MaxEventsPerBatch = 600;
        public const int MaxEventsPerMinute = 3000;
        private static readonly TimeSpan Retention = TimeSpan.FromDays(90);

        private readonly string path;
        private readonly object sync = new();
        private readonly Dictionary<string, Queue<(DateTime At, int Count)>> rate = new(StringComparer.Ordinal);
        private SqliteConnection? db;

        public TelemetryStore(string path) => this.path = Path.GetFullPath(path);

        public void Open()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var conn = new SqliteConnection($"Data Source={path};Cache=Shared");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;
CREATE TABLE IF NOT EXISTS events (
  id INTEGER PRIMARY KEY,
  game_id TEXT NOT NULL,
  utc INTEGER NOT NULL,
  name TEXT NOT NULL,
  session TEXT,
  server TEXT,
  fields TEXT
);
CREATE INDEX IF NOT EXISTS ix_events_game_time ON events(game_id, utc);
CREATE INDEX IF NOT EXISTS ix_events_game_name ON events(game_id, name, utc);";
            cmd.ExecuteNonQuery();
            lock (sync) db = conn;
        }

        public void Dispose()
        {
            lock (sync)
            {
                db?.Dispose();
                db = null;
            }
        }

        private SqliteConnection Db => db ?? throw new InvalidOperationException("Telemetry store is not open.");

        /// <summary>Stores one batch. Returns how many events were kept (0 when rate-limited or malformed); keptByName, when given, gets the count kept of each event name.</summary>
        public int Ingest(string gameId, JObject payload, DateTime receivedUtc, Dictionary<string, int>? keptByName = null)
        {
            if (payload["events"] is not JArray events) return 0;
            string server = Clip((string?)payload["server"] ?? "", 64);
            int accepted = 0;
            lock (sync)
            {
                if (!rate.TryGetValue(gameId, out var window)) rate[gameId] = window = new Queue<(DateTime, int)>();
                while (window.Count > 0 && receivedUtc - window.Peek().At > TimeSpan.FromMinutes(1)) window.Dequeue();
                int recent = window.Sum(w => w.Count);
                int room = Math.Min(MaxEventsPerBatch, MaxEventsPerMinute - recent);
                if (room <= 0) return 0;

                using var tx = Db.BeginTransaction();
                foreach (var e in events.OfType<JObject>().Take(room))
                {
                    string name = (string?)e["n"] ?? "";
                    if (name.Length == 0 || name.Length > 40 || !name.All(c => char.IsLetterOrDigit(c) || c == '_')) continue;
                    long t = (long?)e["t"] ?? new DateTimeOffset(receivedUtc).ToUnixTimeSeconds();
                    long now = new DateTimeOffset(receivedUtc).ToUnixTimeSeconds();
                    if (t > now + 300 || t < now - 7 * 86400) t = now; // clocks lie; never trust far-off stamps
                    string? fields = e["f"] is JObject f ? Clip(f.ToString(Formatting.None), 2000) : null;
                    using var cmd = Db.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO events (game_id, utc, name, session, server, fields) VALUES ($g, $t, $n, $s, $srv, $f)";
                    cmd.Parameters.AddWithValue("$g", gameId);
                    cmd.Parameters.AddWithValue("$t", t);
                    cmd.Parameters.AddWithValue("$n", name);
                    cmd.Parameters.AddWithValue("$s", (object?)Clip((string?)e["s"] ?? "", 64) ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$srv", server);
                    cmd.Parameters.AddWithValue("$f", (object?)fields ?? DBNull.Value);
                    cmd.ExecuteNonQuery();
                    accepted++;
                    if (keptByName != null) keptByName[name] = keptByName.GetValueOrDefault(name) + 1;
                }
                tx.Commit();
                window.Enqueue((receivedUtc, accepted));
            }
            return accepted;
        }

        public TelemetrySummary Summarize(string gameId, DateTime sinceUtc)
        {
            var summary = new TelemetrySummary { SinceUtc = sinceUtc };
            long since = new DateTimeOffset(DateTime.SpecifyKind(sinceUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
            lock (sync) _ = Db;
            // Aggregated in SQL on a read connection of its own (WAL lets it read while the writer commits), so a
            // long window never holds the lock every game server's telemetry POST needs.
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 30 }.ToString());
            conn.Open();
            void Query(string sql, Action<SqliteDataReader> row)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$g", gameId);
                cmd.Parameters.AddWithValue("$since", since);
                using var r = cmd.ExecuteReader();
                while (r.Read()) row(r);
            }
            // Stored fields are clipped at 2,000 characters, so a row's JSON can be malformed: read it only when valid.
            static string Field(string name) => $"(CASE WHEN json_valid(fields) THEN json_extract(fields, '$.{name}') END)";
            const string Where = "game_id = $g AND utc >= $since";

            long lastUtc = 0;
            Query($"SELECT name, COUNT(*), MAX(utc) FROM events WHERE {Where} GROUP BY name", r =>
            {
                long count = r.GetInt64(1);
                summary.Events += count;
                summary.EventCounts[r.GetString(0)] = count;
                lastUtc = Math.Max(lastUtc, r.GetInt64(2));
            });
            if (summary.Events == 0) return summary;
            summary.LastEventUtc = DateTimeOffset.FromUnixTimeSeconds(lastUtc).UtcDateTime;
            summary.Sessions = summary.EventCounts.GetValueOrDefault("session_start");
            summary.Purchases = summary.EventCounts.GetValueOrDefault("purchase");

            Query($"SELECT strftime('%Y-%m-%d', utc, 'unixepoch'), COUNT(*) FROM events WHERE {Where} AND name = 'session_start' GROUP BY 1", r =>
                summary.SessionsByDay[r.GetString(0)] = r.GetInt64(1));

            var sessionLengths = new List<double>();
            Query($"SELECT CAST({Field("seconds")} AS REAL) AS v FROM events WHERE {Where} AND name = 'session_end' AND typeof({Field("seconds")}) IN ('integer', 'real') ORDER BY v", r =>
            {
                double seconds = r.GetDouble(0);
                if (seconds >= 0 && seconds < 86400) sessionLengths.Add(seconds);
            });
            if (sessionLengths.Count > 0)
            {
                summary.AvgSessionSeconds = Math.Round(sessionLengths.Average(), 1);
                summary.MedianSessionSeconds = sessionLengths[sessionLengths.Count / 2];
            }
            summary.DeathsPerSession = summary.Sessions > 0 ? Math.Round(summary.EventCounts.GetValueOrDefault("death") / (double)summary.Sessions, 2) : 0;

            Query($"SELECT COALESCE({Field("key")}, '?'), COUNT(*), COALESCE(SUM(CAST({Field("robux")} AS INTEGER)), 0) FROM events WHERE {Where} AND name = 'purchase' GROUP BY 1", r =>
            {
                summary.PurchasesByKey[r.GetValue(0)?.ToString() ?? "?"] = r.GetInt64(1);
                summary.PurchaseRobux += r.GetInt64(2);
            });

            Query($"SELECT CAST({Field("rating")} AS INTEGER), COUNT(*) FROM events WHERE {Where} AND name = 'feedback' GROUP BY 1", r =>
            {
                if (!r.IsDBNull(0) && r.GetInt64(0) is >= 1 and <= 3 and var rating) summary.FeedbackByRating[(int)rating] = r.GetInt64(1);
            });
            Query($"SELECT {Field("reason")}, COUNT(*) FROM events WHERE {Where} AND name = 'feedback' AND COALESCE({Field("reason")}, '') <> '' GROUP BY 1", r =>
                summary.FeedbackByReason[r.GetValue(0)?.ToString() ?? ""] = r.GetInt64(1));

            var errorCounts = new Dictionary<string, long>();
            Query($"SELECT COALESCE({Field("message")}, '?'), SUM(CASE WHEN CAST({Field("count")} AS INTEGER) > 1 THEN 25 ELSE 1 END) FROM events WHERE {Where} AND name = 'error' GROUP BY 1", r =>
            {
                string message = r.GetValue(0)?.ToString() ?? "?";
                errorCounts[message] = errorCounts.GetValueOrDefault(message) + r.GetInt64(1);
            });
            summary.TopErrors = errorCounts.OrderByDescending(kv => kv.Value).Take(10).Select(kv => (kv.Key, kv.Value)).ToList();

            // Each funnel (Obby, Quests, Zones, Rebirths, FirstMinutes, Tools…) has its own steps.
            Query($"SELECT COALESCE({Field("funnel")}, ''), CAST({Field("step")} AS INTEGER), COUNT(DISTINCT session), MAX({Field("name")}) FROM events WHERE {Where} AND name = 'funnel' AND session IS NOT NULL AND CAST({Field("step")} AS INTEGER) > 0 GROUP BY 1, 2", r =>
            {
                string funnel = r.GetValue(0)?.ToString() ?? "";
                if (!summary.Funnels.TryGetValue(funnel, out var steps)) summary.Funnels[funnel] = steps = new SortedDictionary<int, long>();
                int step = (int)Math.Min(int.MaxValue, r.GetInt64(1));
                steps[step] = r.GetInt64(2);
                if (!r.IsDBNull(3) && r.GetValue(3)?.ToString() is { Length: > 0 } stepName)
                {
                    if (!summary.FunnelStepNames.TryGetValue(funnel, out var names)) summary.FunnelStepNames[funnel] = names = new Dictionary<int, string>();
                    names[step] = Clip(stepName, 60);
                }
            });
            // The single funnel older views show: the obby's when there is one, otherwise the one most sessions entered.
            var main = summary.Funnels.TryGetValue("Obby", out var obby) ? new KeyValuePair<string, SortedDictionary<int, long>>("Obby", obby)
                : summary.Funnels.OrderByDescending(kv => kv.Value.Values.DefaultIfEmpty(0).Max()).ThenBy(kv => kv.Key, StringComparer.Ordinal).FirstOrDefault();
            if (main.Value != null)
            {
                summary.FunnelName = main.Key;
                summary.Funnel = main.Value;
            }

            Query($"SELECT MAX(CAST({Field("players")} AS INTEGER)) FROM events WHERE {Where} AND name = 'heartbeat'", r =>
            {
                if (!r.IsDBNull(0)) summary.PeakPlayersPerServer = Math.Max(0, r.GetInt64(0));
            });
            return summary;
        }

        /// <summary>Plain-text digest for an agent.</summary>
        public static string Describe(TelemetrySummary s)
        {
            var lines = new List<string>
            {
                $"Since {s.SinceUtc:yyyy-MM-dd HH:mm} UTC: {s.Events} events, {s.Sessions} sessions, average session {s.AvgSessionSeconds / 60:0.#} min (median {s.MedianSessionSeconds / 60:0.#}), {s.DeathsPerSession:0.##} deaths/session, peak {s.PeakPlayersPerServer} players in a server.",
                $"Purchases: {s.Purchases} ({s.PurchaseRobux} Robux)" + (s.PurchasesByKey.Count > 0 ? " — " + string.Join(", ", s.PurchasesByKey.Select(kv => $"{kv.Key}×{kv.Value}")) : ""),
            };
            if (s.FeedbackByRating.Count > 0)
                lines.Add("Feedback: " + string.Join(", ", s.FeedbackByRating.OrderBy(kv => kv.Key).Select(kv => $"{(kv.Key == 1 ? "bad" : kv.Key == 2 ? "okay" : "great")} {kv.Value}"))
                          + (s.FeedbackByReason.Count > 0 ? "; reasons: " + string.Join(", ", s.FeedbackByReason.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} {kv.Value}")) : ""));
            foreach (var (funnel, steps) in s.Funnels.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                if (steps.Count == 0) continue;
                long first = steps.First().Value;
                var names = s.FunnelStepNames.GetValueOrDefault(funnel);
                lines.Add($"Funnel{(funnel.Length > 0 ? " " + funnel : "")} (step: sessions reaching it): " + string.Join(", ", steps.Select(kv =>
                    $"{kv.Key}{(names?.GetValueOrDefault(kv.Key) is { } n ? " " + n : "")}: {kv.Value}" + (first > 0 ? $" ({kv.Value * 100.0 / first:0}%)" : ""))));
            }
            if (s.TopErrors.Count > 0) lines.Add("Top errors: " + string.Join(" | ", s.TopErrors.Select(e => $"{e.Count}× {e.Message}")));
            return string.Join("\n", lines);
        }

        public int Prune(DateTime nowUtc)
        {
            long cutoff = new DateTimeOffset(nowUtc - Retention).ToUnixTimeSeconds();
            lock (sync)
            {
                using var cmd = Db.CreateCommand();
                cmd.CommandText = "DELETE FROM events WHERE utc < $c";
                cmd.Parameters.AddWithValue("$c", cutoff);
                return cmd.ExecuteNonQuery();
            }
        }

        private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];
    }
}
