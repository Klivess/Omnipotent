using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniBlox.Assets;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Pipeline;
using Omnipotent.Services.OmniBlox.Roblox;
using Xunit.Abstractions;

namespace Omnipotent.Tests.OmniBlox
{
    /// <summary>
    /// The dashboard's reads of the Asset Library, at the live library's size and mix (13 Nov 2026: 43,677 models —
    /// 23,596 labelled, 14,324 rejected, 4,740 previewed, 1,017 failed).
    ///
    /// Live: the Assets page's default view (/omniblox/assets?limit=60) timed out at 60 s on the server, and its
    /// worst load took 79 minutes; the studio overview's first poll after a start waited 4 to 19 minutes on the
    /// library lock; and the harvester, switched on, had added nothing for 9 days because 4,740 previewed models it
    /// will never download counted as its backlog.
    /// </summary>
    public sealed class AssetLibraryCostTests : IClassFixture<AssetLibraryCostTests.LiveSizedLibrary>
    {
        private readonly LiveSizedLibrary fixture;
        private readonly ITestOutputHelper output;

        public AssetLibraryCostTests(LiveSizedLibrary fixture, ITestOutputHelper output)
        {
            this.fixture = fixture;
            this.output = output;
        }

        /// <summary>A library shaped like the live one, built once for the class (rows written straight to SQLite).</summary>
        public sealed class LiveSizedLibrary : IDisposable
        {
            public const int Labeled = 23_596, Rejected = 14_324, Previewed = 4_740, Failed = 1_017;
            public const int Total = Labeled + Rejected + Previewed + Failed;
            /// <summary>Of the previewed rows, how many the download step can take (the live library had none left).</summary>
            public const int DownloadablePreviewed = 0;

            private readonly TempDir dir = new();
            public string Directory => dir.Path;
            public AssetLibrary Library { get; }

            public LiveSizedLibrary()
            {
                var library = new AssetLibrary(dir.Path);
                library.Open();
                library.Dispose();
                Fill(Path.Combine(dir.Path, "library.db"));
                Library = new AssetLibrary(dir.Path) { ColdWait = TimeSpan.FromSeconds(60) };
                Library.Open();
            }

            public void Dispose()
            {
                Library.Dispose();
                TestSqlitePools.ClearUnder(dir.Path);
                dir.Dispose();
            }

            private static void Fill(string file)
            {
                using var conn = new SqliteConnection($"Data Source={file}");
                conn.Open();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT INTO assets (asset_id, name, description, status, attempts, placeable, triangles, script_count, has_scripts,
  measurements, label, category, quality, discovered_utc, analyzed_utc, labeled_utc)
VALUES ($id, $name, $desc, $status, $attempts, $placeable, $tri, $scripts, $hasScripts, $m, $label, $cat, $q, $disc, $an, $lab)";
                var p = new Dictionary<string, SqliteParameter>();
                foreach (string name in new[] { "$id", "$name", "$desc", "$status", "$attempts", "$placeable", "$tri", "$scripts", "$hasScripts", "$m", "$label", "$cat", "$q", "$disc", "$an", "$lab" })
                    p[name] = cmd.Parameters.Add(name, SqliteType.Text);
                // A measured model's JSON columns are a few KB (class counts, colours, materials, the label): the
                // part of each row a full scan has to read.
                string measurements = "{\"SizeX\":12.5,\"SizeY\":18.2,\"SizeZ\":11.9,\"ClassCounts\":{" + string.Join(",", Enumerable.Range(0, 60).Select(i => $"\"Class{i}\":{i}")) + "},\"Colors\":[" +
                    string.Join(",", Enumerable.Range(0, 8).Select(i => $"{{\"Hex\":\"#a{i}b{i}c{i}\",\"Name\":\"Colour {i}\",\"Share\":0.1}}")) + "]}";
                string label = "{\"What\":\"a low-poly pine tree\",\"Category\":\"nature\",\"Description\":\"" + new string('x', 600) + "\",\"Themes\":[\"forest\",\"snow\"],\"Quality\":7}";
                var start = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
                int id = 0;
                void Add(int count, string status, Func<int, (int Attempts, long Triangles, int Scripts)> shape)
                {
                    for (int i = 0; i < count; i++, id++)
                    {
                        var (attempts, triangles, scripts) = shape(i);
                        var found = start.AddMinutes(id);
                        p["$id"].Value = 100_000 + id;
                        p["$name"].Value = $"Model {id}";
                        p["$desc"].Value = "A free model from the Creator Store, " + new string('y', 160);
                        p["$status"].Value = status;
                        p["$attempts"].Value = attempts;
                        p["$placeable"].Value = status is "labeled" or "failed" ? 1 : 0;
                        p["$tri"].Value = triangles;
                        p["$scripts"].Value = scripts;
                        p["$hasScripts"].Value = scripts > 0 ? 1 : 0;
                        p["$m"].Value = status == "previewed" ? DBNull.Value : measurements;
                        p["$label"].Value = status == "labeled" ? label : DBNull.Value;
                        p["$cat"].Value = status == "labeled" ? (i % 3 == 0 ? "nature" : i % 3 == 1 ? "prop" : "structure") : "";
                        p["$q"].Value = status == "labeled" ? 5 + i % 5 : 0;
                        p["$disc"].Value = found.ToString("o");
                        p["$an"].Value = status == "previewed" ? DBNull.Value : found.AddMinutes(5).ToString("o");
                        p["$lab"].Value = status == "labeled" ? found.AddMinutes(9).ToString("o") : DBNull.Value;
                        cmd.ExecuteNonQuery();
                    }
                }
                Add(Labeled, "labeled", _ => (1, 4_000, 0));
                Add(Rejected, "rejected", _ => (1, 200_000, 20));
                Add(Failed, "failed", _ => (1, 2_000, 1));
                // What the live sample showed: about half over 120k triangles, the rest scripted past the limit or tried three times.
                Add(Previewed, "previewed", i => i % 2 == 0 ? (0, 150_000, 2) : i % 3 == 0 ? (0, 5_000, 13) : (0, 6_000, 14));
                tx.Commit();
            }
        }

