using Newtonsoft.Json;
using Omnipotent.Services.OmniDefence;

namespace Omnipotent.Tests.OmniDefence
{
    /// <summary>
    /// The IP records read by several readers at once must be the records one read gives, in its order, or no
    /// records at all: blocking and scoring stand on them.
    /// </summary>
    public sealed class ParallelRecordLoadTests : IDisposable
    {
        private readonly string dbPath = Path.Combine(Path.GetTempPath(), "omnidefence-records-" + Guid.NewGuid().ToString("N") + ".db");

        public void Dispose()
        {
            TestSqlitePools.ClearUnder(dbPath);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                try { if (File.Exists(dbPath + suffix)) File.Delete(dbPath + suffix); } catch { }
            }
        }

        private async Task<OmniDefenceStore> OpenAsync(int records)
        {
            var store = new OmniDefenceStore(dbPath);
            await store.InitializeAsync();
            // Addresses in no order, so the order of the rows is not the order of their key.
            await store.UpsertIpRecordsAsync(Enumerable.Range(0, records).Select(i => new IpRecord
            {
                Ip = $"203.{i * 7 % 251}.{i / 251}.{i % 251}", FirstSeen = 1000 + i, LastSeen = 2000 + i % 5, TotalRequests = i,
                Status = i % 9 == 0 ? "Blocked" : "Normal", ThreatScore = i % 300, Latitude = i % 4 == 0 ? null : i / 100.0, Notes = i % 3 == 0 ? "note " + i : null
            }).ToList());
            return store;
        }

        private static Task ExecAsync(OmniDefenceStore store, string sql) => store.WithLockAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        });

        private static async Task<OmniDefenceStore.ReadCost> AssertSameAsync(OmniDefenceStore store)
        {
            store.ParallelRecordLoad = false;
            var single = await store.LoadAllIpRecordsMeasuredAsync();
            Assert.Equal(1, single.Cost.Readers);
            store.ParallelRecordLoad = true;
            var shared = await store.LoadAllIpRecordsMeasuredAsync();
            Assert.Equal(JsonConvert.SerializeObject(single.Records), JsonConvert.SerializeObject(shared.Records));
            Assert.Equal(single.Records.Count, shared.Cost.Rows);
            return shared.Cost;
        }

        [Fact]
        public async Task SideBySide_GivesTheSameRecordsInTheSameOrder_WithGapsInTheRowIds()
        {
            var store = await OpenAsync(3000);
            await ExecAsync(store, "DELETE FROM ip_records WHERE rowid BETWEEN 400 AND 1300 OR rowid % 11 = 0");
            // An update keeps its place.
            await store.UpsertIpRecordAsync(new IpRecord { Ip = "203.0.0.0", LastSeen = 9000, Status = "Blocked" });

            var cost = await AssertSameAsync(store);

            Assert.Equal(8, cost.Readers);
            Assert.Contains("8 readers side by side", cost.ToString());
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task TwoRowsFarApart_AreBothRead()
        {
            var store = await OpenAsync(2);
            await ExecAsync(store, "UPDATE ip_records SET rowid = 500000 WHERE rowid = 2");
            Assert.Equal(8, (await AssertSameAsync(store)).Readers);
            await store.ShutdownAsync();
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(300)]
        public async Task ASmallTable_IsReadAsBefore(int records)
        {
            var store = await OpenAsync(records);
            Assert.Equal(1, (await AssertSameAsync(store)).Readers);
            // Nor does a threshold of nothing trip over a table with next to nothing in it.
            store.ParallelRecordLoadFrom = 0;
            await AssertSameAsync(store);
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task OnePartThatFails_FailsTheWholeLoad()
        {
            var store = await OpenAsync(3000);
            await ExecAsync(store, "UPDATE ip_records SET total_requests = 'unreadable' WHERE rowid = 1700");

            await Assert.ThrowsAsync<FormatException>(() => store.LoadAllIpRecordsMeasuredAsync());
            var tracker = new IpThreatTracker(store);
            await Assert.ThrowsAsync<FormatException>(() => tracker.LoadAsync());
            Assert.False(tracker.Loaded);
            Assert.Empty(tracker.All());
            await store.ShutdownAsync();
        }

        [Fact]
        public async Task APart_SearchesItsRowIds()
        {
            var store = await OpenAsync(1);
            var plan = await store.QueryAsync("EXPLAIN QUERY PLAN " + OmniDefenceStore.IpRecordRangeSql, new() { ["$from"] = 1L, ["$to"] = 9L });
            Assert.Equal("SEARCH ip_records USING INTEGER PRIMARY KEY (rowid>? AND rowid<?)", (string?)Assert.Single(plan)["detail"]);
            await store.ShutdownAsync();
        }
    }
}
