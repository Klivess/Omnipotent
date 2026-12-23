using Microsoft.Data.Sqlite;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.KliveRAG;
using Omnipotent.Services.KliveRAG.Connectors;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Omnipotent.Tests.KliveRAG
{
    /// <summary>Upserts that look before they chunk, and many documents to a commit, leave exactly the rows that one
    /// document at a time left; a Steward's cursor never passes an event that is not stored.</summary>
    public class KliveRAGReindexTests : RagLegTestBase
    {
        private static string Mask(string text) => text.Replace("hunter2", "[masked]");

        [Theory]
        [InlineData(1, 1)]
        [InlineData(2, 7)]
        [InlineData(3, 150)] // more than one commit
        public async Task TheSameRowsAsBefore(int seed, int together)
        {
            var old = new KliveRAGDb(Path.Combine(Folder, "old.db"));
            old.Migrate();
            var writer = new RagIndexWriter(Db, Mask);
            var random = new Random(seed);

            for (int round = 0; round < 400 / together + 3; round++)
            {
                var docs = Enumerable.Range(0, together).Select(_ => RandomDocument(random)).ToList();
                int before = docs.Count(d => OldUpsert(old, d));
                int after = together == 1 ? (await writer.UpsertAsync(docs[0]) ? 1 : 0) : await writer.UpsertManyAsync(docs);
                Assert.Equal(before, after);
            }

            Assert.NotEmpty(Dump(old));
            Assert.Equal(Dump(old), Dump(Db));
            Assert.DoesNotContain("hunter2", Dump(Db));
        }

        [Fact]
        public async Task ManyDocumentsWithTheSameId_TheLastOneStays()
        {
            var writer = new RagIndexWriter(Db);
            await writer.UpsertAsync(Doc("a", "the first text"));
            Assert.Equal(2, await writer.UpsertManyAsync(new[] { Doc("a", "the second text"), Doc("a", "the first text") }));
            Assert.Contains("the first text", Dump(Db));
            Assert.DoesNotContain("the second text", Dump(Db));
        }

        [Fact]
        public async Task AnUnchangedDocument_DoesNotWaitForTheWriteLock()
        {
            var writer = new RagIndexWriter(Db);
            await writer.UpsertAsync(Doc("a", "text"));
            await Db.WriteLock.WaitAsync();
            try { Assert.False(await writer.UpsertAsync(Doc("a", "text")).WaitAsync(TimeSpan.FromSeconds(30))); }
            finally { Db.WriteLock.Release(); }
        }

        [Fact]
        public async Task OneDocumentFails_ThoseBeforeItAreKept()
        {
            var writer = new RagIndexWriter(Db, text => text.Contains("boom") ? throw new InvalidOperationException("boom") : text);
            var docs = Enumerable.Range(0, 100).Select(i => Doc($"d{i:000}", i == 80 ? "boom" : "text " + i)).ToList();
            await Assert.ThrowsAsync<InvalidOperationException>(() => writer.UpsertManyAsync(docs));
            Assert.Equal(docs.Take(80).Select(d => d.DocId), writer.GetDocIdsForSource(RagSource.AgentMemories).Order(StringComparer.Ordinal));
        }

        [Fact]
        public async Task AStewardsCursor_MovesOnlyPastStoredEvents()
        {
            string steward = "rag-" + Guid.NewGuid().ToString("N");
            var events = new StewardEventLogStore(_ => { });
            // A folder of its own: the shared one holds other tests' logs, which this connector would read as well.
            string logs = Directory.CreateDirectory(Path.Combine(Folder, "EventLog")).FullName;
            typeof(StewardEventLogStore).GetField("root", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(events, logs);
            for (int i = 1; i <= 100; i++)
                events.Append(new StewardEvent
                {
                    StewardID = steward, Author = "commander", Timestamp = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i),
                    Type = i % 10 == 0 ? StewardEventTypes.ToolCall : StewardEventTypes.AgentMessage,
                    Text = i == 71 ? "an event that cannot be stored yet: boom" : $"a message long enough to be indexed, number {i}",
                });
            var demiurge = (global::Omnipotent.Services.Demiurge.Demiurge)RuntimeHelpers.GetUninitializedObject(typeof(global::Omnipotent.Services.Demiurge.Demiurge));
            typeof(global::Omnipotent.Services.Demiurge.Demiurge).GetProperty("EventLog")!.SetValue(demiurge, events);

            bool failing = true;
            var writer = new RagIndexWriter(Db, text => failing && text.Contains("boom") ? throw new IOException("not now") : text);
            var connector = new DemiurgeEventConnector(writer, _ => { }, () => Task.FromResult<global::Omnipotent.Services.Demiurge.Demiurge?>(demiurge));
            await Assert.ThrowsAsync<IOException>(() => connector.RunIncrementalAsync(CancellationToken.None));
            Assert.Null(writer.GetCursor("projects:" + steward));
            Assert.Equal(63, Stored(writer, steward)); // 70 events before it, 7 of them tool calls

            failing = false;
            await connector.RunIncrementalAsync(CancellationToken.None);
            Assert.Equal("100", writer.GetCursor("projects:" + steward));
            Assert.Equal(90, Stored(writer, steward));
            connector.Detach();
        }

        // ── helpers ──

        private static int Stored(RagIndexWriter writer, string steward) =>
            writer.GetDocIdsForSource(RagSource.DemiurgeEvents).Count(id => id.StartsWith($"projevt:{steward}:"));

        private static RagDocument Doc(string id, string text) => new()
        {
            DocId = id, Source = RagSource.AgentMemories, Title = "t", Content = text,
            ContentHash = RagChunker.Hash(text), CreatedAtUnixMs = 1, SingleChunk = true,
        };

        /// <summary>One of 12 documents: its text one of a few versions, so that some rounds change nothing, some grow it,
        /// some shrink it, and some only move its expiry.</summary>
        private static RagDocument RandomDocument(Random random)
        {
            int id = random.Next(12), parts = random.Next(0, 6), kind = id % 4, expiry = random.Next(3);
            var pieces = Enumerable.Range(0, parts).Select(p =>
                $"# Part {p} of {id}\n" + string.Join(" ", Enumerable.Repeat($"Sentence of version {random.Next(2)}, password hunter2.", kind == 0 ? 2 : 15))).ToList();
            string text = parts == 0 ? (random.Next(2) == 0 ? "" : "  \n ") : string.Join("\n\n", pieces);
            return new RagDocument
            {
                DocId = "doc:" + id, Source = RagSource.RepoDocs, Title = "title " + id, Uri = "u" + id, Content = text,
                ContentHash = RagChunker.Hash(text), CreatedAtUnixMs = id, ExpiresAtUnixMs = expiry == 0 ? null : expiry,
                IsMarkdown = kind == 1, SingleChunk = kind == 0, PreChunks = kind == 2 ? pieces : null,
            };
        }

        private static string Dump(KliveRAGDb db)
        {
            var lines = new List<string>();
            using var conn = db.Open();
            foreach (string sql in new[]
            {
                "SELECT doc_id, source, title, uri, content, content_hash, created_at, expires_at, meta_json FROM rag_documents ORDER BY doc_id",
                "SELECT rowid, chunk_id, doc_id, seq, source, created_at, text, content_hash, token_estimate, embedded_at FROM rag_chunks ORDER BY rowid",
                "SELECT name, value FROM rag_counters ORDER BY name",
            })
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                using var r = cmd.ExecuteReader();
                while (r.Read()) lines.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "NULL" : r.GetValue(i).ToString())));
            }
            return string.Join("\n", lines);
        }

        /// <summary>The upsert as it was: chunked first, matched by scanning, one commit per document.</summary>
        private static bool OldUpsert(KliveRAGDb db, RagDocument doc)
        {
            if (string.IsNullOrEmpty(doc.DocId) || string.IsNullOrEmpty(doc.Content)) return false;
            string content = Mask(doc.Content);
            var pre = doc.PreChunks?.Select(Mask).ToList();
            if (content != doc.Content || (pre != null && !pre.SequenceEqual(doc.PreChunks!)))
                doc = new RagDocument
                {
                    DocId = doc.DocId, Source = doc.Source, Title = doc.Title, Uri = doc.Uri, Content = content,
                    ContentHash = RagChunker.Hash(doc.ContentHash + "\n" + content), CreatedAtUnixMs = doc.CreatedAtUnixMs,
                    ExpiresAtUnixMs = doc.ExpiresAtUnixMs, IsMarkdown = doc.IsMarkdown, SingleChunk = doc.SingleChunk, PreChunks = pre,
                };
            var chunks = RagChunker.Chunk(doc);
            if (chunks.Count == 0) return false;

            using var conn = db.Open();
            object expires = (object?)doc.ExpiresAtUnixMs ?? DBNull.Value;
            using (var check = Command(conn, "SELECT content_hash FROM rag_documents WHERE doc_id=$id", ("$id", doc.DocId)))
                if (check.ExecuteScalar() as string == doc.ContentHash)
                {
                    using var renew = Command(conn, "UPDATE rag_documents SET expires_at=$e WHERE doc_id=$id AND expires_at IS NOT $e", ("$id", doc.DocId), ("$e", expires));
                    renew.ExecuteNonQuery();
                    return false;
                }

            using (var up = Command(conn, @"
INSERT INTO rag_documents(doc_id, source, title, uri, content, content_hash, created_at, indexed_at, expires_at, meta_json)
VALUES($id,$src,$title,$uri,$content,$hash,$created,0,$expires,NULL)
ON CONFLICT(doc_id) DO UPDATE SET source=$src, title=$title, uri=$uri, content=$content, content_hash=$hash, created_at=$created, expires_at=$expires",
                ("$id", doc.DocId), ("$src", doc.Source), ("$title", doc.Title!), ("$uri", doc.Uri!), ("$content", doc.Content),
                ("$hash", doc.ContentHash), ("$created", doc.CreatedAtUnixMs), ("$expires", expires)))
                up.ExecuteNonQuery();

            var existing = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var read = Command(conn, "SELECT chunk_id, content_hash FROM rag_chunks WHERE doc_id=$id", ("$id", doc.DocId)))
            using (var r = read.ExecuteReader())
                while (r.Read()) existing[r.GetString(0)] = r.GetString(1);
            foreach (var kv in existing)
                if (chunks.FirstOrDefault(c => c.ChunkId == kv.Key)?.ContentHash != kv.Value)
                    using (var del = Command(conn, "DELETE FROM rag_chunks WHERE chunk_id=$c", ("$c", kv.Key))) del.ExecuteNonQuery();
            foreach (var c in chunks)
            {
                if (existing.TryGetValue(c.ChunkId, out var h) && h == c.ContentHash) continue;
                using var ins = Command(conn, "INSERT INTO rag_chunks(chunk_id, doc_id, seq, source, created_at, text, content_hash, token_estimate, embedded_at) VALUES($c,$d,$q,$s,$t,$x,$h,$k,NULL)",
                    ("$c", c.ChunkId), ("$d", c.DocId), ("$q", c.Seq), ("$s", c.Source), ("$t", c.CreatedAtUnixMs), ("$x", c.Text), ("$h", c.ContentHash), ("$k", c.TokenEstimate));
                ins.ExecuteNonQuery();
            }
            return true;
        }

        private static SqliteCommand Command(SqliteConnection conn, string sql, params (string Name, object Value)[] values)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
            return cmd;
        }
    }
}
