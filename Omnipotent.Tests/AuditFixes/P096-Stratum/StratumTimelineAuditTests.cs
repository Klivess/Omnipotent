using System.Text;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Stratum;

namespace Omnipotent.Tests.AuditFixes.P096Stratum
{
    public class StratumTimelineAuditTests
    {
        private readonly string pid = "test_" + Guid.NewGuid().ToString("N");
        private static string Root => OmniPaths.GetPath(OmniPaths.GlobalPaths.StratumConversationsDirectory);
        private string TimelinePath => Path.Combine(Root, pid + ".timeline.jsonl");

        private StratumTimelineEvent Add(StratumTimelineStore store, string text) =>
            store.Append(new StratumTimelineEvent { ProjectID = pid, Type = "tool-result", Text = text });

        [Fact]
        public void ReadSince_AgreesWithTheFile_ForEverySinceAndMax()
        {
            var writer = new StratumTimelineStore(_ => { });
            for (int i = 1; i <= 12; i++) Add(writer, $"événement {i} — ✓");
            foreach (var store in new[] { writer, new StratumTimelineStore(_ => { }) })
                for (int since = -1; since <= 13; since++)
                    foreach (int max in new[] { 0, 1, 5, 100, int.MaxValue })
                        Assert.Equal(Enumerable.Range(1, 12).Where(n => n > since).Take(max).Select(n => $"événement {n} — ✓"),
                            store.ReadSince(pid, since, max).Select(e => e.Text));
        }

        [Fact]
        public void ReadSince_ReadsOnlyTheNewPartOfTheFile()
        {
            var store = new StratumTimelineStore(_ => { });
            for (int i = 0; i < 20; i++) Add(store, new string('x', 1000));
            // Damage everything already seen without changing the length: a poll past it must not notice.
            long seen = new FileInfo(TimelinePath).Length;
            Add(store, "new");
            using (var fs = new FileStream(TimelinePath, FileMode.Open, FileAccess.Write)) fs.Write(new byte[seen]);
            Assert.Equal("new", Assert.Single(store.ReadSince(pid, 20)).Text);
        }

        [Fact]
        public void HalfWrittenLastLine_DoesNotSwallowTheNextEvent()
        {
            Add(new StratumTimelineStore(_ => { }), "one");
            File.AppendAllText(TimelinePath, "{\"Sequence\":2,\"Eve");
            var store = new StratumTimelineStore(_ => { });
            Assert.Equal(2, Add(store, "two").Sequence);
            Assert.Equal(new[] { "one", "two" }, store.ReadSince(pid, 0).Select(e => e.Text));
            Assert.Equal(new[] { "one", "two" }, new StratumTimelineStore(_ => { }).ReadSince(pid, 0).Select(e => e.Text));
        }

        [Fact]
        public async Task PollingWhileATurnAppends_SeesEveryEventOnce()
        {
            var store = new StratumTimelineStore(_ => { });
            var appends = Task.Run(() => { for (int i = 1; i <= 300; i++) Add(store, i.ToString()); });
            var seen = new List<long>();
            while (seen.Count < 300 && !(appends.IsFaulted))
                seen.AddRange(store.ReadSince(pid, seen.Count == 0 ? 0 : seen[^1], 50).Select(e => e.Sequence));
            await appends;
            Assert.Equal(Enumerable.Range(1, 300).Select(i => (long)i), seen);
        }

        [Fact]
        public void DeleteProject_RemovesItsFiles_AndALateTurnCannotBringThemBack()
        {
            var store = new StratumTimelineStore(_ => { });
            Add(store, "private");
            var meta = store.GetMeta(pid);
            meta.RollingSummary = "private";
            store.SaveMeta(meta);

            store.DeleteProject(pid);
            Add(store, "late");
            store.SaveMeta(meta);
            Assert.Empty(Directory.GetFiles(Root, pid + "*"));
            Assert.Empty(store.ReadSince(pid, 0));
        }

        [Fact]
        public void LockedMeta_Throws_InsteadOfReadingAsEmpty()
        {
            var store = new StratumTimelineStore(_ => { });
            store.SaveMeta(new StratumConversationMeta { ProjectID = pid, RollingSummary = "keep" });
            using (new FileStream(Path.Combine(Root, pid + ".meta.json"), FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Throws<IOException>(() => store.GetMeta(pid));
            Assert.Equal("keep", store.GetMeta(pid).RollingSummary);
        }
    }

    public class StratumToolManagerAuditTests
    {
        [Fact]
        public void StratumPaths_AreUnderTheBaseDirectory_WhateverTheWorkingDirectoryIs()
        {
            string expected = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SavedData", "Stratum"));
            Assert.Equal(expected, Path.GetFullPath(OmniPaths.GlobalPaths.StratumDirectory));
            foreach (var path in new[] { OmniPaths.GlobalPaths.StratumPythonDirectory, OmniPaths.GlobalPaths.StratumWorkDirectory, OmniPaths.GlobalPaths.StratumRunsDirectory, new StratumToolManager().ToolsRoot })
            {
                Assert.True(Path.IsPathFullyQualified(path), path);
                Assert.StartsWith(expected, Path.GetFullPath(path));
            }
        }

        [Fact]
        public async Task Archive_IsKeptOnlyWithTheExpectedHash()
        {
            string path = Path.GetTempFileName();
            File.WriteAllText(path, "abc");
            const string sha = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
            await StratumToolManager.VerifyArchiveAsync(path, sha.ToUpperInvariant(), default);
            Assert.True(File.Exists(path));
            File.AppendAllText(path, "tampered");
            var ex = await Assert.ThrowsAsync<Exception>(() => StratumToolManager.VerifyArchiveAsync(path, sha, default));
            Assert.Contains("SHA-256", ex.Message);
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void VersionProbe_RunsOnceInTheBackground()
        {
            string exe = Path.GetTempFileName();
            using var mayFinish = new ManualResetEventSlim();
            int probes = 0;
            string? Probe(string _) { Interlocked.Increment(ref probes); mayFinish.Wait(); return "4.13.1"; }

            var tools = new StratumToolManager();
            for (int i = 0; i < 5; i++) Assert.Null(tools.KnownVersion(exe, Probe)); // returns while the probe hangs
            mayFinish.Set();
            Assert.True(SpinWait.SpinUntil(() => tools.KnownVersion(exe, Probe) == "4.13.1", 10_000));
            Assert.Equal(1, probes);
        }

        [Fact]
        public async Task Calculix_IsNotDownloadedWithoutAHashToCheckItAgainst()
        {
            if (!OperatingSystem.IsWindows() || new StratumToolManager().Status().CalculixPath != null) return;
            var progress = new List<string>();
            var ex = await Assert.ThrowsAsync<Exception>(() => new StratumToolManager().EnsureCalculixAsync(progress.Add, default));
            Assert.Contains(StratumToolManager.CalculixSha256Setting, ex.Message);
            Assert.Empty(progress);
        }
    }
}
