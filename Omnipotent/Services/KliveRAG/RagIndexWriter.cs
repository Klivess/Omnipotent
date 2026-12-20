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

        /// <summary>Upserts one document. Returns true if anything changed (doc was new or content differed).</summary>
        public async Task<bool> UpsertAsync(RagDocument doc, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(doc.DocId) || string.IsNullOrEmpty(doc.Content)) return false;
            doc = Masked(doc);
            var chunks = RagChunker.Chunk(doc);
            if (chunks.Count == 0) return false;

            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();

                // Skip if the document content is byte-identical to what's stored.
                using (var check = conn.CreateCommand())
                {
                    check.CommandText = "SELECT content_hash FROM rag_documents WHERE doc_id=$id";
                    check.Parameters.AddWithValue("$id", doc.DocId);
                    var existing = check.ExecuteScalar() as string;
                    if (existing == doc.ContentHash) return false;
                }

                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                using var tx = conn.BeginTransaction();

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

                var newIds = new HashSet<string>(chunks.Select(c => c.ChunkId), StringComparer.Ordinal);

                // Delete chunks that no longer exist (and any whose text changed — re-inserted below).
                foreach (var kv in existingHashes)
                {
                    bool stillPresent = newIds.Contains(kv.Key);
                    bool changed = stillPresent && chunks.First(c => c.ChunkId == kv.Key).ContentHash != kv.Value;
                    if (!stillPresent || changed)
                    {
                        using var del = conn.CreateCommand();
                        del.Transaction = tx;
                        del.CommandText = "DELETE FROM rag_chunks WHERE chunk_id=$cid";
                        del.Parameters.AddWithValue("$cid", kv.Key);
                        del.ExecuteNonQuery();
                    }
                }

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
                }

                tx.Commit();
                return true;
            }
            finally { db.WriteLock.Release(); }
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
        // changes) but is never served again. Only chunk ids are kept, never whom they named.

        /// <summary>Marks every chunk of <paramref name="sources"/> whose text names one of <paramref name="names"/> as
        /// withheld. Returns how many were newly marked.</summary>
        public async Task<int> WithholdChunksNamingAsync(IEnumerable<string> names, IReadOnlyCollection<string> sources, CancellationToken ct = default)
        {
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var conn = db.Open())
            {
                foreach (var name in names.Select(n => (n ?? "").Trim()).Where(n => n.Length >= 3).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    using var cmd = conn.CreateCommand();
                    var srcNames = new List<string>();
                    foreach (var s in sources)
                    {
                        srcNames.Add("$s" + srcNames.Count);
                        cmd.Parameters.AddWithValue(srcNames[^1], s);
                    }
                    if (db.FtsAvailable)
                    {
                        // A phrase: the name's words in order, as whole words ("Sam" is not "Samuel").
                        cmd.CommandText = $@"SELECT c.chunk_id, c.doc_id FROM rag_chunks_fts f JOIN rag_chunks c ON c.rowid = f.rowid
WHERE rag_chunks_fts MATCH $q AND c.source IN ({string.Join(",", srcNames)})";
                        cmd.Parameters.AddWithValue("$q", "\"" + name.Replace("\"", "\"\"") + "\"");
                    }
                    else
                    {
                        cmd.CommandText = $"SELECT chunk_id, doc_id FROM rag_chunks WHERE source IN ({string.Join(",", srcNames)}) AND text LIKE $q ESCAPE '\\'";
                        cmd.Parameters.AddWithValue("$q", "%" + name.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%");
                    }
                    try
                    {
                        using var r = cmd.ExecuteReader();
                        while (r.Read()) found[r.GetString(0)] = r.GetString(1);
                    }
                    catch (SqliteException) { /* a name FTS cannot parse as a phrase: nothing to match on */ }
                }
            }
            if (found.Count == 0) return 0;

            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var tx = conn.BeginTransaction();
                int added = 0;
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                foreach (var (chunkId, docId) in found)
                {
                    using var ins = conn.CreateCommand();
                    ins.Transaction = tx;
                    ins.CommandText = "INSERT OR IGNORE INTO rag_withheld_chunks(chunk_id, doc_id, withheld_at) VALUES($c,$d,$t)";
                    ins.Parameters.AddWithValue("$c", chunkId);
                    ins.Parameters.AddWithValue("$d", docId);
                    ins.Parameters.AddWithValue("$t", now);
                    added += ins.ExecuteNonQuery();
                }
                tx.Commit();
                return added;
            }
            finally { db.WriteLock.Release(); }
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
