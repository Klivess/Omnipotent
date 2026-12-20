using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.KliveRAG.Connectors
{
    /// <summary>
    /// Indexes Omniscience's <em>distilled</em> knowledge — person facts (grouped per person+category),
    /// Q&amp;A pairs, hypotheses and the latest personality profiles — so agents can draw on what
    /// Omniscience has concluded about people. Raw messages are deliberately NOT copied here; the
    /// query-time federation leg (<see cref="OmniscienceFederation"/>) reaches those through
    /// Omniscience's own message-embedding index instead of re-embedding millions of rows.
    /// Read-only against omniscience.db; per-table watermarks keep passes incremental.
    /// </summary>
    public sealed class OmniscienceConnector : RagConnector
    {
        public override string Name => RagSource.Omniscience;

        private readonly Func<Task<Omniscience.Omniscience?>> resolveOmniscience;

        public OmniscienceConnector(RagIndexWriter writer, Action<string> log, Func<Task<Omniscience.Omniscience?>> resolveOmniscience)
            : base(writer, log)
        {
            this.resolveOmniscience = resolveOmniscience;
        }

        public override async Task RunIncrementalAsync(CancellationToken ct)
        {
            var omni = await resolveOmniscience();
            if (omni?.Db == null) return;

            try
            {
                using var conn = omni.Db.Open();
                await IndexFactsAsync(conn, ct);
                await IndexQaAsync(conn, ct);
                await IndexHypothesesAsync(conn, ct);
                await IndexProfilesAsync(conn, ct);
            }
            catch (Exception ex) { Log($"[KliveRAG] omniscience connector failed: {ex.Message}"); }
        }

        /// <summary>How often every fact group is rebuilt and the groups with no active fact left are removed. A fact that
        /// decays does not move <c>updated_at</c>, so the incremental pass below cannot see it.</summary>
        private static readonly TimeSpan FactReconcileInterval = TimeSpan.FromHours(24);

        private async Task IndexFactsAsync(SqliteConnection conn, CancellationToken ct)
        {
            const string cursor = "omniscience:facts";
            long watermark = long.TryParse(GetCursor(cursor), out var w) ? w : 0;

            // Which person+category groups have a fact that changed since we last looked? Every status counts: a fact
            // superseded or contradicted is a change to the group's document (it leaves it).
            var groups = new List<(string PersonId, string Category)>();
            long maxSeen = watermark;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT person_id, category, MAX(updated_at) mx FROM person_facts
                                    GROUP BY person_id, category HAVING mx > $wm";
                cmd.Parameters.AddWithValue("$wm", watermark);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    groups.Add((r.GetString(0), r.GetString(1)));
                    maxSeen = Math.Max(maxSeen, r.GetInt64(2));
                }
            }

            foreach (var (personId, category) in groups)
            {
                ct.ThrowIfCancellationRequested();
                var facts = new List<string>();
                long created = 0;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = @"SELECT fact_text, updated_at FROM person_facts
                                        WHERE person_id=$p AND category=$c AND status='active' ORDER BY confidence DESC";
                    cmd.Parameters.AddWithValue("$p", personId);
                    cmd.Parameters.AddWithValue("$c", category);
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) { facts.Add(r.GetString(0)); created = Math.Max(created, r.IsDBNull(1) ? 0 : r.GetInt64(1)); }
                }
                if (facts.Count == 0)
                {
                    await Writer.DeleteAsync(FactDocId(personId, category), ct); // nothing active is left to say
                    continue;
                }
                await Writer.UpsertAsync(FactDoc(conn, personId, category, facts, created), ct);
            }

            if (maxSeen > watermark) await SetCursorAsync(cursor, maxSeen.ToString(), ct);
            await ReconcileFactsAsync(conn, ct);
        }

        /// <summary>Once per <see cref="FactReconcileInterval"/>: every group rebuilt from its active facts (unchanged ones are
        /// no-ops), and every fact document whose group has none left removed.</summary>
        private async Task ReconcileFactsAsync(SqliteConnection conn, CancellationToken ct)
        {
            const string cursor = "omniscience:facts-reconciled";
            long last = long.TryParse(GetCursor(cursor), out var l) ? l : 0;
            if (RagTime.Now - last < (long)FactReconcileInterval.TotalMilliseconds) return;

            var present = new HashSet<string>(StringComparer.Ordinal);
            var rows = new List<(string PersonId, string Category, string Fact, long Updated)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT person_id, category, fact_text, updated_at FROM person_facts
                                    WHERE status='active' ORDER BY person_id, category, confidence DESC";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? 0 : r.GetInt64(3)));
            }
            foreach (var group in rows.GroupBy(x => (x.PersonId, x.Category)))
            {
                ct.ThrowIfCancellationRequested();
                present.Add(FactDocId(group.Key.PersonId, group.Key.Category));
                await Writer.UpsertAsync(FactDoc(conn, group.Key.PersonId, group.Key.Category,
                    group.Select(x => x.Fact).ToList(), group.Max(x => x.Updated)), ct);
            }
            int removed = 0;
            foreach (var id in Writer.GetDocIdsForSource(RagSource.Omniscience))
                if (id.StartsWith(FactPrefix, StringComparison.Ordinal) && !present.Contains(id))
                {
                    await Writer.DeleteAsync(id, ct);
                    removed++;
                }
            if (removed > 0) Log($"[KliveRAG] omniscience: removed {removed} fact group(s) with no active fact left.");
            await SetCursorAsync(cursor, RagTime.Now.ToString(), ct);
        }

        private const string FactPrefix = "omnifact:";

        private static string FactDocId(string personId, string category) => $"{FactPrefix}{personId}:{category}";

        private static RagDocument FactDoc(SqliteConnection conn, string personId, string category, List<string> facts, long created)
        {
            string name = PersonName(conn, personId);
            string text = $"{name} — {category}:\n" + string.Join("\n", facts.Select(f => "• " + f));
            return new RagDocument
            {
                DocId = FactDocId(personId, category),
                Source = RagSource.Omniscience,
                Title = $"{name}: {category}",
                Content = text,
                ContentHash = RagChunker.Hash(text),
                CreatedAtUnixMs = created > 0 ? created : RagTime.Now,
                SingleChunk = true,
            };
        }

        /// <summary>
        /// A paging cursor of (timestamp, id): rows are read in that order and the next page starts after the last row
        /// read. A batch stamps all its rows with one time, so a cursor of the time alone skipped the rows of a batch
        /// that fell past a page's end. A cursor saved as the time alone is read as "that time, before any id", so
        /// the rows sharing it are read again (their upserts are no-ops).
        /// </summary>
        private static (long At, string? Id) ParsePageCursor(string? value)
        {
            if (string.IsNullOrEmpty(value)) return (0, null);
            int sep = value.IndexOf(':');
            if (sep < 0) return (long.TryParse(value, out var t) ? t : 0, null);
            return (long.TryParse(value.AsSpan(0, sep), out var at) ? at : 0, value[(sep + 1)..]);
        }

        private async Task IndexQaAsync(SqliteConnection conn, CancellationToken ct)
        {
            const string cursor = "omniscience:qa";
            var (watermark, afterId) = ParsePageCursor(GetCursor(cursor));
            long lastAt = watermark;
            long? lastId = null;

            var rows = new List<(long Id, string Q, string A, string? Cat, long Created)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT qa_id, question, answer, category, COALESCE(occurred_at, extracted_at), extracted_at
                                    FROM qa_pairs WHERE extracted_at > $wm OR (extracted_at = $wm AND qa_id > $id)
                                    ORDER BY extracted_at, qa_id LIMIT 5000";
                cmd.Parameters.AddWithValue("$wm", watermark);
                cmd.Parameters.AddWithValue("$id", long.TryParse(afterId, out var aid) ? aid : long.MinValue);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    rows.Add((r.GetInt64(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                              r.IsDBNull(4) ? RagTime.Now : r.GetInt64(4)));
                    lastAt = r.GetInt64(5);
                    lastId = r.GetInt64(0);
                }
            }

            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                string text = $"Q: {row.Q}\nA: {row.A}";
                var doc = new RagDocument
                {
                    DocId = $"omniqa:{row.Id}",
                    Source = RagSource.Omniscience,
                    Title = string.IsNullOrEmpty(row.Cat) ? "Q&A" : $"Q&A · {row.Cat}",
                    Content = text,
                    ContentHash = RagChunker.Hash(text),
                    CreatedAtUnixMs = row.Created,
                    SingleChunk = true,
                };
                await Writer.UpsertAsync(doc, ct);
            }

            if (lastId is { } id) await SetCursorAsync(cursor, $"{lastAt}:{id}", ct);
        }

        private async Task IndexHypothesesAsync(SqliteConnection conn, CancellationToken ct)
        {
            const string cursor = "omniscience:hypotheses";
            var (watermark, afterId) = ParsePageCursor(GetCursor(cursor));

            var rows = new List<(string Id, string PersonId, string Statement, string? Rationale, string Status, long Created)>();
            using (var cmd = conn.CreateCommand())
            {
                // '' sorts before every id, so a cursor saved as the time alone re-reads the rows sharing it.
                cmd.CommandText = @"SELECT hypothesis_id, person_id, statement, rationale, status, created_at
                                    FROM hypotheses WHERE created_at > $wm OR (created_at = $wm AND hypothesis_id > $id)
                                    ORDER BY created_at, hypothesis_id LIMIT 5000";
                cmd.Parameters.AddWithValue("$wm", watermark);
                cmd.Parameters.AddWithValue("$id", afterId ?? "");
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3),
                              r.GetString(4), r.GetInt64(5)));
            }

            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                string name = PersonName(conn, row.PersonId);
                string text = $"Hypothesis about {name} [{row.Status}]: {row.Statement}"
                    + (string.IsNullOrWhiteSpace(row.Rationale) ? "" : $"\nRationale: {row.Rationale}");
                var doc = new RagDocument
                {
                    DocId = $"omnihyp:{row.Id}",
                    Source = RagSource.Omniscience,
                    Title = $"Hypothesis · {name}",
                    Content = text,
                    ContentHash = RagChunker.Hash(text),
                    CreatedAtUnixMs = row.Created,
                    SingleChunk = true,
                };
                await Writer.UpsertAsync(doc, ct);
            }

            if (rows.Count > 0) await SetCursorAsync(cursor, $"{rows[^1].Created}:{rows[^1].Id}", ct);
        }

        private async Task IndexProfilesAsync(SqliteConnection conn, CancellationToken ct)
        {
            const string cursor = "omniscience:profiles";
            long watermark = long.TryParse(GetCursor(cursor), out var w) ? w : 0;
            long maxSeen = watermark;

            // Latest profile per person that's newer than the watermark.
            var rows = new List<(string PersonId, string Markdown, long Generated)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT p.person_id, p.profile_markdown, p.generated_at
                    FROM personality_profiles p
                    JOIN (SELECT person_id, MAX(generated_at) mx FROM personality_profiles WHERE era IS NULL GROUP BY person_id) latest
                      ON latest.person_id = p.person_id AND latest.mx = p.generated_at
                    WHERE p.generated_at > $wm AND p.profile_markdown IS NOT NULL AND p.era IS NULL";
                cmd.Parameters.AddWithValue("$wm", watermark);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (r.IsDBNull(1)) continue;
                    rows.Add((r.GetString(0), r.GetString(1), r.GetInt64(2)));
                    maxSeen = Math.Max(maxSeen, r.GetInt64(2));
                }
            }

            foreach (var row in rows)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(row.Markdown)) continue;
                string name = PersonName(conn, row.PersonId);
                var doc = new RagDocument
                {
                    DocId = $"omniprofile:{row.PersonId}",
                    Source = RagSource.Omniscience,
                    Title = $"Personality profile · {name}",
                    Content = row.Markdown,
                    ContentHash = RagChunker.Hash(row.Markdown),
                    CreatedAtUnixMs = row.Generated,
                    IsMarkdown = true,
                };
                await Writer.UpsertAsync(doc, ct);
            }

            if (maxSeen > watermark) await SetCursorAsync(cursor, maxSeen.ToString(), ct);
        }

        private static string PersonName(SqliteConnection conn, string personId)
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT display_name FROM persons WHERE person_id=$p";
                cmd.Parameters.AddWithValue("$p", personId);
                return cmd.ExecuteScalar() as string ?? "someone";
            }
            catch { return "someone"; }
        }
    }
}