        [Fact]
        public void NewestFirst_WalksAnIndex_InsteadOfSortingEveryRow()
        {
            foreach (string? status in new[] { null, AssetStatus.Previewed, AssetStatus.Labeled })
            {
                string plan = fixture.Library.ExplainRecent(status);
                output.WriteLine($"{status ?? "all"}: {plan}");
                Assert.Contains(status == null ? "ix_assets_recency" : "ix_assets_status_recency", plan);
                Assert.DoesNotContain("TEMP B-TREE", plan);
            }
        }

        [Fact]
        public void WithoutTheIndexes_TheSameReadSortsTheWholeTable()
        {
            // The live failure, on the same data: drop the indexes Open adds and the plan is a scan plus a sort.
            using var dir = new TempDir();
            File.Copy(Path.Combine(fixture.Directory, "library.db"), Path.Combine(dir.Path, "library.db"));
            using (var conn = new SqliteConnection($"Data Source={Path.Combine(dir.Path, "library.db")};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DROP INDEX ix_assets_recency; DROP INDEX ix_assets_status_recency; DROP INDEX ix_assets_counts;";
                cmd.ExecuteNonQuery();
                cmd.CommandText = "EXPLAIN QUERY PLAN SELECT * FROM assets ORDER BY COALESCE(labeled_utc, analyzed_utc, discovered_utc) DESC LIMIT 60";
                var lines = new List<string>();
                using (var r = cmd.ExecuteReader()) while (r.Read()) lines.Add(r.GetString(r.FieldCount - 1));
                string plan = string.Join(" | ", lines);
                output.WriteLine("before: " + plan);
                Assert.Contains("SCAN assets", plan);
                Assert.Contains("TEMP B-TREE FOR ORDER BY", plan);

                var timer = Stopwatch.StartNew();
                cmd.CommandText = "SELECT * FROM assets ORDER BY COALESCE(labeled_utc, analyzed_utc, discovered_utc) DESC LIMIT 60";
                int rows = 0;
                using (var r = cmd.ExecuteReader()) while (r.Read()) rows++;
                output.WriteLine($"before: {rows} rows in {timer.ElapsedMilliseconds} ms (warm cache, idle machine)");
            }

            // Opening it again builds them, once, and says so.
            var library = new AssetLibrary(dir.Path);
            try
            {
                library.Open();
                Assert.NotNull(library.OpenNote);
                Assert.Contains("ix_assets_recency", library.OpenNote);
                output.WriteLine(library.OpenNote);
                var timer = Stopwatch.StartNew();
                var newest = library.Recent(null, 60);
                output.WriteLine($"after: {newest.Count} rows in {timer.ElapsedMilliseconds} ms");
                Assert.Equal(60, newest.Count);
                Assert.Equal(AssetStatus.Previewed, newest[0].Status); // the last rows written were found last
            }
            finally { library.Dispose(); }
            var again = new AssetLibrary(dir.Path);
            try { again.Open(); Assert.Null(again.OpenNote); }
            finally { again.Dispose(); TestSqlitePools.ClearUnder(dir.Path); }
        }

        [Fact]
        public void NewestFirst_StillReturnsNewestFirst_AndPages()
        {
            var first = fixture.Library.Recent(AssetStatus.Labeled, 60);
            var second = fixture.Library.Recent(AssetStatus.Labeled, 60, 60);
            Assert.Equal(60, first.Count);
            Assert.Equal(60, second.Count);
            var all = first.Concat(second).Select(r => r.LabeledUtc!.Value).ToList();
            Assert.Equal(all.OrderByDescending(t => t), all);
            Assert.Empty(first.Select(r => r.AssetId).Intersect(second.Select(r => r.AssetId)));
        }

        [Fact]
        public void TheOverviewCounts_AreReadFromIndexesOnly()
        {
            string plans = fixture.Library.ExplainStats();
            output.WriteLine(plans);
            foreach (string line in plans.Split('\n').Where(l => l.Contains("assets")))
                Assert.Contains("INDEX", line);
            Assert.Contains("COVERING INDEX ix_assets_downloadable", plans);
            var stats = fixture.Library.Stats();
            Assert.False(stats.Counting);
            Assert.Equal(LiveSizedLibrary.Total, stats.Total);
            Assert.Equal(LiveSizedLibrary.Previewed, stats.ByStatus[AssetStatus.Previewed]);
            Assert.Equal(LiveSizedLibrary.DownloadablePreviewed, stats.Downloadable);
            Assert.NotNull(stats.NewestUtc);
        }

        [Fact]
        public void ACountsReader_NeverWaitsLongOnAnothersCount()
        {
            // A fresh library has no cached counts: its first reader used to wait as long as the count took.
            using var dir = new TempDir();
            var library = new AssetLibrary(dir.Path);
            try
            {
                library.Open();
                using var holding = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var holder = Task.Run(() => library.HoldCountsFor(() => { holding.Set(); release.Wait(TimeSpan.FromSeconds(30)); }));
                Assert.True(holding.Wait(TimeSpan.FromSeconds(10)));

                var timer = Stopwatch.StartNew();
                var stats = library.Stats();
                timer.Stop();
                release.Set();
                holder.Wait(TimeSpan.FromSeconds(10));

                Assert.True(stats.Counting);
                Assert.True(timer.Elapsed < AssetLibrary.StatsWaitCold + TimeSpan.FromSeconds(3), $"waited {timer.Elapsed}");
                // Once that count is over the real ones come back.
                library.ColdWait = TimeSpan.FromSeconds(30);
                Assert.False(library.Stats().Counting);
            }
            finally { library.Dispose(); TestSqlitePools.ClearUnder(dir.Path); }
        }

        private static CreatorStoreAsset Found(long id, long triangles = 900) => new() { AssetId = id, Name = "crate " + id, AssetTypeId = 10, Triangles = triangles };

        [Fact]
        public void TheCounts_DoNotNeedTheLibraryLock_AndShowEveryWriteAtOnce()
        {
            using var dir = new TempDir();
            var library = new AssetLibrary(dir.Path);
            try
            {
                Assert.Throws<InvalidOperationException>(() => library.Stats());
                library.Open();
                // Tests write and then read: no gap between counts, and long enough to wait for one on a busy machine.
                library.ColdWait = library.CachedWait = TimeSpan.FromSeconds(30);
                library.MinCountGap = TimeSpan.Zero;
                Assert.Equal(0, library.Stats().Total);
                for (int i = 1; i <= 10; i++)
                {
                    library.UpsertDiscovered(new[] { Found(i) }, "crate", 0, DateTime.UtcNow);
                    Assert.Equal(((long)i, 1L), (library.Stats().Total, library.Stats().Downloadable));
                    library.SaveThumbnail(i, new byte[] { 137, 80, 78, 71 });
                    Assert.Equal(1, library.Stats().ByStatus[AssetStatus.Previewed]);
                    library.MarkRejected(i, "a test");
                    Assert.Equal(i, library.Stats().ByStatus[AssetStatus.Rejected]);
                    Assert.Equal(0, library.Stats().Downloadable);
                }
                library.SaveLabel(1, new AssetLabel { What = "a crate", Category = "prop", Style = "low-poly", Quality = 7 }, DateTime.UtcNow, AssetLabeler.ScaleVersion);
                Assert.Equal(new CategoryCount("prop", 1), Assert.Single(library.Stats().TopCategories));

                // A stale copy, and something long holding the library: the counts are still made.
                library.UpsertDiscovered(new[] { Found(11) }, "crate", 0, DateTime.UtcNow);
                using var holding = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var holder = Task.Run(() => library.HoldLockFor(() => { holding.Set(); release.Wait(TimeSpan.FromSeconds(60)); }));
                Assert.True(holding.Wait(TimeSpan.FromSeconds(10)));
                try
                {
                    var read = Task.Run(() => library.Stats());
                    Assert.True(read.Wait(TimeSpan.FromSeconds(30)), "the counts waited for the library's lock");
                    Assert.Equal(11, read.Result.Total);
                }
                finally
                {
                    release.Set();
                    holder.Wait(TimeSpan.FromSeconds(10));
                }
            }
            finally { library.Dispose(); TestSqlitePools.ClearUnder(dir.Path); }

            // After a restart they are counted from the file.
            using var again = new AssetLibrary(dir.Path);
            again.Open();
            again.WarmStats();
            Assert.Equal((11L, 1L), (again.Stats().Total, again.Stats().Downloadable));
        }

        [Fact]
        public void AWrite_DoesNotWaitForACount_AndTheLastCountsAreShownMeanwhile()
        {
            using var dir = new TempDir();
            var library = new AssetLibrary(dir.Path);
            try
            {
                library.Open();
                library.ColdWait = TimeSpan.FromSeconds(30);
                library.MinCountGap = TimeSpan.Zero;
                library.UpsertDiscovered(new[] { Found(1) }, "crate", 0, DateTime.UtcNow);
                Assert.Equal(1, library.Stats().Total);
                library.HoldCountsFor(() =>
                {
                    var others = Task.Run(() =>
                    {
                        library.UpsertDiscovered(new[] { Found(2) }, "crate", 0, DateTime.UtcNow);
                        return library.Stats();
                    });
                    Assert.True(others.Wait(TimeSpan.FromSeconds(30)), "a write or a reader waited for the count");
                    Assert.Equal(1, others.Result.Total);
                });
                library.CachedWait = TimeSpan.FromSeconds(30);
                Assert.Equal(2, library.Stats().Total);
            }
            finally { library.Dispose(); TestSqlitePools.ClearUnder(dir.Path); }
        }

        [Fact]
        public void BackgroundWork_WaitsForACountInProgress_AndSeesItsOwnLastWrite()
        {
            using var dir = new TempDir();
            var library = new AssetLibrary(dir.Path);
            try
            {
                library.Open();
                library.UpsertDiscovered(new[] { Found(1) }, "crate", 0, DateTime.UtcNow);
                Assert.Equal(1, library.CurrentStats().Total);
                Task<LibraryStats>? current = null;
                library.HoldCountsFor(() =>
                {
                    library.UpsertDiscovered(new[] { Found(2) }, "crate", 0, DateTime.UtcNow);
                    current = Task.Run(() => library.CurrentStats());
                    Assert.False(current.Wait(TimeSpan.FromMilliseconds(500)), "it was given counts from before the write");
                });
                Assert.True(current!.Wait(TimeSpan.FromSeconds(30)));
                Assert.False(current.Result.Counting);
                Assert.Equal((2L, 2L), (current.Result.Total, current.Result.Downloadable));

                // It never needs the library's lock, so a writer cannot be waiting for it while it waits for the writer.
                library.MarkRejected(2, "a test");
                using var holding = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var holder = Task.Run(() => library.HoldLockFor(() => { holding.Set(); release.Wait(TimeSpan.FromSeconds(60)); }));
                Assert.True(holding.Wait(TimeSpan.FromSeconds(10)));
                try
                {
                    current = Task.Run(() => library.CurrentStats());
                    Assert.True(current.Wait(TimeSpan.FromSeconds(30)), "the counts waited for the library's lock");
                    Assert.Equal(1, current.Result.Downloadable);
                }
                finally
                {
                    release.Set();
                    holder.Wait(TimeSpan.FromSeconds(10));
                }
            }
            finally { library.Dispose(); TestSqlitePools.ClearUnder(dir.Path); }
        }

        [Fact]
        public async Task Discovery_GoesByTheHarvestersLastWrite_WhileAnotherCountRuns()
        {
            using var h = new StudioHarness(apiKey: false);
            var library = h.Ctx.Library;
            string file = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(library.FilesDirectory(1)))!, "library.db");
            Sql(file, $@"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {AssetHarvester.MaxBacklog})
INSERT INTO assets (asset_id, name, has_thumbnail, discovered_utc) SELECT 900000 + i, 'crate ' || i, 1, '2026-10-01T00:00:00.0000000Z' FROM n");
            Assert.Equal(AssetHarvester.MaxBacklog, library.Stats().Downloadable); // full: discovery would wait

            using var holding = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = Task.Run(() => library.HoldCountsFor(() => { holding.Set(); release.Wait(TimeSpan.FromSeconds(60)); }));
            Assert.True(holding.Wait(TimeSpan.FromSeconds(10)));
            library.MarkRejected(900001, "a test"); // one below full, which the counts at hand do not show
            var step = Task.Run(() => h.Harvester.RunOnceAsync(CancellationToken.None));
            await Task.Delay(500);
            release.Set();
            var report = await step.WaitAsync(TimeSpan.FromSeconds(60));
            await holder;
            Assert.True(report.Query != null, string.Join("; ", report.Notes));
        }

