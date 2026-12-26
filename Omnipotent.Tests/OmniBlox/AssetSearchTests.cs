using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniBlox.Assets;
using Omnipotent.Services.OmniBlox.Roblox;
using Xunit.Abstractions;

namespace Omnipotent.Tests.OmniBlox
{
    /// <summary>The model search ranks from memory; the database's own ranking, used until that is loaded, is what it must equal.</summary>
    public sealed class AssetSearchTests : IDisposable
    {
        private static readonly string[] Words = { "flower", "flowers", "box", "boxes", "wooden", "crate", "market", "hall", "ship", "round", "green", "bush", "tree", "stone", "lamp", "old", "roof", "stall", "barrel", "boat" };
        private static readonly string[] Styles = { "low poly", "realistic", "cartoon", "" };
        private readonly TempDir dir = new();
        private readonly ITestOutputHelper output;
        private readonly AssetLibrary library;

        public AssetSearchTests(ITestOutputHelper output)
        {
            this.output = output;
            library = new AssetLibrary(dir.Path);
            library.Open();
        }

        public void Dispose()
        {
            library.Dispose();
            TestSqlitePools.ClearUnder(dir.Path);
            dir.Dispose();
        }

        private static string Text(Random r, int words) => string.Join(" ", Enumerable.Range(0, words).Select(_ => Words[(int)(Words.Length * r.NextDouble() * r.NextDouble())]));

        private static CreatorStoreAsset Found(long id, Random r, int words = 12) => new() { AssetId = id, Name = Text(r, 3), Description = Text(r, words), AssetTypeId = 10 };

        private static AssetLabel Label(Random r) => new()
        {
            What = Text(r, 2), Category = "cat" + r.Next(3), Style = Styles[r.Next(Styles.Length)], Description = Text(r, 8), Quality = r.Next(0, 11),
        };

        private void Fill(int count, Random r)
        {
            library.UpsertDiscovered(Enumerable.Range(1, count).Select(i => Found(i * 7919L, r)).ToList(), "q", 1, DateTime.UtcNow);
            using var conn = new SqliteConnection($"Data Source={Path.Combine(dir.Path, "library.db")}");
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE assets SET placeable = (asset_id / 7919) % 4 <> 0, status = CASE (asset_id / 7919) % 5 WHEN 0 THEN 'rejected' ELSE 'analyzed' END, size_x = asset_id % 40, size_y = asset_id % 30, size_z = CASE WHEN asset_id % 9 = 0 THEN NULL ELSE asset_id % 50 END, times_used = asset_id % 8";
                cmd.ExecuteNonQuery();
            }
            foreach (int i in Enumerable.Range(1, count).Where(i => i % 3 == 0)) library.SaveLabel(i * 7919L, Label(r), DateTime.UtcNow, 1);
        }

        private static readonly AssetSearchQuery[] Queries =
        {
            new() { Text = "flower box" }, new() { Text = "round green bush", Limit = 50 }, new() { Text = "ship", PlaceableOnly = false, Limit = 50 },
            new() { Text = "market hall", Category = " CAT1 " }, new() { Text = "old lamp", Style = "Low" }, new() { Text = "tree", Style = "l_w%" },
            new() { Text = "stone", MinHeight = 5, MaxHeight = 12.5f }, new() { Text = "barrel boat", MaxFootprint = 20 }, new() { Text = "nothinglikeit" },
            new() { Text = "wooden crate", Category = "cat0", Style = "real", MinHeight = 2, MaxFootprint = 45, PlaceableOnly = false, Limit = 30 },
        };

        private string Everything(bool fromMemory)
        {
            library.SearchLoaded = fromMemory;
            try
            {
                return string.Join("\n", Queries.Select(q => q.Text + ": " + string.Join(" ", library.Search(q).Select(a => $"{a.AssetId}/{a.Name}/{a.Status}/{a.TimesUsed}/{a.Label?.Quality}")) + " " + library.Coverage(q.Text)));
            }
            finally { library.SearchLoaded = true; }
        }

        private void AssertSame()
        {
            string expected = Everything(false);
            Assert.Equal(expected, Everything(true));
            Assert.True(expected.Length > 2000);
        }

