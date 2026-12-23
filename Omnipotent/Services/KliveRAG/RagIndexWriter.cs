using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.KliveRAG
{
    /// <summary>
    /// The single write path into the index. Upserts documents with content-hash change
    /// detection: an unchanged document is a no-op; a changed one re-chunks and only the chunks
    /// whose per-chunk hash changed are re-inserted (and thus re-embedded). Deleted chunks cascade
    /// their embeddings + FTS rows via triggers/foreign keys. All writes serialise on the db WriteLock.
    ///
    /// Every document passes through <see cref="mask"/> first (the service gives it KliveAgent's secret
    /// masker): a key pasted into one Steward's chat or one KliveAgent conversation would otherwise be served
    /// to every other agent's prompt, and to its model provider, whenever a search matched it.
    /// </summary>
    public sealed class RagIndexWriter
    {
        private readonly KliveRAGDb db;
        private readonly Func<string, string>? mask;

        /// <summary>Chunks that need an embedding have been committed.</summary>
        public event Action? ChunksAdded;

        public RagIndexWriter(KliveRAGDb db, Func<string, string>? mask = null)
        {
            this.db = db;
            this.mask = mask;
        }

        /// <summary>The document as it may be stored: title, text and chunk boundaries with their secrets replaced.
        /// The same instance when there were none.</summary>
        private RagDocument Masked(RagDocument doc)
        {
            if (mask == null) return doc;
            string content = mask(doc.Content);
            string? title = doc.Title == null ? null : mask(doc.Title);
            List<string>? pre = doc.PreChunks?.Select(mask).ToList();
            bool changed = !string.Equals(content, doc.Content, StringComparison.Ordinal)
                || !string.Equals(title, doc.Title, StringComparison.Ordinal)
                || (pre != null && !pre.SequenceEqual(doc.PreChunks!, StringComparer.Ordinal));
            if (!changed) return doc;
            return new RagDocument
            {
                DocId = doc.DocId,
                Source = doc.Source,
                Title = title,
                Uri = doc.Uri,
                Content = content,
                // Still changes whenever the connector's own hash does (which may cover more than the text).
                ContentHash = RagChunker.Hash(doc.ContentHash + "\n" + content),
                CreatedAtUnixMs = doc.CreatedAtUnixMs,
                IndexedAtUnixMs = doc.IndexedAtUnixMs,
                ExpiresAtUnixMs = doc.ExpiresAtUnixMs,
                MetaJson = doc.MetaJson,
                IsMarkdown = doc.IsMarkdown,
                SingleChunk = doc.SingleChunk,
                PreChunks = pre,
            };
        }

        /// <summary>How many documents <see cref="UpsertManyAsync"/> commits at once.</summary>
        internal const int DocumentsPerCommit = 64;

        /// <summary>Upserts one document. Returns true if anything changed (doc was new or content differed).
        /// Unchanged content still takes the new expiry, so a page fetched again lives as long as its cache row.</summary>
        public async Task<bool> UpsertAsync(RagDocument doc, CancellationToken ct = default) => await UpsertTogetherAsync(new[] { doc }, ct) > 0;

        /// <summary>Upserts documents in order, <see cref="DocumentsPerCommit"/> to a commit, and returns how many changed.
        /// Everything is committed when it returns. When one fails, those before it are kept, as they are one by one.</summary>
        public async Task<int> UpsertManyAsync(IReadOnlyList<RagDocument> docs, CancellationToken ct = default)
        {
            int changed = 0;
            foreach (var together in docs.Chunk(DocumentsPerCommit))
            {
                try { changed += await UpsertTogetherAsync(together, ct); }
                catch (Exception ex) when (together.Length > 1 && ex is not OperationCanceledException)
                {
                    foreach (var doc in together) changed += await UpsertTogetherAsync(new[] { doc }, ct);
                }
            }
            return changed;
        }

        /// <summary>Upserts documents in one commit. Those already stored as they are cost one read each: they are neither
        /// chunked nor written, and do not wait for the write lock.</summary>
        private async Task<int> UpsertTogetherAsync(RagDocument[] docs, CancellationToken ct)
        {
            var work = new List<(RagDocument Doc, List<RagChunk> Chunks)>();
            var planned = new HashSet<string>(StringComparer.Ordinal);
            using (var conn = db.Open())
            {
                foreach (var given in docs)
                {
                    if (string.IsNullOrEmpty(given.DocId) || string.IsNullOrEmpty(given.Content)) continue;
                    ct.ThrowIfCancellationRequested();
                    var doc = Masked(given); // first: the stored hash is that of the masked text
                    // An earlier document of this commit may be about to replace what is stored under the same id.
                    if (!planned.Contains(doc.DocId) && IsStored(conn, doc)) continue;
                    var chunks = RagChunker.Chunk(doc);
                    if (chunks.Count == 0) continue;
                    work.Add((doc, chunks));
                    planned.Add(doc.DocId);
                }
            }
            if (work.Count == 0) return 0;

            bool added = false;
            int changed = await WriteAsync((conn, tx) =>
            {
                int written = 0;
                foreach (var (doc, chunks) in work)
                    if (Write(conn, tx, doc, chunks, ref added)) written++;
                return written;
            }, ct);
            if (added) ChunksAdded?.Invoke();
            return changed;
        }

        /// <summary>Whether the document is stored with this content and this expiry, so there is nothing to write.</summary>
        private static bool IsStored(SqliteConnection conn, RagDocument doc)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM rag_documents WHERE doc_id=$id AND content_hash=$h AND expires_at IS $e";
            cmd.Parameters.AddWithValue("$id", doc.DocId);
            cmd.Parameters.AddWithValue("$h", doc.ContentHash);
            cmd.Parameters.AddWithValue("$e", (object?)doc.ExpiresAtUnixMs ?? DBNull.Value);
            return cmd.ExecuteScalar() != null;
        }

        /// <summary>Writes one document inside the caller's commit. Returns whether its content was new or different.</summary>
        private static bool Write(SqliteConnection conn, SqliteTransaction tx, RagDocument doc, List<RagChunk> chunks, ref bool added)
        {
            // Skip if the document content is byte-identical to what's stored.
            using (var check = conn.CreateCommand())
            {
                check.Transaction = tx;
                check.CommandText = "SELECT content_hash FROM rag_documents WHERE doc_id=$id";
                check.Parameters.AddWithValue("$id", doc.DocId);
                var existing = check.ExecuteScalar() as string;
                if (existing == doc.ContentHash)
                {
                    using var renew = conn.CreateCommand();
                    renew.Transaction = tx;
                    renew.CommandText = "UPDATE rag_documents SET expires_at=$e WHERE doc_id=$id AND expires_at IS NOT $e";
                    renew.Parameters.AddWithValue("$id", doc.DocId);
                    renew.Parameters.AddWithValue("$e", (object?)doc.ExpiresAtUnixMs ?? DBNull.Value);
                    renew.ExecuteNonQuery();
                    return false;
                }
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            using (var up = conn.CreateCommand())
            {
                up.Transaction = tx;
                up.CommandText = @"
INSERT INTO rag_documents(doc_id, source, title, uri, content, content_hash, created_at, indexed_at, expires_at, meta_json)
VALUES($id,$src,$title,$uri,$content,$hash,$created,$indexed,$expires,$meta)
ON CONFLICT(doc_id) DO UPDATE SET
    source=$src, title=$title, uri=$uri, content=$content, content_hash=$hash,
    created_at=$created, indexed_at=$indexed, expires_at=$expires, meta_json=$meta";
                up.Parameters.AddWithValue("$id", doc.DocId);
                up.Parameters.AddWithValue("$src", doc.Source);
                up.Parameters.AddWithValue("$title", (object?)doc.Title ?? DBNull.Value);
                up.Parameters.AddWithValue("$uri", (object?)doc.Uri ?? DBNull.Value);
                up.Parameters.AddWithValue("$content", doc.Content);
                up.Parameters.AddWithValue("$hash", doc.ContentHash);
                up.Parameters.AddWithValue("$created", doc.CreatedAtUnixMs);
                up.Parameters.AddWithValue("$indexed", now);
                up.Parameters.AddWithValue("$expires", (object?)doc.ExpiresAtUnixMs ?? DBNull.Value);
                up.Parameters.AddWithValue("$meta", (object?)doc.MetaJson ?? DBNull.Value);
                up.ExecuteNonQuery();
            }

            // Existing chunk hashes keyed by chunk_id, so we can diff and only touch what changed.
            var existingHashes = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var ex = conn.CreateCommand())
            {
                ex.Transaction = tx;
                ex.CommandText = "SELECT chunk_id, content_hash FROM rag_chunks WHERE doc_id=$id";
                ex.Parameters.AddWithValue("$id", doc.DocId);
                using var r = ex.ExecuteReader();
                while (r.Read()) existingHashes[r.GetString(0)] = r.GetString(1);
            }

            var newHashes = chunks.ToDictionary(c => c.ChunkId, c => c.ContentHash, StringComparer.Ordinal);

            // Delete chunks that no longer exist (and any whose text changed — re-inserted below).
            foreach (var kv in existingHashes)
                if (!newHashes.TryGetValue(kv.Key, out var newHash) || newHash != kv.Value)
                    Exec(conn, tx, "DELETE FROM rag_chunks WHERE chunk_id=$cid", ("$cid", kv.Key));

            // Insert new or changed chunks (embedded_at NULL → picked up by the embed queue).
            foreach (var c in chunks)
            {
                if (existingHashes.TryGetValue(c.ChunkId, out var h) && h == c.ContentHash) continue;
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = @"
INSERT INTO rag_chunks(chunk_id, doc_id, seq, source, created_at, text, content_hash, token_estimate, embedded_at)
VALUES($cid,$did,$seq,$src,$created,$text,$hash,$tok,NULL)";
                ins.Parameters.AddWithValue("$cid", c.ChunkId);
                ins.Parameters.AddWithValue("$did", c.DocId);
                ins.Parameters.AddWithValue("$seq", c.Seq);
                ins.Parameters.AddWithValue("$src", c.Source);
                ins.Parameters.AddWithValue("$created", c.CreatedAtUnixMs);
                ins.Parameters.AddWithValue("$text", c.Text);
                ins.Parameters.AddWithValue("$hash", c.ContentHash);
                ins.Parameters.AddWithValue("$tok", c.TokenEstimate);
                ins.ExecuteNonQuery();
                added = true;
            }
            return true;
        }

        /// <summary>Removes a document and all its chunks/embeddings (tombstone for deleted sources).</summary>
        public async Task DeleteAsync(string docId, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(docId)) return;
            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var del = conn.CreateCommand();
                del.CommandText = "DELETE FROM rag_documents WHERE doc_id=$id"; // cascades to chunks + embeddings
                del.Parameters.AddWithValue("$id", docId);
                del.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }
        }

        /// <summary>All document ids currently stored for a source (for tombstone reconciliation).</summary>
        public List<string> GetDocIdsForSource(string source)
        {
            var ids = new List<string>();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT doc_id FROM rag_documents WHERE source=$s";
            cmd.Parameters.AddWithValue("$s", source);
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
            return ids;
        }

        /// <summary>The stored metadata of every document of a source (id → <c>meta_json</c>, null when it has none).</summary>
        public Dictionary<string, string?> GetDocMetaForSource(string source)
        {
            var meta = new Dictionary<string, string?>(StringComparer.Ordinal);
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT doc_id, meta_json FROM rag_documents WHERE source=$s";
            cmd.Parameters.AddWithValue("$s", source);
            using var r = cmd.ExecuteReader();
            while (r.Read()) meta[r.GetString(0)] = r.IsDBNull(1) ? null : r.GetString(1);
            return meta;
        }

        /// <summary>The stored metadata of the given documents (id → <c>meta_json</c>); a document that is not stored is absent.</summary>
        public Dictionary<string, string?> GetDocMeta(IReadOnlyCollection<string> docIds)
        {
            var meta = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (docIds.Count == 0) return meta;
            using var conn = db.Open();
            foreach (var chunk in docIds.Distinct(StringComparer.Ordinal).Chunk(400))
            {
                using var cmd = conn.CreateCommand();
                var names = new List<string>();
                for (int i = 0; i < chunk.Length; i++)
                {
                    names.Add("$d" + i);
                    cmd.Parameters.AddWithValue("$d" + i, chunk[i]);
                }
                cmd.CommandText = $"SELECT doc_id, meta_json FROM rag_documents WHERE doc_id IN ({string.Join(",", names)})";
                using var r = cmd.ExecuteReader();
                while (r.Read()) meta[r.GetString(0)] = r.IsDBNull(1) ? null : r.GetString(1);
            }
            return meta;
        }

        /// <summary>The stored titles of the given documents (id → title); a document that is not stored, or has no title, is absent.</summary>
        public Dictionary<string, string> GetDocTitles(IReadOnlyCollection<string> docIds)
        {
            var titles = new Dictionary<string, string>(StringComparer.Ordinal);
            if (docIds.Count == 0) return titles;
            using var conn = db.Open();
            foreach (var chunk in docIds.Distinct(StringComparer.Ordinal).Chunk(400))
            {
                using var cmd = conn.CreateCommand();
                var names = new List<string>();
                for (int i = 0; i < chunk.Length; i++)
                {
                    names.Add("$d" + i);
                    cmd.Parameters.AddWithValue("$d" + i, chunk[i]);
                }
                cmd.CommandText = $"SELECT doc_id, title FROM rag_documents WHERE doc_id IN ({string.Join(",", names)}) AND title IS NOT NULL";
                using var r = cmd.ExecuteReader();
                while (r.Read()) titles[r.GetString(0)] = r.GetString(1);
            }
            return titles;
        }

        // ── withheld chunks ──
        //
        // A chunk of Klives' own records (a KliveAgent conversation turn, a memory) that names someone he has since
        // had Omniscience forget. The chunk stays in the index (its file is KliveAgent's, and is re-read whenever it
        // changes) but is not served. For someone erased only chunk ids are kept, never whom they named. Someone whose
        // analysis is switched off can be switched back on, so their id is kept with the chunks to release them then.

        /// <summary>Marks every chunk of <paramref name="sources"/> that names one of <paramref name="people"/>
        /// (<see cref="PersonNames"/>) as withheld. With <paramref name="settled"/>, those who can be switched back on are
        /// noted as dealt with (<see cref="WithheldPeople"/>). Returns how many marks are new.</summary>
        public async Task<int> WithholdChunksNamingAsync(IReadOnlyCollection<NamedPerson> people, IReadOnlyCollection<string> sources, bool settled = true, CancellationToken ct = default)
        {
            var found = new HashSet<(string ChunkId, string PersonId, string DocId)>();
            using (var conn = db.Open())
            {
                foreach (var person in people)
                    foreach (var clue in PersonNames.CluesFor(person, word => ReadTexts(conn, word, null, new[] { RagSource.RepoDocs }, 500, ct).Any(t => PersonNames.UsesAsWord(t.Text, word))))
                        foreach (var (chunkId, docId, text) in ReadTexts(conn, clue.Name, clue.NeedsBeside ? clue.Beside.Select(x => x.Name).ToList() : null, sources, 0, ct))
                            if (PersonNames.Names(clue, text)) found.Add((chunkId, person.PersonId ?? "", docId));
            }
            var handled = settled ? people.Select(p => p.PersonId).OfType<string>().ToList() : new List<string>();
            if (found.Count == 0 && handled.Count == 0) return 0;

            return await WriteAsync((conn, tx) =>
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                int added = 0;
                foreach (var (chunkId, personId, docId) in found)
                    added += Exec(conn, tx, "INSERT OR IGNORE INTO rag_withheld_chunks(chunk_id, person_id, doc_id, withheld_at) VALUES($c,$p,$d,$t)",
                        ("$c", chunkId), ("$p", personId), ("$d", docId), ("$t", now));
                foreach (var personId in handled)
                    Exec(conn, tx, "INSERT OR IGNORE INTO rag_withheld_people(person_id, withheld_at) VALUES($p,$t)", ("$p", personId), ("$t", now));
                return added;
            }, ct);
        }

        /// <summary>The chunks of <paramref name="sources"/> that hold these words (and one of <paramref name="beside"/>), in
        /// any casing: candidates, for the caller to check. <paramref name="limit"/> 0 reads them all.</summary>
        private IEnumerable<(string ChunkId, string DocId, string Text)> ReadTexts(SqliteConnection conn, string words, IReadOnlyCollection<string>? beside,
            IReadOnlyCollection<string> sources, int limit, CancellationToken ct)
        {
            using var cmd = conn.CreateCommand();
            var srcNames = new List<string>();
            foreach (var s in sources)
            {
                srcNames.Add("$s" + srcNames.Count);
                cmd.Parameters.AddWithValue(srcNames[^1], s);
            }
            string from;
            if (db.FtsAvailable)
            {
                static string Phrase(string text) => "\"" + text.Replace("\"", "\"\"") + "\"";
                from = "rag_chunks_fts f JOIN rag_chunks c ON c.rowid = f.rowid WHERE rag_chunks_fts MATCH $q";
                cmd.Parameters.AddWithValue("$q", Phrase(words) + (beside is { Count: > 0 } ? " AND (" + string.Join(" OR ", beside.Select(Phrase)) + ")" : ""));
            }
            else
            {
                // The longest word: the spacing between a name's words may differ in the text.
                string word = words.Split(' ').OrderByDescending(w => w.Length).First();
                from = "rag_chunks c WHERE c.text LIKE $q ESCAPE '\\'";
                cmd.Parameters.AddWithValue("$q", "%" + word.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
            }
            cmd.CommandText = $"SELECT c.chunk_id, c.doc_id, c.text FROM {from} AND c.source IN ({string.Join(",", srcNames)})" + (limit > 0 ? $" LIMIT {limit}" : "");
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ct.ThrowIfCancellationRequested();
                yield return (r.GetString(0), r.GetString(1), r.GetString(2));
            }
        }

        /// <summary>The people chunks are withheld for who can be switched back on.</summary>
        public HashSet<string> WithheldPeople()
        {
            var people = new HashSet<string>(StringComparer.Ordinal);
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            // The chunks too: someone whose withholding was cut short is not in the list of people yet.
            cmd.CommandText = "SELECT person_id FROM rag_withheld_people UNION SELECT DISTINCT person_id FROM rag_withheld_chunks WHERE person_id <> ''";
            using var r = cmd.ExecuteReader();
            while (r.Read()) people.Add(r.GetString(0));
            return people;
        }

        /// <summary>Whether everything that named this person has been withheld already.</summary>
        public bool WithheldFor(string personId)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM rag_withheld_people WHERE person_id=$p";
            cmd.Parameters.AddWithValue("$p", personId);
            return cmd.ExecuteScalar() != null;
        }

        /// <summary>Serves again what was withheld for these people alone (their analysis is back on).</summary>
        public Task ReleaseWithheldAsync(IReadOnlyCollection<string> personIds, CancellationToken ct = default) => WriteAsync((conn, tx) =>
        {
            foreach (var p in personIds)
            {
                Exec(conn, tx, "DELETE FROM rag_withheld_chunks WHERE person_id=$p", ("$p", p));
                Exec(conn, tx, "DELETE FROM rag_withheld_people WHERE person_id=$p", ("$p", p));
            }
            return 0;
        }, ct);

        /// <summary>Keeps what is withheld for these people for good, without saying for whom (they have been erased).</summary>
        public Task WithholdForGoodAsync(IReadOnlyCollection<string> personIds, CancellationToken ct = default) => WriteAsync((conn, tx) =>
        {
            foreach (var p in personIds)
            {
                Exec(conn, tx, "INSERT OR IGNORE INTO rag_withheld_chunks(chunk_id, person_id, doc_id, withheld_at) SELECT chunk_id, '', doc_id, withheld_at FROM rag_withheld_chunks WHERE person_id=$p", ("$p", p));
                Exec(conn, tx, "DELETE FROM rag_withheld_chunks WHERE person_id=$p", ("$p", p));
                Exec(conn, tx, "DELETE FROM rag_withheld_people WHERE person_id=$p", ("$p", p));
            }
            return 0;
        }, ct);

        private async Task<int> WriteAsync(Func<SqliteConnection, SqliteTransaction, int> write, CancellationToken ct)
        {
            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var tx = conn.BeginTransaction();
                int result = write(conn, tx);
                tx.Commit();
                return result;
            }
            finally { db.WriteLock.Release(); }
        }

        private static int Exec(SqliteConnection conn, SqliteTransaction tx, string sql, params (string Name, object Value)[] args)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
            return cmd.ExecuteNonQuery();
        }

        /// <summary>The withheld chunks among <paramref name="chunkIds"/>.</summary>
        public HashSet<string> WithheldChunks(IReadOnlyCollection<string> chunkIds)
        {
            var withheld = new HashSet<string>(StringComparer.Ordinal);
            if (chunkIds.Count == 0) return withheld;
            using var conn = db.Open();
            foreach (var chunk in chunkIds.Distinct(StringComparer.Ordinal).Chunk(400))
            {
                using var cmd = conn.CreateCommand();
                var names = new List<string>();
                for (int i = 0; i < chunk.Length; i++)
                {
                    names.Add("$c" + i);
                    cmd.Parameters.AddWithValue("$c" + i, chunk[i]);
                }
                cmd.CommandText = $"SELECT chunk_id FROM rag_withheld_chunks WHERE chunk_id IN ({string.Join(",", names)})";
                using var r = cmd.ExecuteReader();
                while (r.Read()) withheld.Add(r.GetString(0));
            }
            return withheld;
        }

        /// <summary>The text of a document without its withheld chunks; null when none of its chunks is withheld.</summary>
        public string? TextWithoutWithheld(string docId)
        {
            using var conn = db.Open();
            using (var any = conn.CreateCommand())
            {
                any.CommandText = "SELECT 1 FROM rag_withheld_chunks WHERE doc_id=$d LIMIT 1";
                any.Parameters.AddWithValue("$d", docId);
                if (any.ExecuteScalar() == null) return null;
            }
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT c.text FROM rag_chunks c WHERE c.doc_id=$d
AND NOT EXISTS (SELECT 1 FROM rag_withheld_chunks w WHERE w.chunk_id = c.chunk_id) ORDER BY c.seq";
            cmd.Parameters.AddWithValue("$d", docId);
            var parts = new List<string>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) parts.Add(r.GetString(0));
            return string.Join("\n\n", parts);
        }

        /// <summary>Reads a connector's persisted watermark (null if never run).</summary>
        public string? GetCursor(string connector)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT watermark FROM rag_cursors WHERE connector=$c";
            cmd.Parameters.AddWithValue("$c", connector);
            return cmd.ExecuteScalar() as string;
        }

        /// <summary>Persists a connector's watermark.</summary>
        public async Task SetCursorAsync(string connector, string watermark, CancellationToken ct = default)
        {
            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
INSERT INTO rag_cursors(connector, watermark, updated_at) VALUES($c,$w,$t)
ON CONFLICT(connector) DO UPDATE SET watermark=$w, updated_at=$t";
                cmd.Parameters.AddWithValue("$c", connector);
                cmd.Parameters.AddWithValue("$w", watermark);
                cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }
        }
    }
}
