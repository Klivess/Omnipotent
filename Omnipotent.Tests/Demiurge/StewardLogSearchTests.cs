using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>The search over a Steward's log gives the hits, order and scores of the query it replaced, can be
    /// stopped, and gets past a record of the log that cannot be read.</summary>
    [Collection("DemiurgeSerial")]
    public sealed class StewardLogSearchTests : IDisposable
    {
        private const string OldSql = @"
SELECT e.sequence, bm25(steward_event_fts) AS rank
FROM steward_event_fts
JOIN steward_events e ON e.id = steward_event_fts.rowid
WHERE steward_event_fts MATCH $query AND e.steward_id = $steward
ORDER BY rank
LIMIT $limit;";
        private readonly string temp = Path.Combine(Path.GetTempPath(), "steward-log-search", Guid.NewGuid().ToString("N"));
        private string IndexPath => Path.Combine(temp, "retrieval.sqlite");

        public StewardLogSearchTests() => Directory.CreateDirectory(temp);

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(temp, recursive: true); } catch { }
        }

        private static string NewStewardId() => "test_" + Guid.NewGuid().ToString("N");

        /// <summary>Straight into the file: an append waits for the disk each time.</summary>
        private static void WriteLog(string stewardID, int events, Func<int, string> text, int unreadable = -1)
        {
            string folder = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "EventLog");
            Directory.CreateDirectory(folder);
            var lines = new StringBuilder();
            for (int i = 1; i <= events; i++)
                lines.Append(i == unreadable ? "{\"Sequence\":" + i + ",\"Text\":\"torn" : JsonConvert.SerializeObject(new StewardEvent
                {
                    Sequence = i, EventID = "e" + i, StewardID = stewardID, Type = "status", Author = "commander", Text = text(i),
                    Timestamp = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(i),
                })).Append('\n');
            File.WriteAllText(Path.Combine(folder, stewardID + ".log.jsonl"), lines.ToString());
        }

        private long Cursor(string stewardID)
        {
            using var conn = new SqliteConnection("Data Source=" + IndexPath);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT contiguous_sequence FROM steward_retrieval_cursors WHERE steward_id=$s";
            cmd.Parameters.AddWithValue("$s", stewardID);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        [Fact]
        public void HitsOrderAndScores_AreThoseOfTheOldQuery()
        {
            var random = new Random(7);
            string[] words = Enumerable.Range(0, 40).Select(i => "word" + i).ToArray();
            string Words(int count) => string.Join(' ', Enumerable.Range(0, count).Select(_ => words[(int)(40 * Math.Pow(random.NextDouble(), 2))]));
            string[] stewards = { NewStewardId(), NewStewardId(), NewStewardId() };
            foreach (string id in stewards) WriteLog(id, 700, i => Words(i % 3 == 0 ? 2 : 1 + i % 12)); // short ones, so many scores are equal
            var index = new StewardRetrievalIndex(new StewardEventLogStore(_ => { }), IndexPath);
            foreach (string id in stewards) index.EnsureFresh(id);

            using var conn = new SqliteConnection("Data Source=" + IndexPath);
            conn.Open();
            for (int n = 0; n < 150; n++)
            {
                string id = stewards[n % 3];
                var terms = Words(1 + random.Next(24)).Split(' ').Distinct().ToList();
                int limit = n % 5 == 0 ? 100 : 12;
                using var old = conn.CreateCommand();
                old.CommandText = OldSql;
                old.Parameters.AddWithValue("$query", string.Join(" OR ", terms.Select(t => "\"" + t + "\"")));
                old.Parameters.AddWithValue("$steward", id);
                old.Parameters.AddWithValue("$limit", limit);
                var expected = new List<(long, double)>();
                using (var reader = old.ExecuteReader()) while (reader.Read()) expected.Add((reader.GetInt64(0), -reader.GetDouble(1)));

                Assert.Equal(expected, index.Search(id, string.Join(' ', terms), limit).Select(h => (h.Sequence, h.Score)));
            }
        }

        /// <summary>Few matches and many are looked up in two ways: around the number where one takes over from the
        /// other, the answer is that of the old query.</summary>
        [Theory]
        [InlineData(1)]
        [InlineData(StewardRetrievalIndex.FewMatches - 1)]
        [InlineData(StewardRetrievalIndex.FewMatches)]
        [InlineData(StewardRetrievalIndex.FewMatches + 1)]
        public void FewMatchesAndMany_GiveTheSameHits(int matches)
        {
            // Half of the matches are another Steward's, which the count includes and the answer does not.
            string mine = NewStewardId(), other = NewStewardId();
            WriteLog(mine, 1_200, i => i <= (matches + 1) / 2 ? "pelican " + new string('a', i % 7 + 1) : "nothing new");
            WriteLog(other, 1_200, i => i <= matches / 2 ? "pelican" : "nothing new");
            var index = new StewardRetrievalIndex(new StewardEventLogStore(_ => { }), IndexPath);
            index.EnsureFresh(mine);
            index.EnsureFresh(other);

            using var conn = new SqliteConnection("Data Source=" + IndexPath);
            conn.Open();
            using var old = conn.CreateCommand();
            old.CommandText = OldSql;
            old.Parameters.AddWithValue("$query", "\"pelican\"");
            old.Parameters.AddWithValue("$steward", mine);
            old.Parameters.AddWithValue("$limit", 12);
            var expected = new List<(long, double)>();
            using (var reader = old.ExecuteReader()) while (reader.Read()) expected.Add((reader.GetInt64(0), -reader.GetDouble(1)));

            Assert.Equal(Math.Min(12, (matches + 1) / 2), expected.Count);
            Assert.Equal(expected, index.Search(mine, "pelican").Select(h => (h.Sequence, h.Score)));
        }

        [Fact]
        public async Task AnUnreadableRecord_DoesNotStopTheIndex()
        {
            string id = NewStewardId();
            WriteLog(id, 2_600, i => i == 2_590 ? "the pelican" : "nothing new", unreadable: 100); // over 2,000 follow it
            var index = new StewardRetrievalIndex(new StewardEventLogStore(_ => { }), IndexPath);

            await Task.Run(() => index.EnsureFresh(id)).WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Equal(2_590, Assert.Single(index.Search(id, "pelican")).Sequence);
            Assert.Equal(2_600, Cursor(id));
        }

        // The log knows its last event as 2,000 and the file has gone on by two: a page read from its end starts at the third.
        [Fact]
        public void EventsAppendedWhileAFullPageIsRead_DoNotPushTheOldestOut()
        {
            string id = NewStewardId();
            string Text(int i) => i == 1 ? "the pelican" : "nothing new";
            WriteLog(id, 2_000, Text);
            var log = new StewardEventLogStore(_ => { });
            Assert.Equal(2_000, log.GetLastSequence(id));
            WriteLog(id, 2_002, Text);
            Assert.Equal(1, log.ReadSince(id, 0, max: 2_000)[0].Sequence);

            log = new StewardEventLogStore(_ => { });
            WriteLog(id, 2_000, Text);
            Assert.Equal(2_000, log.GetLastSequence(id));
            WriteLog(id, 2_002, Text);
            Assert.Equal(1, Assert.Single(new StewardRetrievalIndex(log, IndexPath).Search(id, "pelican")).Sequence);
        }

        [Fact]
        public void AnEventAppendedAfterASearch_IsFoundByTheNext()
        {
            string id = NewStewardId();
            var log = new StewardEventLogStore(_ => { });
            var index = new StewardRetrievalIndex(log, IndexPath);
            Assert.Empty(index.Search(id, "pelican"));
            log.Append(new StewardEvent { StewardID = id, Type = StewardEventTypes.Status, Text = "a pelican" });
            Assert.Single(index.Search(id, "pelican"));
            Assert.Single(new StewardRetrievalIndex(new StewardEventLogStore(_ => { }), IndexPath).Search(id, "pelican")); // after a restart
        }

        [Fact]
        public async Task ACancelledSearch_Stops_AndTheNextOneWorks()
        {
            string id = NewStewardId();
            var index = new StewardRetrievalIndex(new StewardEventLogStore(_ => { }), IndexPath);
            using (var conn = new SqliteConnection("Data Source=" + IndexPath))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 60000)
INSERT INTO steward_events(steward_id, sequence, event_id, type, timestamp_utc, body, snippet)
SELECT $s, i, 'e' || i, 'status', '2026-12-01T00:00:00.0000000Z', 'one two three four five six', '' FROM n;";
                cmd.Parameters.AddWithValue("$s", id);
                cmd.ExecuteNonQuery();
            }

            using var over = new CancellationTokenSource();
            over.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => index.SearchIndexed(id, "one two", cancellationToken: over.Token));

            // Cancelled while it runs. One that ends first gives its hits; either way the connection is as good as new.
            for (int ms = 0; ms < 12; ms += 3)
            {
                using var soon = new CancellationTokenSource(ms);
                try { Assert.Equal(12, (await Task.Run(() => index.SearchIndexed(id, "one two three four five six", cancellationToken: soon.Token))).Count); }
                catch (OperationCanceledException) { }
                Assert.Equal(12, index.SearchIndexed(id, "one two").Count);
            }
        }

        /// <summary>The events are replaced by a list that takes seconds to walk, so that only an interrupt can end the
        /// query while it runs: without one it gives its hits in the end.</summary>
        [Fact]
        public void ACancelledSearch_IsInterruptedWhileItRuns()
        {
            var index = new StewardRetrievalIndex(new StewardEventLogStore(_ => { }), IndexPath);
            using (var conn = new SqliteConnection("Data Source=" + IndexPath))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
INSERT INTO steward_events(steward_id, sequence, event_id, type, timestamp_utc, body, snippet)
VALUES('s', 1, 'e1', 'status', '2026-12-01T00:00:00.0000000Z', 'one two', '');
DROP TABLE steward_events;
CREATE VIEW steward_events AS
WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 20000000)
SELECT i AS id, 's' AS steward_id, i AS sequence, 'e' || i AS event_id, 'status' AS type,
       '2026-12-01T00:00:00.0000000Z' AS timestamp_utc, 'one two' AS body, '' AS snippet FROM n;";
                cmd.ExecuteNonQuery();
            }

            using var soon = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var given = Assert.ThrowsAny<OperationCanceledException>(() => index.SearchIndexed("s", "one", cancellationToken: soon.Token));
            Assert.IsType<SqliteException>(given.InnerException); // stopped inside the query, not before it
        }

        [Fact]
        public async Task APartTheWakeGaveUpOn_IsToldToStop()
        {
            var wake = new StewardWakeCycle(null!, null!, null!) { OptionalPartBudget = TimeSpan.FromMilliseconds(50) };
            var stopped = new TaskCompletionSource();
            Assert.Null(await wake.ReadOptionalAsync<string>("s", "log search", async givenUp =>
            {
                try { await Task.Delay(Timeout.Infinite, givenUp); }
                finally { stopped.SetResult(); }
                return "never";
            }));
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