        [Fact]
        public void ClosingTheLibrary_DoesNotWaitForACount_AndWhoWaitedIsToldItIsClosed()
        {
            using var dir = new TempDir();
            var library = new AssetLibrary(dir.Path);
            library.Open();
            Task<LibraryStats>? waiting = null;
            library.HoldCountsFor(() =>
            {
                waiting = Task.Run(() => library.CurrentStats());
                Assert.False(waiting.Wait(TimeSpan.FromMilliseconds(300)));
                Assert.True(Task.Run(library.Dispose).Wait(TimeSpan.FromSeconds(30)), "closing waited for a count");
            });
            var told = Assert.Throws<AggregateException>(() => waiting!.Wait(TimeSpan.FromSeconds(30)));
            Assert.IsType<InvalidOperationException>(told.InnerException);
            File.Delete(Path.Combine(dir.Path, "library.db")); // nothing of it keeps the file open
        }

        /// <summary>Runs a statement straight on a library's file and returns the first column of its rows.</summary>
        private static List<long> Sql(string file, string sql)
        {
            using var conn = new SqliteConnection($"Data Source={file};Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            var values = new List<long>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) values.Add(r.GetInt64(0));
            return values;
        }

        [Fact]
        public void CountsMadeWhileModelsAreWritten_AgreeWithThemselves_AndEndUpRight()
        {
            using var dir = new TempDir();
            var library = new AssetLibrary(dir.Path);
            try
            {
                library.Open();
                // Tests write and then read: no gap between counts, and long enough to wait for one on a busy machine.
                library.ColdWait = library.CachedWait = TimeSpan.FromSeconds(30);
                library.MinCountGap = TimeSpan.Zero;
                const int models = 200;
                var writer = Task.Run(() =>
                {
                    for (int i = 1; i <= models; i++)
                    {
                        library.UpsertDiscovered(new[] { Found(i) }, "crate", 0, DateTime.UtcNow);
                        if (i % 2 == 0) library.MarkRejected(i, "a test");
                    }
                });
                var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
                {
                    while (!writer.IsCompleted)
                    {
                        var stats = library.Stats();
                        if (stats.Counting) continue;
                        Assert.Equal(stats.Total, stats.ByStatus.Values.Sum());
                        Assert.Equal(stats.ByStatus.GetValueOrDefault(AssetStatus.Discovered), stats.Downloadable);
                    }
                })).ToArray();
                Assert.True(Task.WaitAll(readers.Append(writer).ToArray(), TimeSpan.FromSeconds(60)));
                var final = library.Stats();
                Assert.Equal(((long)models, models / 2L), (final.Total, final.Downloadable));
            }
            finally { library.Dispose(); TestSqlitePools.ClearUnder(dir.Path); }
        }