        [Fact]
        public void SearchesFromMemory_AreTheDatabases_AlsoAfterEveryKindOfWrite()
        {
            var r = new Random(3);
            Fill(600, r);
            Assert.Contains("600 models", library.LoadSearch());
            AssertSame();
            for (int round = 0; round < 12; round++)
            {
                long id = (1 + r.Next(600)) * 7919L;
                switch (round % 6)
                {
                    case 0: library.SaveLabel(id, Label(r), DateTime.UtcNow, 1); break;
                    case 1: library.MarkRejected(id, "no"); break;
                    case 2: for (int i = 0; i < 3; i++) library.MarkFailed(id, "x"); break;
                    case 3: library.RecordUse(id, "g", null); break;
                    case 4: library.UpsertDiscovered(new[] { Found(9_000_000 + round, r), Found(id, r), Found(9_000_000 + round, r), Found(9_100_000 + round, r) }, "q", 1, DateTime.UtcNow); break;
                    case 5: library.SaveLabel(9_000_000 + round - 1, Label(r), DateTime.UtcNow, 1); library.SaveLabel(9_000_000 + round - 1, Label(r), DateTime.UtcNow, 1); break;
                }
                AssertSame();
            }
            AssertOneTextEach();
        }

        private void AssertOneTextEach()
        {
            using var conn = new SqliteConnection($"Data Source={Path.Combine(dir.Path, "library.db")}");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT (SELECT COUNT(*) FROM assets) || ' ' || COUNT(*) || ' ' || COUNT(DISTINCT asset_id) FROM assets_fts";
            var counts = ((string)cmd.ExecuteScalar()!).Split(' ');
            Assert.Single(counts.Distinct());
            cmd.CommandText = "INSERT INTO assets_fts(assets_fts) VALUES('integrity-check')";
            cmd.ExecuteNonQuery();
        }

        [Fact]
        public void AWriteThatIsRolledBack_ChangesNoSearch_AndNoTextIsLostOrDoubled()
        {
            var r = new Random(5);
            Fill(200, r);
            library.LoadSearch();
            string before = Everything(true);
            IEnumerable<CreatorStoreAsset> Failing()
            {
                yield return Found(8_000_001, r);
                yield return Found(8_000_002, r);
                throw new IOException("the store went away");
            }
            Assert.Throws<IOException>(() => library.UpsertDiscovered(Failing(), "q", 1, DateTime.UtcNow));
            Assert.Equal(before, Everything(true));
            // The rolled-back rows' places are taken by others now.
            library.UpsertDiscovered(new[] { Found(8_000_003, r), Found(8_000_001, r) }, "q", 1, DateTime.UtcNow);
            library.SaveLabel(8_000_001, Label(r), DateTime.UtcNow, 1);
            library.SaveLabel(7919, Label(r), DateTime.UtcNow, 1);
            AssertSame();
            AssertOneTextEach();
        }

        [Fact]
        public void ChangesMadeWhileTheSearchIsLoading_AreInIt()
        {
            var r = new Random(6);
            Fill(400, r);
            using var stop = new CancellationTokenSource();
            var writer = Task.Run(() =>
            {
                var own = new Random(7);
                for (int i = 0; !stop.IsCancellationRequested || i < 40; i++)
                {
                    library.SaveLabel((1 + own.Next(400)) * 7919L, Label(own), DateTime.UtcNow, 1);
                    library.UpsertDiscovered(new[] { Found(7_000_000 + i, own) }, "q", 1, DateTime.UtcNow);
                }
            });
            library.LoadSearch();
            // Searches beside the writer: every model once, and none that is missing.
            for (int i = 0; i < 60; i++)
            {
                var ids = library.Search(Queries[i % Queries.Length]).Select(a => a.AssetId).ToList();
                Assert.Equal(ids.Count, ids.Distinct().Count());
            }
            stop.Cancel();
            writer.GetAwaiter().GetResult();
            AssertSame();
            AssertOneTextEach();
        }

