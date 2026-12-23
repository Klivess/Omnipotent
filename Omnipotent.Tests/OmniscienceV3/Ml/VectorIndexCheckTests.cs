using Omnipotent.Services.OmniscienceV3.Ml;
using Omnipotent.Services.OmniscienceV3.Ml.Vectors;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Tests.OmniscienceV3.Ml
{
    /// <summary>The index checks seek for unfiled rows and count only when they must; they must answer as the full scans did.</summary>
    public sealed class VectorIndexCheckTests : IAsyncLifetime
    {
        private const string Space = "message", Model = "m";
        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_vecchecks_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(1_700_000_000_000);
        private OmniscienceStores stores = null!;
        private VectorStore vectors = null!;

        public async Task InitializeAsync()
        {
            stores = await OmniscienceStores.OpenAsync(new StorePaths(root), clock);
            vectors = new VectorStore(stores.Vectors, clock);
            await vectors.InitializeAsync();
        }

        public async Task DisposeAsync()
        {
            await stores.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { }
        }

        private Task PutAsync(string id, string? partition, string space = Space, string model = Model, int dims = 4) =>
            stores.Vectors.WriteAsync((c, tx) => c.Exec(tx, """
                INSERT OR REPLACE INTO vectors(space, item_id, model, dims, quant, scale, vec, partition_key, source_version, created_at_ms)
                VALUES($s,$i,$m,$d,'i8',0.01,$v,$p,1,0)
                """, ("$s", space), ("$i", id), ("$m", model), ("$d", dims), ("$v", Enumerable.Range(1, dims).Select(x => (byte)x).ToArray()), ("$p", partition)));

        /// <summary>Puts index versions straight into the table, and drops what the store remembers of them.</summary>
        private async Task IndexAsync(int active, int? pending, long trainedOn)
        {
            await stores.Vectors.WriteAsync((c, tx) =>
            {
                c.Exec(tx, "DELETE FROM vector_ivf");
                foreach (var (version, state) in new[] { (active, "active"), (pending ?? 0, "pending") }.Where(x => x.Item1 > 0))
                    c.Exec(tx, "INSERT INTO vector_ivf(space, model, version, state, lists, dims, centroids, trained_on, trained_at_ms) VALUES($s,$m,$v,$st,1,4,$c,$n,0)",
                        ("$s", Space), ("$m", Model), ("$v", version), ("$st", state), ("$c", VectorMath.ToBytes(new float[] { 1, 0, 0, 0 })), ("$n", trainedOn));
            });
            vectors = new VectorStore(stores.Vectors, clock);
        }

        private long OldStale(int version)
        {
            using var c = stores.Vectors.OpenRead();
            return c.Scalar<long>(null, "SELECT COUNT(*) FROM vectors WHERE space=$s AND model=$m AND (partition_key IS NULL OR partition_key NOT LIKE $k)",
                ("$s", Space), ("$m", Model), ("$k", $"ivf{version}:%"));
        }

        private bool OldDue(long threshold)
        {
            long count = vectors.Count(Space, Model);
            var status = vectors.Status(Space, Model);
            if (status != null) status = status with { UnassignedOrStale = OldStale(status.PendingVersion ?? status.ActiveVersion) };
            return (status == null && count >= threshold)
                   || (status != null && (count >= status.TrainedOn * 4 || status.PendingVersion != null || status.UnassignedOrStale > count / 20));
        }

        private static readonly string?[] Partitions =
        {
            null, "", " ", "0", "ivf", "ivf1", "ivf1:", "ivf1:0", "ivf1:-1", "ivf1:4095", "ivf1;", "ivf1;0", "ivf10:3", "ivf12:0", "ivf2:0", "ivf2:-1", "ivf3:1",
            "ivf9:9", "ivf0:1", "iv", "ivg", "a conversation", "zebra", ":", ";", "1234567890", "person-7",
        };

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(10)]
        [InlineData(12)]
        public async Task UnfiledRows_AreTheOnesTheFullScanFound(int version)
        {
            for (int i = 0; i < Partitions.Length; i++) await PutAsync("i" + i, Partitions[i]);
            await PutAsync("other-space", null, space: "image");
            await PutAsync("other-model", null, model: "m2");
            await IndexAsync(version, null, trainedOn: 1_000);
            Assert.Equal(OldStale(version), vectors.Status(Space, Model)!.UnassignedOrStale);

            int stale = (int)OldStale(version), moved = 0, step;
            while ((step = await vectors.ReassignStepAsync(Space, Model, batch: 4)) > 0)
            {
                Assert.InRange(step, 1, 4);
                moved += step;
            }
            Assert.Equal(stale, moved);
            Assert.Equal(0, OldStale(version));
            using var c = stores.Vectors.OpenRead();
            Assert.Equal(2, c.Scalar<long>(null, "SELECT COUNT(*) FROM vectors WHERE partition_key IS NULL")); // the other space and model
        }

        [Fact]
        public async Task IndexDue_DecidesAsTheFullCountsDid()
        {
            var rng = new Random(5);
            int due = 0, notDue = 0;
            for (int round = 0; round < 60; round++)
            {
                await stores.Vectors.WriteAsync((c, tx) => { c.Exec(tx, "DELETE FROM vectors"); c.Exec(tx, "DELETE FROM vector_ivf"); });
                int rows = rng.Next(0, 90), unfiled = rng.Next(3) == 0 ? 0 : rng.Next(0, 8), elsewhere = rng.Next(0, 60);
                // Rows of another space push the last rowid above this space's count, and deleted rows leave gaps.
                for (int i = 0; i < elsewhere; i++) await PutAsync("e" + i, null, space: "image");
                for (int i = 0; i < rows; i++) await PutAsync("i" + i, i < unfiled ? null : "ivf1:0");
                for (int i = 0; i < rows; i += 9) if (rng.Next(2) == 0) await vectors.DeleteAsync(Space, Model, new[] { "i" + i });
                bool indexed = rng.Next(4) != 0;
                if (indexed) await IndexAsync(1, rng.Next(6) == 0 ? 2 : null, trainedOn: rng.Next(1, 40));
                else vectors = new VectorStore(stores.Vectors, clock);
                foreach (long threshold in new long[] { 0, 1, 20, 45, 1_000 })
                {
                    bool expected = OldDue(threshold);
                    Assert.Equal(expected, vectors.IndexDue(Space, Model, threshold));
                    if (expected) due++; else notDue++;
                }
            }
            Assert.True(due > 50 && notDue > 50, $"both answers must be exercised ({due} due, {notDue} not)");
        }

        [Theory]
        [InlineData("IS NULL")]
        [InlineData("< $k")]
        [InlineData(">= $k")]
        public void EachCondition_SeeksOnThePartition(string condition)
        {
            using var c = stores.Vectors.OpenRead();
            string plan = string.Join("\n", c.Query(null, "EXPLAIN QUERY PLAN SELECT COUNT(*) FROM vectors WHERE space='message' AND model='m' AND partition_key " + condition, r => r.GetString(3), ("$k", "ivf3:")));
            Assert.Contains("SEARCH vectors USING COVERING INDEX ix_vectors_partition (space=? AND model=? AND partition_key", plan);
        }
    }
}