        [Fact]
        public void ModelsThatRankTheSame_ComeForDownloadInTheOrderTheyDidBefore()
        {
            using var dir = new TempDir();
            var library = new AssetLibrary(dir.Path);
            try
            {
                library.Open();
                // By asset id, whatever their triangles and tries (which ix_assets_downloadable sorts by).
                library.UpsertDiscovered(new[] { Found(1, 900), Found(2, 100), Found(3, 500), Found(4, 200) }, "crate", 0, DateTime.UtcNow);
                library.MarkFailed(1, "x");
                Assert.Equal(new long[] { 1, 2, 3, 4 }, library.NextForDownload(10).Select(r => r.AssetId));
            }
            finally { library.Dispose(); TestSqlitePools.ClearUnder(dir.Path); }
        }

        private const string IndexCount = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'ix_assets_downloadable'";

        /// <summary>A library as the server's is before its first start with the download index: 3,000 models, many of the same rank.</summary>
        private static string OlderLibrary(string directory)
        {
            using (var library = new AssetLibrary(directory)) library.Open();
            string file = Path.Combine(directory, "library.db");
            Sql(file, @"DROP INDEX ix_assets_downloadable;
WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 3000)
INSERT INTO assets (asset_id, name, status, attempts, placeable, category, triangles, script_count, priority, discovered_utc)
SELECT 1000 + (i * 7919) % 3001, 'crate ' || i, CASE i % 3 WHEN 0 THEN 'discovered' WHEN 1 THEN 'previewed' ELSE 'labeled' END,
  CASE WHEN i % 3 = 2 THEN 0 ELSE i % 5 END, i % 2, CASE i % 4 WHEN 0 THEN 'prop' ELSE '' END, (i * 37) % 200000, i % 15, i % 2, '2026-10-01T00:00:00.0000000Z' FROM n");
            return file;
        }