        [Fact]
        public void ASearchWaitsForNoWriter_AndTheNextOneShowsWhatWasWritten()
        {
            var r = new Random(8);
            Fill(100, r);
            library.LoadSearch();
            var q = new AssetSearchQuery { Text = "ship", PlaceableOnly = false, Limit = 50 };
            long id = library.Search(q)[0].AssetId;
            library.MarkRejected(id, "no");
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = Task.Run(() => library.HoldLockFor(() => { held.Set(); release.Wait(); }));
            held.Wait();
            try
            {
                var during = Task.Run(() => library.Search(q));
                Assert.True(during.Wait(TimeSpan.FromSeconds(20)));
                Assert.Equal(AssetStatus.Rejected, during.Result.Single(a => a.AssetId == id).Status);
                Assert.DoesNotContain(id, Task.Run(() => library.Search(new AssetSearchQuery { Text = "ship", Limit = 50 })).Result.Select(a => a.AssetId));
            }
            finally { release.Set(); }
            holder.Wait();
            Assert.True(SpinWait.SpinUntil(() => library.SearchChangesWaiting == 0, TimeSpan.FromSeconds(30)));
            AssertSame();
        }

        /// <summary>
        /// A write between two steps of a search, taken into memory by another search before the first goes on. The first
        /// must answer from one moment: every row it returns passes its own filter, and it equals the database's answer
        /// from before the write or after it.
        /// </summary>
        [Theory]
        [InlineData("marks", false)]
        [InlineData("marks", true)]
        [InlineData("matching", false)]
        [InlineData("matching", true)]
        public void AWriteInTheMiddleOfASearch_IsAllInItOrNotAtAll(string step, bool alreadyWaiting)
        {
            var r = new Random(11);
            Fill(300, r);
            library.LoadSearch();
            var q = new AssetSearchQuery { Text = "ship flower box", Limit = 50 };
            string Ids(IEnumerable<AssetRecord> found) => string.Join(" ", found.Select(a => $"{a.AssetId}/{a.Status}/{a.Placeable}/{a.TimesUsed}/{a.Label?.Quality}"));
            string FromDatabase() { library.SearchLoaded = false; try { return Ids(library.Search(q)); } finally { library.SearchLoaded = true; } }
            for (int round = 0; round < 8; round++)
            {
                library.Search(q);
                if (alreadyWaiting) library.RecordUse(library.Search(q)[3].AssetId, "g", null);
                string before = FromDatabase(), after = "";
                var shown = library.Search(q).Select(a => a.AssetId).ToList();
                bool done = false;
                library.DuringSearch = at =>
                {
                    if (at != step || done) return;
                    done = true;
                    Task.Run(() =>
                    {
                        library.MarkRejected(shown[0], "no");                                                       // drops out
                        library.SaveLabel(shown[^1], new AssetLabel { What = "ship flower box", Quality = 10 }, DateTime.UtcNow, 1); // rises
                        for (int i = 0; i < 5; i++) library.RecordUse(shown[1], "g", null);                          // sinks
                        after = FromDatabase();
                        library.Search(q); // takes the changes into memory
                    }).Wait();
                };
                var during = library.Search(q);
                library.DuringSearch = null;
                Assert.True(done);
                Assert.NotEqual(before, after);
                Assert.All(during, a => Assert.True(a.Placeable && a.Status is AssetStatus.Analyzed or AssetStatus.Labeled, $"{a.AssetId} is {a.Status}"));
                Assert.Equal(step == "marks" ? after : before, Ids(during));
                Assert.Equal(after, Ids(library.Search(q)));
            }
        }

