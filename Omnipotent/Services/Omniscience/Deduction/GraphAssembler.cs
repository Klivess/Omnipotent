using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.Omniscience.Deduction
{
    /// <summary>
    /// Deduction stage 2: folds raw extraction window outputs into the knowledge graph —
    /// person_facts (with reconciliation + context trust), entities, typed relationship
    /// edges — and applies category-aware confidence decay. Pure replay over
    /// extraction_results, so the whole graph can be rebuilt without LLM calls.
    /// </summary>
    public class GraphAssembler
    {
        // Facts in these categories never decay: a 6-year-old DOB statement is still
        // perfect evidence. Mutable state (current city, school, job…) decays when
        // not re-evidenced.
        private static readonly HashSet<string> ImmutableCategories = new(StringComparer.OrdinalIgnoreCase)
        { "name", "age", "family", "misc" };
        private const int MutableDecayHorizonDays = 240;
        // Per day elapsed, not per run: extra manual runs must not age facts faster.
        private const double DecayFactorPerDay = 0.93;
        private const double DecayedThreshold = 0.22;
        private const string LastDecayMetaKey = "graph_last_decay_at";
        // Owners whose entities still need a merge scan; absent = never scanned, so every owner.
        private const string MergeScanMetaKey = "graph_merge_scan_owners";
        private const int MaxMergeSuggestionsPerRun = 100;

        // extraction_results.graph_applied: 0 = pending, 1 = applied, 2 = failed (tried again next run).
        private const int WindowPending = 0, WindowApplied = 1, WindowFailed = 2;

        private readonly Omniscience service;
        private readonly OmniscienceDb db;
        private readonly SemaphoreSlim runLock = new(1, 1);

        public GraphAssembler(Omniscience service, OmniscienceDb db)
        {
            this.service = service;
            this.db = db;
        }

        public async Task<string> RunAsync(CancellationToken ct)
        {
            if (!await runLock.WaitAsync(0, ct)) return "graph assembly already running";
            try
            {
                int windows = 0, failed = 0, facts = 0, entities = 0, rels = 0;
                // Windows that failed last time get one more try per run.
                await SetWindowStateAsync(null, WindowPending, ct);
                while (!ct.IsCancellationRequested)
                {
                    var batch = LoadUnappliedWindows(100);
                    if (batch.Count == 0) break;
                    foreach (var w in batch)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (w.Payload == null)
                        {
                            await SetWindowStateAsync(w.WindowId, WindowFailed, ct);
                            failed++;
                            continue;
                        }
                        try
                        {
                            // Applying a window marks it applied in the same transaction.
                            var (f, e, r) = await ApplyWindowAsync(w, ct);
                            facts += f; entities += e; rels += r;
                            windows++;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            // Rolled back as a whole: leave it for the next run rather than lose it.
                            _ = service.ServiceLogError(ex, $"[Omniscience] Graph apply failed for window {w.WindowId}");
                            await SetWindowStateAsync(w.WindowId, WindowFailed, ct);
                            failed++;
                        }
                    }
                }

                int decayed = await ApplyConfidenceDecayAsync(ct);
                int merges = await SuggestEntityMergesAsync(ct);
                string summary = $"{windows} windows applied, {failed} windows failed, {facts} facts, {entities} entities, {rels} relationship signals, {decayed} facts decayed, {merges} merge suggestions";
                await service.ServiceLog($"[Omniscience] Graph assembly: {summary}");
                return summary;
            }
            finally { runLock.Release(); }
        }

        private class PendingWindow
        {
            public string WindowId = "";
            public string ConversationId = "";
            public JObject? Payload; // null = unparseable
        }

        private List<PendingWindow> LoadUnappliedWindows(int limit)
        {
            var list = new List<PendingWindow>();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT window_id, conversation_id, payload_json FROM extraction_results
                WHERE graph_applied=0 AND status='ok' AND payload_json IS NOT NULL
                ORDER BY extracted_at ASC LIMIT $n";
            cmd.Parameters.AddWithValue("$n", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var w = new PendingWindow { WindowId = r.GetString(0), ConversationId = r.GetString(1) };
                try { w.Payload = JObject.Parse(r.GetString(2)); }
                catch { /* unparseable payload: RunAsync marks it failed so it cannot clog every batch */ }
                list.Add(w);
            }
            return list;
        }

        // A field as text, or null when the model gave it another shape (an array, an object).
        private static string? Str(JObject o, string name) =>
            o[name] is JValue { Value: not null } v && v.Type != JTokenType.Bytes
                ? Convert.ToString(v.Value, System.Globalization.CultureInfo.InvariantCulture)
                : null;

        private static bool TryInt(JToken t, out int n)
        {
            n = 0;
            if (t is not JValue { Value: long or int } v) return false;
            long l = Convert.ToInt64(v.Value);
            if (l < int.MinValue || l > int.MaxValue) return false;
            n = (int)l;
            return true;
        }

        private async Task<(int Facts, int Entities, int Rels)> ApplyWindowAsync(PendingWindow w, CancellationToken ct)
        {
            var payload = w.Payload!;
            var participants = payload["participants"] as JObject;
            var extraction = payload["extraction"] as JObject;
            if (participants == null || extraction == null)
            {
                await SetWindowStateAsync(w.WindowId, WindowApplied, ct);
                return (0, 0, 0);
            }

            // letter → person_id (via identity), plus context trust from the conversation kind.
            var letterToPerson = new Dictionary<string, string>();
            string sourceContext = "server";
            using (var conn = db.Open())
            {
                foreach (var p in participants.Properties())
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT person_id FROM platform_identities WHERE identity_id=$i";
                    cmd.Parameters.AddWithValue("$i", p.Value.ToString());
                    if (cmd.ExecuteScalar() is string pid) letterToPerson[p.Name] = pid;
                }
                using var kindCmd = conn.CreateCommand();
                kindCmd.CommandText = "SELECT kind FROM conversations WHERE conversation_id=$c";
                kindCmd.Parameters.AddWithValue("$c", w.ConversationId);
                sourceContext = kindCmd.ExecuteScalar() as string switch
                {
                    "dm" => "dm",
                    "group_dm" => "group_dm",
                    _ => "server",
                };
            }

            // Evidence numbers → message ids.
            var msgMap = new Dictionary<int, (string Id, long At)>();
            if (payload["message_ids"] is JObject mids)
                foreach (var p in mids.Properties())
                    if (int.TryParse(p.Name, out int n) && p.Value is JObject o)
                        msgMap[n] = (Str(o, "id") ?? "", long.TryParse(Str(o, "at"), out long at) ? at : 0);

            (JArray ids, long at) ResolveEvidence(JToken? evidence)
            {
                var arr = new JArray();
                long newest = 0;
                if (evidence is JArray nums)
                    foreach (var t in nums)
                        if (TryInt(t, out int num) && msgMap.TryGetValue(num, out var m))
                        {
                            arr.Add(m.Id);
                            newest = Math.Max(newest, m.At);
                        }
                return (arr, newest == 0 ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : newest);
            }

            int factCount = 0, entityCount = 0, relCount = 0, skipped = 0;
            Exception? firstSkip = null;
            var newOwners = new HashSet<string>();
            // One malformed item is skipped on its own; a database error still fails (and rolls back) the window.
            void Item(Action apply)
            {
                try { apply(); }
                catch (Exception ex) when (ex is not SqliteException)
                {
                    skipped++;
                    firstSkip ??= ex;
                }
            }

            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var tx = conn.BeginTransaction();

                if (extraction["facts"] is JArray factArr)
                {
                    foreach (var f in factArr.OfType<JObject>()) Item(() =>
                    {
                        string? subject = Str(f, "subject");
                        string text = (Str(f, "fact") ?? "").Trim();
                        if (subject == null || text.Length < 5 || !letterToPerson.TryGetValue(subject.Trim(), out var personId)) return;
                        var (evidence, evidenceAt) = ResolveEvidence(f["evidence"]);
                        UpsertFact(conn, tx, personId, Str(f, "category") ?? "misc", text,
                            ConfidenceValue(Str(f, "confidence")), sourceContext, evidence, evidenceAt, "extraction", null);
                        factCount++;
                    });
                }

                if (extraction["temporal_refs"] is JArray temporal)
                {
                    foreach (var t in temporal.OfType<JObject>()) Item(() =>
                    {
                        string? subject = Str(t, "subject");
                        string resolved = (Str(t, "resolved") ?? "").Trim();
                        if (subject == null || resolved.Length < 4 || !letterToPerson.TryGetValue(subject.Trim(), out var personId)) return;
                        var (evidence, evidenceAt) = ResolveEvidence(t["evidence"]);
                        string category = resolved.Contains("birthday", StringComparison.OrdinalIgnoreCase) ||
                                          resolved.Contains("born", StringComparison.OrdinalIgnoreCase) ? "age" : "schedule";
                        UpsertFact(conn, tx, personId, category, resolved, 0.55, sourceContext, evidence, evidenceAt, "temporal",
                            Str(t, "statement"));
                        factCount++;
                    });
                }

                if (extraction["entity_mentions"] is JArray mentions)
                {
                    foreach (var e in mentions.OfType<JObject>()) Item(() =>
                    {
                        string? by = Str(e, "by");
                        string name = (Str(e, "name") ?? "").Trim();
                        if (by == null || name.Length is < 2 or > 60 || !letterToPerson.TryGetValue(by.Trim(), out var ownerId)) return;
                        var (_, evidenceAt) = ResolveEvidence(e["evidence"]);
                        if (UpsertEntity(conn, tx, ownerId, Str(e, "kind") ?? "person", name, Str(e, "descriptor"), evidenceAt))
                            newOwners.Add(ownerId);
                        entityCount++;
                    });
                }

                if (extraction["relationship_signals"] is JArray signals)
                {
                    foreach (var s in signals.OfType<JObject>()) Item(() =>
                    {
                        string? a = Str(s, "a"), b = Str(s, "b");
                        string signal = (Str(s, "signal") ?? "").Trim();
                        if (a == null || b == null || signal.Length == 0) return;
                        if (!letterToPerson.TryGetValue(a.Trim(), out var personA) ||
                            !letterToPerson.TryGetValue(b.Trim(), out var personB) || personA == personB) return;
                        var (evidence, evidenceAt) = ResolveEvidence(s["evidence"]);
                        UpsertRelationshipSignal(conn, tx, personA, personB, signal, evidence, evidenceAt);
                        relCount++;
                    });
                }

                if (newOwners.Count > 0) AddMergeScanOwners(conn, tx, newOwners);
                SetWindowState(conn, tx, w.WindowId, WindowApplied);
                tx.Commit();
            }
            finally { db.WriteLock.Release(); }

            if (skipped > 0)
                _ = service.ServiceLogError(firstSkip!, $"[Omniscience] Graph apply skipped {skipped} malformed item(s) in window {w.WindowId}");
            return (factCount, entityCount, relCount);
        }

        internal static double ConfidenceValue(string? label) => label?.ToLowerInvariant() switch
        {
            "high" => 0.85,
            "medium" => 0.6,
            _ => 0.35,
        };

        // Reconciliation: identical (normalised) fact text bumps evidence + confidence, and
        // revives it if it had decayed; anything else inserts as a new active fact.
        // Cross-fact contradiction detection is the detective pass's job (it has the context to judge).
        internal static void UpsertFact(SqliteConnection conn, SqliteTransaction tx, string personId, string category,
            string text, double confidence, string sourceContext, JArray evidence, long evidenceAt, string extractedBy,
            string? derivedFrom)
        {
            string norm = NormaliseFact(text);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            string? existingId = null;
            double existingConfidence = 0;
            string? existingEvidence = null;
            // Text comparison happens in C# (SQLite has no fuzzy match).
            using (var get = conn.CreateCommand())
            {
                get.Transaction = tx;
                get.CommandText = @"SELECT fact_id, fact_text, confidence, evidence_message_ids_json FROM person_facts
                    WHERE person_id=$p AND category=$c AND status IN ('active','decayed')
                    ORDER BY status='active' DESC";
                get.Parameters.AddWithValue("$p", personId);
                get.Parameters.AddWithValue("$c", category);
                using var r = get.ExecuteReader();
                while (r.Read())
                {
                    if (NormaliseFact(r.GetString(1)) != norm) continue;
                    existingId = r.GetString(0);
                    existingConfidence = r.GetDouble(2);
                    existingEvidence = r.IsDBNull(3) ? null : r.GetString(3);
                    break;
                }
            }

            if (existingId != null)
            {
                // Re-evidenced: bump confidence toward 1, merge evidence ids.
                var merged = new HashSet<string>(evidence.Select(e => e.ToString()));
                if (existingEvidence != null)
                    try { foreach (var e in JArray.Parse(existingEvidence)) merged.Add(e.ToString()); } catch { }
                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = @"UPDATE person_facts SET status='active',
                        confidence=$conf, last_evidence_at=MAX(COALESCE(last_evidence_at,0), $at),
                        evidence_message_ids_json=$ev, updated_at=$now
                    WHERE fact_id=$id";
                upd.Parameters.AddWithValue("$conf", Math.Min(0.98, Math.Max(existingConfidence, confidence) + 0.07));
                upd.Parameters.AddWithValue("$at", evidenceAt);
                upd.Parameters.AddWithValue("$ev", new JArray(merged.Take(40)).ToString(Newtonsoft.Json.Formatting.None));
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$id", existingId);
                upd.ExecuteNonQuery();
                return;
            }

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = @"INSERT INTO person_facts(fact_id, person_id, category, fact_text, confidence, status,
                    source_context, first_evidence_at, last_evidence_at, evidence_message_ids_json, derived_from_json,
                    extracted_by, created_at, updated_at)
                VALUES($id,$p,$c,$t,$conf,'active',$ctx,$at,$at,$ev,$df,$by,$now,$now)";
            ins.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
            ins.Parameters.AddWithValue("$p", personId);
            ins.Parameters.AddWithValue("$c", category);
            ins.Parameters.AddWithValue("$t", text);
            ins.Parameters.AddWithValue("$conf", confidence);
            ins.Parameters.AddWithValue("$ctx", sourceContext);
            ins.Parameters.AddWithValue("$at", evidenceAt);
            ins.Parameters.AddWithValue("$ev", evidence.ToString(Newtonsoft.Json.Formatting.None));
            ins.Parameters.AddWithValue("$df", (object?)derivedFrom ?? DBNull.Value);
            ins.Parameters.AddWithValue("$by", extractedBy);
            ins.Parameters.AddWithValue("$now", now);
            ins.ExecuteNonQuery();
        }

        private static string NormaliseFact(string s) =>
            new string(s.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c == ' ').ToArray()).Trim();

        /// <returns>True when a new entity was created.</returns>
        private static bool UpsertEntity(SqliteConnection conn, SqliteTransaction tx, string ownerPersonId,
            string kind, string name, string? descriptor, long seenAt)
        {
            using (var get = conn.CreateCommand())
            {
                get.Transaction = tx;
                get.CommandText = @"SELECT entity_id, descriptor FROM entities
                    WHERE owner_person_id=$o AND kind=$k AND canonical_name=$n COLLATE NOCASE";
                get.Parameters.AddWithValue("$o", ownerPersonId);
                get.Parameters.AddWithValue("$k", kind);
                get.Parameters.AddWithValue("$n", name);
                using var r = get.ExecuteReader();
                if (r.Read())
                {
                    string id = r.GetString(0);
                    string? existingDesc = r.IsDBNull(1) ? null : r.GetString(1);
                    string? newDesc = existingDesc;
                    if (!string.IsNullOrWhiteSpace(descriptor) &&
                        (existingDesc == null || !existingDesc.Contains(descriptor, StringComparison.OrdinalIgnoreCase)))
                        newDesc = existingDesc == null ? descriptor : Truncate(existingDesc + "; " + descriptor, 400);
                    using var upd = conn.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = @"UPDATE entities SET mention_count=mention_count+1, last_seen=MAX(COALESCE(last_seen,0),$t), descriptor=$d
                        WHERE entity_id=$id";
                    upd.Parameters.AddWithValue("$t", seenAt);
                    upd.Parameters.AddWithValue("$d", (object?)newDesc ?? DBNull.Value);
                    upd.Parameters.AddWithValue("$id", id);
                    upd.ExecuteNonQuery();
                    return false;
                }
            }
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = @"INSERT INTO entities(entity_id, owner_person_id, kind, canonical_name, descriptor, first_seen, last_seen)
                VALUES($id,$o,$k,$n,$d,$t,$t)";
            ins.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
            ins.Parameters.AddWithValue("$o", ownerPersonId);
            ins.Parameters.AddWithValue("$k", kind);
            ins.Parameters.AddWithValue("$n", name);
            ins.Parameters.AddWithValue("$d", (object?)descriptor ?? DBNull.Value);
            ins.Parameters.AddWithValue("$t", seenAt);
            ins.ExecuteNonQuery();
            return true;
        }

        private static void UpsertRelationshipSignal(SqliteConnection conn, SqliteTransaction tx,
            string ownerPersonId, string relatedPersonId, string relType, JArray evidence, long evidenceAt)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using (var get = conn.CreateCommand())
            {
                get.Transaction = tx;
                get.CommandText = @"SELECT rel_id, evidence_count, confidence FROM entity_relationships
                    WHERE owner_person_id=$o AND related_person_id=$r AND rel_type=$t AND status='active'";
                get.Parameters.AddWithValue("$o", ownerPersonId);
                get.Parameters.AddWithValue("$r", relatedPersonId);
                get.Parameters.AddWithValue("$t", relType);
                using var rr = get.ExecuteReader();
                if (rr.Read())
                {
                    long relId = rr.GetInt64(0);
                    int count = rr.GetInt32(1) + 1;
                    using var upd = conn.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = @"UPDATE entity_relationships SET evidence_count=$n,
                            confidence=$conf, valid_to=NULL, updated_at=$now
                        WHERE rel_id=$id";
                    upd.Parameters.AddWithValue("$n", count);
                    upd.Parameters.AddWithValue("$conf", Math.Min(0.95, 0.3 + 0.08 * count));
                    upd.Parameters.AddWithValue("$now", now);
                    upd.Parameters.AddWithValue("$id", relId);
                    upd.ExecuteNonQuery();
                    return;
                }
            }
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = @"INSERT INTO entity_relationships(owner_person_id, related_person_id, rel_type,
                    confidence, evidence_count, valid_from, evidence_json, created_at, updated_at)
                VALUES($o,$r,$t,0.3,1,$from,$ev,$now,$now)";
            ins.Parameters.AddWithValue("$o", ownerPersonId);
            ins.Parameters.AddWithValue("$r", relatedPersonId);
            ins.Parameters.AddWithValue("$t", relType);
            ins.Parameters.AddWithValue("$from", evidenceAt);
            ins.Parameters.AddWithValue("$ev", evidence.ToString(Newtonsoft.Json.Formatting.None));
            ins.Parameters.AddWithValue("$now", now);
            ins.ExecuteNonQuery();
        }

        /// <param name="windowId">null = every window that failed last run.</param>
        private async Task SetWindowStateAsync(string? windowId, int state, CancellationToken ct)
        {
            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                if (windowId == null)
                {
                    cmd.CommandText = "UPDATE extraction_results SET graph_applied=$s WHERE graph_applied=$failed";
                    cmd.Parameters.AddWithValue("$failed", WindowFailed);
                    cmd.Parameters.AddWithValue("$s", state);
                    cmd.ExecuteNonQuery();
                    return;
                }
                cmd.CommandText = "UPDATE extraction_results SET graph_applied=$s WHERE window_id=$id";
                cmd.Parameters.AddWithValue("$s", state);
                cmd.Parameters.AddWithValue("$id", windowId);
                cmd.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }
        }

        private static void SetWindowState(SqliteConnection conn, SqliteTransaction tx, string windowId, int state)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE extraction_results SET graph_applied=$s WHERE window_id=$id";
            cmd.Parameters.AddWithValue("$s", state);
            cmd.Parameters.AddWithValue("$id", windowId);
            cmd.ExecuteNonQuery();
        }

        private static string? ReadMeta(SqliteConnection conn, SqliteTransaction? tx, string key)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT value FROM omniscience_meta WHERE key=$k";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        }

        private static void WriteMeta(SqliteConnection conn, SqliteTransaction? tx, string key, string value)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"INSERT INTO omniscience_meta(key, value) VALUES($k,$v)
                ON CONFLICT(key) DO UPDATE SET value=excluded.value";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }

        // ── Category-aware confidence decay: mutable facts fade unless re-evidenced ──
        // A stale fact loses 7% per day since the later of the last decay and the day it went
        // stale, so the rate is the same however often (or rarely) the assembler runs.
        private async Task<int> ApplyConfidenceDecayAsync(CancellationToken ct)
        {
            const long DayMs = 86_400_000L;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long horizonMs = MutableDecayHorizonDays * DayMs;
            string immutableList = string.Join(",", ImmutableCategories.Select(c => $"'{c}'"));
            int decayed = 0;
            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var tx = conn.BeginTransaction();
                // Before the first timed decay, one day's worth: what a single nightly run used to apply.
                long lastDecay = long.TryParse(ReadMeta(conn, tx, LastDecayMetaKey), out long stored) ? stored : now - DayMs;
                if (lastDecay < now)
                {
                    conn.CreateFunction<double, double>("omni_decay", days => Math.Pow(DecayFactorPerDay, Math.Max(0, days)), isDeterministic: true);
                    using var fade = conn.CreateCommand();
                    fade.Transaction = tx;
                    fade.CommandText = $@"UPDATE person_facts
                        SET confidence = confidence * omni_decay(($now - MAX($last, COALESCE(last_evidence_at, 0) + $span)) / {DayMs}.0)
                        WHERE status='active' AND category NOT IN ({immutableList})
                          AND COALESCE(last_evidence_at, 0) < $h";
                    fade.Parameters.AddWithValue("$now", now);
                    fade.Parameters.AddWithValue("$last", lastDecay);
                    fade.Parameters.AddWithValue("$span", horizonMs);
                    fade.Parameters.AddWithValue("$h", now - horizonMs);
                    fade.ExecuteNonQuery();
                    WriteMeta(conn, tx, LastDecayMetaKey, now.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                using (var expire = conn.CreateCommand())
                {
                    expire.Transaction = tx;
                    expire.CommandText = $@"UPDATE person_facts SET status='decayed'
                        WHERE status='active' AND category NOT IN ({immutableList}) AND confidence < {DecayedThreshold}";
                    decayed = expire.ExecuteNonQuery();
                }
                tx.Commit();
            }
            finally { db.WriteLock.Release(); }
            return decayed;
        }

        // ── Entity coreference candidates: same kind + same/contained names → review queue ──
        // Only owners that gained an entity need a new pair scan (names never change once stored);
        // owners whose suggestions did not fit in this run's cap are kept for the next run.
        private static HashSet<string>? ReadMergeScanOwners(SqliteConnection conn, SqliteTransaction? tx)
        {
            string? stored = ReadMeta(conn, tx, MergeScanMetaKey);
            if (stored == null) return null;
            var owners = new HashSet<string>();
            try { foreach (var o in JArray.Parse(stored)) owners.Add(o.ToString()); }
            catch { return null; }
            return owners;
        }

        // Recorded in the window's own transaction, so a run that stops before its merge scan loses nothing.
        private static void AddMergeScanOwners(SqliteConnection conn, SqliteTransaction tx, HashSet<string> newOwners)
        {
            var owners = ReadMergeScanOwners(conn, tx);
            if (owners == null) return; // a full scan is still due and covers them
            int before = owners.Count;
            owners.UnionWith(newOwners);
            if (owners.Count != before)
                WriteMeta(conn, tx, MergeScanMetaKey, new JArray(owners).ToString(Newtonsoft.Json.Formatting.None));
        }

        private async Task<int> SuggestEntityMergesAsync(CancellationToken ct)
        {
            HashSet<string>? owners;
            using (var conn = db.Open())
                owners = ReadMergeScanOwners(conn, null); // null: never scanned under this scheme, so every owner once

            var suggestions = new List<(string Owner, string A, string B, double Score, string Reason)>();
            using (var conn = db.Open())
            {
                foreach (string? owner in owners == null ? new string?[] { null } : owners.Select(o => (string?)o))
                {
                    ct.ThrowIfCancellationRequested();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"SELECT e1.owner_person_id, e1.entity_id, e2.entity_id, e1.canonical_name, e2.canonical_name
                        FROM entities e1
                        JOIN entities e2 ON e1.owner_person_id = e2.owner_person_id
                            AND e1.kind = e2.kind AND e1.entity_id < e2.entity_id
                        WHERE NOT EXISTS (SELECT 1 FROM entity_merge_suggestions s
                                          WHERE s.entity_id_a=e1.entity_id AND s.entity_id_b=e2.entity_id)"
                        + (owner != null ? " AND e1.owner_person_id=$o" : "");
                    if (owner != null) cmd.Parameters.AddWithValue("$o", owner);
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        string nameA = r.GetString(3), nameB = r.GetString(4);
                        string la = nameA.ToLowerInvariant(), lb = nameB.ToLowerInvariant();
                        if (la == lb) continue; // exact matches already merged by upsert
                        double score = 0;
                        string reason = "";
                        if (la.Contains(lb) || lb.Contains(la)) { score = 0.8; reason = $"'{nameA}' contains/extends '{nameB}'"; }
                        else if (la.Split(' ')[0] == lb.Split(' ')[0] && la.Split(' ')[0].Length >= 4)
                        { score = 0.6; reason = $"'{nameA}' and '{nameB}' share first token"; }
                        if (score > 0)
                            suggestions.Add((r.GetString(0), r.GetString(1), r.GetString(2), score, reason));
                    }
                }
            }

            var toWrite = suggestions.Take(MaxMergeSuggestionsPerRun).ToList();
            var stillPending = suggestions.Skip(MaxMergeSuggestionsPerRun).Select(s => s.Owner).ToHashSet();

            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var tx = conn.BeginTransaction();
                foreach (var s in toWrite)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = @"INSERT INTO entity_merge_suggestions(suggestion_id, owner_person_id, entity_id_a, entity_id_b, score, reason, created_at)
                        VALUES($id,$o,$a,$b,$s,$r,$t)";
                    cmd.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                    cmd.Parameters.AddWithValue("$o", s.Owner);
                    cmd.Parameters.AddWithValue("$a", s.A);
                    cmd.Parameters.AddWithValue("$b", s.B);
                    cmd.Parameters.AddWithValue("$s", s.Score);
                    cmd.Parameters.AddWithValue("$r", s.Reason);
                    cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    cmd.ExecuteNonQuery();
                }
                WriteMeta(conn, tx, MergeScanMetaKey, new JArray(stillPending).ToString(Newtonsoft.Json.Formatting.None));
                tx.Commit();
            }
            finally { db.WriteLock.Release(); }
            return toWrite.Count;
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
    }
}