        [Fact]
        public void AnOlderLibrary_IsRightWithoutTheDownloadIndex_WhileItIsGivenUp_AndOnceItIsBuilt()
        {
            using var dir = new TempDir();
            string file = OlderLibrary(dir.Path);
            // The download list as it was asked for before the index: no index named, and SQLite free to choose.
            var order = Sql(file, $@"SELECT asset_id, * FROM assets WHERE {AssetLibrary.DownloadableWhere}
ORDER BY priority DESC, (CASE WHEN has_scripts = 0 THEN 2 ELSE 0 END) + creator_verified + (CASE WHEN up_percent >= 80 AND up_votes >= 5 THEN 1 ELSE 0 END) DESC, up_votes DESC LIMIT 60");
            long downloadable = Sql(file, $"SELECT COUNT(*) FROM assets NOT INDEXED WHERE {AssetLibrary.DownloadableWhere}").Single();
            var labelled = new Queue<long>(Sql(file, "SELECT asset_id FROM assets WHERE status = 'labeled'"));
            Assert.Equal(60, order.Count);
            Assert.True(downloadable > 60);

            var library = new AssetLibrary(dir.Path);
            void SameAnswers()
            {
                library.MarkFailed(labelled.Dequeue(), "a test"); // the counts are made again; none of them changes
                Assert.Equal((3000L, downloadable), (library.CurrentStats().Total, library.CurrentStats().Downloadable));
                Assert.Equal(order, library.NextForDownload(60).Select(r => r.AssetId));
            }
            try
            {
                library.Open();
                Assert.Null(library.OpenNote); // opening did not build it
                Assert.Equal(0, Sql(file, IndexCount).Single());
                SameAnswers();

                // Out of time in either half, it is left for later and the library goes on.
                var minute = TimeSpan.FromMinutes(1);
                Assert.Contains("next start", library.BuildDownloadableIndex(TimeSpan.Zero, minute));
                Assert.Contains("next start", library.BuildDownloadableIndex(minute, TimeSpan.Zero));
                Assert.Equal(0, Sql(file, IndexCount).Single());
                SameAnswers();

                Assert.StartsWith("built ix_assets_downloadable", library.BuildDownloadableIndex());
                Assert.Contains("COVERING INDEX ix_assets_downloadable", library.ExplainStats());
                SameAnswers();
                Assert.Null(library.BuildDownloadableIndex());
            }
            finally { library.Dispose(); }

            library = new AssetLibrary(dir.Path);
            try
            {
                library.Open();
                Assert.Null(library.OpenNote);
                Assert.Null(library.BuildDownloadableIndex());
                SameAnswers();
            }
            finally { library.Dispose(); TestSqlitePools.ClearUnder(dir.Path); }
        }

        [Fact]
        public void ClosingTheLibrary_StopsTheIndexBuild()
        {
            using var dir = new TempDir();
            string file = OlderLibrary(dir.Path);
            var library = new AssetLibrary(dir.Path);
            library.Open();
            Task<string?>? build = null;
            Task? close = null;
            library.HoldLockFor(() =>
            {
                build = Task.Run(() => library.BuildDownloadableIndex()); // gets as far as the library's lock
                Assert.False(build.Wait(TimeSpan.FromMilliseconds(300)));
                close = Task.Run(library.Dispose);
                Assert.True(SpinWait.SpinUntil(() => library.IsClosing, TimeSpan.FromSeconds(10)));
            });
            Assert.True(Task.WaitAll(new[] { build!, close! }, TimeSpan.FromSeconds(30)));
            Assert.Null(build!.Result);
            Assert.Equal(0, Sql(file, IndexCount).Single());
            TestSqlitePools.ClearUnder(dir.Path);
        }

        [Fact]
        public void LookupsAndLists_NeverWaitForWhateverHoldsTheLibrary()
        {
            // 23 Dec 2026: playtests hung on "Sending the newest build…" and worlds never drew. A compile looks up every
            // model it places, and each lookup stood in line for the library's one lock behind scans of the whole table.
            var library = fixture.Library;
            long id = library.Recent(AssetStatus.Labeled, 1).Single().AssetId;
            using var holding = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = Task.Run(() => library.HoldLockFor(() => { holding.Set(); release.Wait(TimeSpan.FromSeconds(60)); }));
            Assert.True(holding.Wait(TimeSpan.FromSeconds(10)));
            try
            {
                var reads = Task.Run(() =>
                {
                    Assert.Equal(id, library.Get(id)!.AssetId);
                    Assert.Equal(5, library.Recent(null, 5).Count);
                    Assert.NotEmpty(library.Search(new AssetSearchQuery { Text = "", PlaceableOnly = true, Limit = 3 }));
                    library.Coverage("tree");
                    library.NextForDownload(4);
                    library.NextForLabel(4);
                    library.NextForRelabel(4, AssetLabeler.ScaleVersion);
                    library.NeedingThumbnails(4);
                    library.ReferenceCandidates(4);
                    Assert.Equal(LiveSizedLibrary.Labeled, library.Labeled().Count);
                });
                Assert.True(reads.Wait(TimeSpan.FromSeconds(45)), "a read waited for the library's lock");
            }
            finally
            {
                release.Set();
                holder.Wait(TimeSpan.FromSeconds(10));
            }
        }

        [Fact]
        public void AReadSeesWhatWasJustWritten_AndAClosedLibrarySaysSo()
        {
            using var dir = new TempDir();
            var library = new AssetLibrary(dir.Path);
            Assert.Throws<InvalidOperationException>(() => library.Get(1));
            library.Open();
            for (int i = 1; i <= 20; i++)
            {
                library.UpsertDiscovered(new[] { new CreatorStoreAsset { AssetId = i, Name = "crate " + i, AssetTypeId = 10, Triangles = 900 } }, "crate", 0, DateTime.UtcNow);
                Assert.Equal("crate " + i, library.Get(i)!.Name);
                library.MarkRejected(i, "a test");
                Assert.Equal(AssetStatus.Rejected, library.Get(i)!.Status);
            }
            library.Dispose();
            Assert.Throws<InvalidOperationException>(() => library.Get(1));
            // Nothing of it keeps the file open.
            File.Delete(Path.Combine(dir.Path, "library.db"));
        }

        [Fact]
        public void PreviewedModelsItWillNeverDownload_DoNotStopDiscovery()
        {
            // Live 13 Nov: 4,740 previewed, none downloadable, so discovery had waited since 4 Nov with nothing else to do.
            var stats = fixture.Library.Stats();
            long oldBacklog = stats.ByStatus.GetValueOrDefault(AssetStatus.Discovered) + stats.ByStatus.GetValueOrDefault(AssetStatus.Previewed);
            var h = new HarvesterState();
            var now = new DateTime(2026, 11, 13, 14, 0, 0, DateTimeKind.Utc);
            Assert.Null(AssetHarvester.PickQuery(h, oldBacklog, now).Query);
            Assert.NotNull(AssetHarvester.PickQuery(h, AssetHarvester.Backlog(stats), now).Query);
            // A backlog the download step can work through still holds discovery back.
            Assert.Null(AssetHarvester.PickQuery(h, AssetHarvester.Backlog(new LibraryStats { Downloadable = AssetHarvester.MaxBacklog }), now).Query);
            Assert.Empty(fixture.Library.NextForDownload(4));
        }

        [Fact]
        public void TheDownloadableCount_MatchesWhatTheDownloadStepTakes()
        {
            using var dir = new TempDir();
            var library = new AssetLibrary(dir.Path);
            try
            {
                library.Open();
                var found = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
                library.UpsertDiscovered(new[]
                {
                    new CreatorStoreAsset { AssetId = 1, Name = "light crate", AssetTypeId = 10, Triangles = 900 },
                    new CreatorStoreAsset { AssetId = 2, Name = "huge castle", AssetTypeId = 10, Triangles = 400_000 },
                    new CreatorStoreAsset { AssetId = 3, Name = "lamp", AssetTypeId = 10, Triangles = 300 },
                }, "test", 0, found);
                library.MarkFailed(3, "x");
                library.MarkFailed(3, "x");
                library.MarkFailed(3, "x");
                var stats = library.CurrentStats();
                var taken = library.NextForDownload(50).Select(r => r.AssetId).ToList();
                Assert.Equal(taken.Count, stats.Downloadable);
                Assert.Equal(new long[] { 1 }, taken);
            }
            finally { library.Dispose(); TestSqlitePools.ClearUnder(dir.Path); }
        }

        [Fact]
        public void TheWorldCatalog_IsInvalidatedByLabels_NotByTheHarvestersOtherWrites()
        {
            using var dir = new TempDir();
            var library = new AssetLibrary(dir.Path);
            try
            {
                library.Open();
                library.UpsertDiscovered(new[] { new CreatorStoreAsset { AssetId = 7, Name = "oak", AssetTypeId = 10, Triangles = 900 } }, "tree", 0, DateTime.UtcNow);
                long before = library.CatalogVersion;
                long countsBefore = library.Version;
                library.SaveThumbnail(7, new byte[] { 137, 80, 78, 71 });
                library.MarkFailed(7, "download timed out");
                Assert.True(library.Version > countsBefore);       // the counts moved
                Assert.Equal(before, library.CatalogVersion);       // the catalog did not
                library.SaveLabel(7, new AssetLabel { What = "an oak", Category = "nature", Style = "low-poly", Quality = 7 }, DateTime.UtcNow, AssetLabeler.ScaleVersion);
                Assert.True(library.CatalogVersion > before);
            }
            finally { library.Dispose(); TestSqlitePools.ClearUnder(dir.Path); }
        }

        [Fact]
        public void SingleLookups_GiveWhatTheWholeCatalogGives()
        {
            var rows = fixture.Library.Labeled();
            var catalog = Omnipotent.Services.OmniBlox.Build.WorldGen.AssetCatalog.FromRecords(rows);
            using var h = new StudioHarness();
            var ctx = new StudioContext
            {
                Store = h.Ctx.Store, Library = fixture.Library, Public = h.Ctx.Public, Cloud = h.Ctx.Cloud, Llm = h.Ctx.Llm, Runner = h.Ctx.Runner,
                Playbook = h.Ctx.Playbook, Telemetry = h.Ctx.Telemetry, Analytics = h.Ctx.Analytics, Marketing = h.Ctx.Marketing,
                Harvester = h.Ctx.Harvester, Web = h.Ctx.Web, Clock = h.Ctx.Clock, Log = _ => { },
            };
            var lookup = ctx.CatalogLookup(); // no catalog built yet
            var recent = fixture.Library.Recent(null, 300);
            var asked = rows.Where((_, i) => i % 97 == 0).Select(r => r.AssetId).Concat(recent.Select(r => r.AssetId)).Append(-1).Distinct().ToList();
            string Text(object? entry) => Newtonsoft.Json.JsonConvert.SerializeObject(entry);
            Assert.Contains(asked, id => catalog.Get(id) != null);
            Assert.Contains(asked, id => catalog.Get(id) == null);
            foreach (long id in asked) Assert.Equal(Text(catalog.Get(id)), Text(lookup(id)));
            ctx.Catalog();
            var fromCatalog = ctx.CatalogLookup();
            foreach (long id in asked) Assert.Equal(Text(catalog.Get(id)), Text(fromCatalog(id)));
        }

        [Fact]
        public void ReadAhead_ReadsTheWholeFile_WhileTheLibraryIsWrittenTo()
        {
            using var dir = new TempDir();
            var library = new AssetLibrary(dir.Path);
            try
            {
                Assert.Equal(0, library.ReadAhead()); // no file yet
                library.Open();
                library.UpsertDiscovered(new[] { new CreatorStoreAsset { AssetId = 7, Name = "oak", AssetTypeId = 10, Triangles = 900 } }, "tree", 0, DateTime.UtcNow);
                var reading = Task.Run(() => { long bytes = 0; for (int i = 0; i < 50; i++) bytes = library.ReadAhead(); return bytes; });
                for (int i = 8; i < 60; i++)
                    library.UpsertDiscovered(new[] { new CreatorStoreAsset { AssetId = i, Name = "oak " + i, AssetTypeId = 10, Triangles = 900 } }, "tree", 0, DateTime.UtcNow);
                Assert.True(reading.GetAwaiter().GetResult() > 0);
                Assert.Equal(new FileInfo(Path.Combine(dir.Path, "library.db")).Length, library.ReadAhead());
                Assert.Equal(53, library.CurrentStats().Total);
            }
            finally { library.Dispose(); TestSqlitePools.ClearUnder(dir.Path); }
        }

        [Fact]
        public void Prefetch_LeavesMissingModelsToTheLoad()
        {
            using var dir = new TempDir();
            var library = new AssetLibrary(dir.Path);
            try
            {
                library.Open();
                foreach (long id in new long[] { 1, 2, 3 })
                {
                    Directory.CreateDirectory(library.FilesDirectory(id));
                    File.WriteAllBytes(library.CleanModelPath(id), Omnipotent.Services.OmniBlox.Rbx.RbxXmlWriter.WriteBytes(AssetAnalysisTests.SampleTree()));
                }
                library.Prefetch(new long[] { 1, 2, 3, 4, 3 });
                Assert.NotNull(library.LoadModel(2));
                Assert.Null(library.LoadModel(4));
                File.Delete(library.CleanModelPath(1));
                Assert.Null(library.LoadModel(1)); // the file decides, not what was fetched
                library.Dispose();
                library.Prefetch(new long[] { 5, 6, 7 }); // a compile during a stop reports its own errors
            }
            finally { library.Dispose(); TestSqlitePools.ClearUnder(dir.Path); }
        }

        /// <summary>Requests the first catalog after a start makes of the disk when nothing is cached: each is a wait on a slow one.</summary>
        [Fact]
        public void Measure_FileRequestsOfTheFirstCatalog()
        {
            string db = Directory.GetFiles(fixture.Directory, "library.db", SearchOption.AllDirectories).Single();
            using var cold = new AssetLibrary(Path.GetDirectoryName(db)!);
            cold.Open();
            long before = Requests();
            cold.Labeled();
            long rows = Requests();
            cold.WarmStats();
            long counts = Requests();
            long bytes = cold.ReadAhead();
            output.WriteLine($"file {bytes / 1048576.0:0} MB; read requests: catalog {rows - before:N0}, counts {counts - rows:N0}, whole file at once {Requests() - counts:N0}");
            Assert.True(bytes > 0);
        }

        private static long Requests()
        {
            Assert.True(GetProcessIoCounters(Process.GetCurrentProcess().Handle, out var io));
            return (long)io.ReadOperations;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

        [Fact]
        public void Measure_TheWorldCatalogRebuild()
        {
            var timer = Stopwatch.StartNew();
            var rows = fixture.Library.Labeled();
            long read = timer.ElapsedMilliseconds;
            var catalog = Omnipotent.Services.OmniBlox.Build.WorldGen.AssetCatalog.FromRecords(rows);
            output.WriteLine($"Labeled(): {rows.Count} rows in {read} ms; catalog built in {timer.ElapsedMilliseconds - read} ms more");
            Assert.Equal(LiveSizedLibrary.Labeled, rows.Count);
            Assert.NotNull(catalog);
        }
    }
}
