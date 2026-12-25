using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniBlox.Assets;
using Omnipotent.Services.OmniBlox.Roblox;

namespace Omnipotent.Tests.OmniBlox
{
    /// <summary>
    /// The Asset Library's counts are never made on a page's own request: on the server's busy disk one took 9 minutes,
    /// and the overview poll that happened to be first after a write waited all of it (24 Dec 2026).
    /// </summary>
    public class BackgroundCountTests : IDisposable
    {
        private readonly TempDir dir = new();
        private readonly AssetLibrary library;

        public BackgroundCountTests()
        {
            library = new AssetLibrary(dir.Path)
            {
                ColdWait = TimeSpan.FromSeconds(30), CachedWait = TimeSpan.FromSeconds(30), MinCountGap = TimeSpan.Zero,
            };
            library.Open();
        }

        public void Dispose()
        {
            library.Dispose();
            TestSqlitePools.ClearUnder(dir.Path);
            dir.Dispose();
        }

        private void Find(long id) =>
            library.UpsertDiscovered(new[] { new CreatorStoreAsset { AssetId = id, Name = "crate " + id, AssetTypeId = 10, Triangles = 900 } }, "crate", 0, DateTime.UtcNow);

        private void Sql(string sql)
        {
            using var conn = new SqliteConnection($"Data Source={Path.Combine(dir.Path, "library.db")};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        [Fact]
        public void ReadersOfABlockedCount_GetTheLastFigures_WithinTheirLimit()
        {
            Find(1);
            Assert.Equal(1, library.Stats().Total);
            library.CachedWait = TimeSpan.FromMilliseconds(100);
            library.HoldCountsFor(() =>
            {
                Find(2);
                var timer = Stopwatch.StartNew();
                var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() => library.Stats())).ToArray();
                Assert.True(Task.WaitAll(readers, TimeSpan.FromSeconds(20)), "a page waited for the count");
                Assert.All(readers, r => Assert.Equal((1L, false), (r.Result.Total, r.Result.Counting)));
            });
            library.CachedWait = TimeSpan.FromSeconds(30);
            Assert.Equal(2, library.Stats().Total);
        }

        [Fact]
        public void PagesDoNotCountAgainRightAfterACount_ButBackgroundWorkDoes()
        {
            library.MinCountGap = TimeSpan.FromHours(1);
            Find(1);
            Assert.Equal(1, library.Stats().Total); // nothing to show yet, so the gap does not matter
            Find(2);
            Assert.Equal(1, library.Stats().Total);
            Assert.Equal(2, library.CurrentStats().Total);
            Assert.Equal(2, library.Stats().Total);
            Find(3);
            library.MinCountGap = TimeSpan.Zero; // the gap is over
            Assert.Equal(3, library.Stats().Total);
        }

        [Fact]
        public void AFailedCount_KeepsTheOldFigures_AndTheNextReaderTriesAgain()
        {
            var failures = new List<Exception>();
            library.CountFailed = ex => { lock (failures) failures.Add(ex); };
            Find(1);
            Assert.Equal(1, library.Stats().Total);
            Find(2);
            Sql("ALTER TABLE assets RENAME TO assets_away");
            Assert.Equal(1, library.Stats().Total);
            lock (failures) Assert.IsType<SqliteException>(Assert.Single(failures));
            Sql("ALTER TABLE assets_away RENAME TO assets");
            Assert.Equal(2, library.Stats().Total);
        }

        [Fact]
        public void AFailedFirstCount_IsAnError_NotEmptyFigures()
        {
            Sql("ALTER TABLE assets RENAME TO assets_away");
            Assert.Throws<SqliteException>(() => library.Stats());
            Sql("ALTER TABLE assets_away RENAME TO assets");
            Assert.Equal(0, library.Stats().Total);
        }

        [Fact]
        public async Task WhileTheFileIsReadAhead_PagesSayCounting_AndBackgroundWorkCountsForItself()
        {
            Find(1);
            library.ColdWait = TimeSpan.FromMilliseconds(100);
            using var release = new ManualResetEventSlim();
            var warm = library.WarmStatsAfter(() => release.Wait(TimeSpan.FromSeconds(60)));
            try
            {
                Assert.True(library.Stats().Counting); // it waits for the start-up's count and starts none beside it
                Assert.True(library.Stats().Counting);
                Assert.Equal(1, library.CurrentStats().Total);
                Assert.Equal(1, library.Stats().Total);
            }
            finally { release.Set(); }
            Assert.Null(await warm.WaitAsync(TimeSpan.FromSeconds(30)));
        }

        [Fact]
        public async Task AReadAheadThatFails_StillLeadsToCounts()
        {
            Exception? heard = null;
            library.CountFailed = ex => heard = ex;
            Find(1);
            Assert.Null(await library.WarmStatsAfter(() => throw new IOException("the disk")).WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.IsType<IOException>(heard);
            Assert.Equal((1L, false), (library.Stats().Total, library.Stats().Counting));
        }
    }
}