        [Fact]
        public void AModelWithTwoTexts_KeepsTheDatabaseSearch_AndItsNextLabelLeavesOne()
        {
            var r = new Random(12);
            Fill(50, r);
            using (var conn = new SqliteConnection($"Data Source={Path.Combine(dir.Path, "library.db")}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO assets_fts(asset_id, name, what, body) VALUES (7919, 'old', 'old', 'old')";
                cmd.ExecuteNonQuery();
            }
            // As after a restart: nobody has noted where this library's texts are.
            using var again = new AssetLibrary(dir.Path);
            again.Open();
            Assert.Contains("two rows", again.LoadSearch());
            Assert.False(again.SearchLoaded);
            again.SaveLabel(7919, Label(r), DateTime.UtcNow, 1);
            AssertOneTextEach();
            Assert.Contains("50 models", again.LoadSearch());
        }

        // ── cost ──

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters { public ulong Reads, Writes, Others, ReadBytes, WriteBytes, OtherBytes; }
        [DllImport("kernel32.dll")] private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        private static ulong ReadsSoFar() { GetProcessIoCounters(GetCurrentProcess(), out var c); return c.Reads; }

        /// <summary>Set OMNIBLOX_SEARCH_COST to a file to measure at the live library's size.</summary>
        [Fact]
        public void Cost()
        {
            string? file = Environment.GetEnvironmentVariable("OMNIBLOX_SEARCH_COST");
            if (file == null) return;
            var r = new Random(9);
            var vocabulary = Enumerable.Range(0, 6000).Select(i => Words[i % Words.Length][..3] + Convert.ToString(i, 8)).ToArray();
            string Prose(int n) => string.Join(" ", Enumerable.Range(0, n).Select(_ => r.Next(12) == 0 ? Words[r.Next(Words.Length)] : vocabulary[(int)(6000 * Math.Pow(r.NextDouble(), 2))]));
            using (var conn = new SqliteConnection($"Data Source={Path.Combine(dir.Path, "library.db")}"))
            {
                conn.Open();
                using var tx = conn.BeginTransaction();
                using var a = conn.CreateCommand(); a.Transaction = tx;
                a.CommandText = "INSERT INTO assets(asset_id,name,description,status,placeable,quality,category,style,size_x,size_y,size_z,measurements,label,discovered_utc) VALUES($id,$n,$d,$s,$p,$q,'nature','low poly',5,6,7,$m,'{}','2026-12-01T00:00:00Z'); INSERT INTO assets_fts(asset_id,name,what,body) VALUES($id,$n,$w,$b)";
                foreach (string n in new[] { "$id", "$n", "$d", "$s", "$p", "$q", "$m", "$w", "$b" }) a.Parameters.AddWithValue(n, "");
                for (int i = 0; i < 45_000; i++)
                {
                    a.Parameters["$id"].Value = r.NextInt64(1_000_000, 90_000_000_000); a.Parameters["$n"].Value = Prose(4); a.Parameters["$d"].Value = Prose(20);
                    a.Parameters["$s"].Value = i % 4 == 0 ? "rejected" : "labeled"; a.Parameters["$p"].Value = i % 4 == 0 ? 0 : 1; a.Parameters["$q"].Value = r.Next(1, 10);
                    a.Parameters["$m"].Value = "{\"Proportions\":\"" + new string('m', 1500) + "\"}"; a.Parameters["$w"].Value = Prose(3); a.Parameters["$b"].Value = Prose(60);
                    a.ExecuteNonQuery();
                }
                tx.Commit();
            }
            string Measure(Action work, int times)
            {
                ulong reads = ReadsSoFar(); var t = Stopwatch.StartNew();
                for (int i = 0; i < times; i++) work();
                return $"{t.Elapsed.TotalMilliseconds / times:0.0} ms, {(ReadsSoFar() - reads) / (ulong)times:N0} file reads";
            }
            var lines = new List<string> { $"library.db {new FileInfo(Path.Combine(dir.Path, "library.db")).Length / 1048576} MB, 45,000 models" };
            var qs = new[] { "flower box", "stack of wooden crates", "open market hall under an upturned ship", "round green bush" };
            long memory = GC.GetTotalMemory(true);
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (string text in qs)
                    lines.Add($"{(pass == 0 ? "database" : "memory  ")} '{text}' {library.Coverage(text).Discovered:N0} matches: {Measure(() => library.Search(new AssetSearchQuery { Text = text, Limit = 16 }), 5)}");
                var ids = library.Search(new AssetSearchQuery { Text = "ship", Limit = 10 }).Select(x => x.AssetId).ToList(); int at = 0;
                lines.Add($"{(pass == 0 ? "database" : "memory  ")} save one label: {Measure(() => library.SaveLabel(ids[at++], Label(r), DateTime.UtcNow, 1), 5)}");
                if (pass == 0) { memory = GC.GetTotalMemory(true); lines.Add(library.LoadSearch() + $", {(GC.GetTotalMemory(true) - memory) / 1048576.0:0.0} MB"); }
            }
            File.WriteAllLines(file, lines);
        }
    }
}
