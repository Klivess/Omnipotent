using System.Diagnostics;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;

namespace Omnipotent.Tests.AuditFixes.F3_Demiurge
{
    /// <summary>Docs/rollback/demiurge-rollback.ps1 turns today's files into what the build before reads. Its
    /// Docker part is not run here.</summary>
    public sealed class RollbackScriptTests : IDisposable
    {
        private readonly string data = Path.Combine(Path.GetTempPath(), "f3 rollback " + Guid.NewGuid().ToString("N"), "SavedData", "Demiurge");
        private string Artifacts => Path.Combine(data, "Artifacts");
        private string Stimulus => Path.Combine(data, "Stimulus");

        public RollbackScriptTests()
        {
            Directory.CreateDirectory(Artifacts);
            Directory.CreateDirectory(Stimulus);
        }

        public void Dispose() => Directory.Delete(Path.GetFullPath(Path.Combine(data, "..", "..")), recursive: true);

        private static string Script([CallerFilePath] string here = "") =>
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "..", "Docs", "rollback", "demiurge-rollback.ps1"));

        private (int Exit, string Output) Run()
        {
            using var process = Process.Start(new ProcessStartInfo("powershell.exe",
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{Script()}\" -DataFolder \"{data}\" -SkipDesktops")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
            var error = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd() + error.Result;
            process.WaitForExit();
            return (process.ExitCode, output);
        }

        private static string Artifact(string id, string description) =>
            JsonConvert.SerializeObject(new StewardArtifactStore.ArtifactRecord { ArtifactID = id, StewardID = "s1", Description = description, CapturedAt = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc) });

        [WindowsFact]
        public void ArtifactsAndStimuliBecomeWhatTheOldBuildReads()
        {
            File.WriteAllText(Path.Combine(data, "stewards.json"), "[]");
            File.WriteAllLines(Path.Combine(Artifacts, "s1.degraded.jsonl"), new[] { Artifact("a", "degraded a"), Artifact("b", "stale b") });
            File.WriteAllLines(Path.Combine(Artifacts, "s1.index.jsonl"), new[] { Artifact("b", "old b"), "{\"torn\":", "", Artifact("c", "Größe \"ü\""), Artifact("b", "live b") });
            File.WriteAllLines(Path.Combine(Artifacts, "s2.index.jsonl"), new[] { Artifact("z", "only one") });

            static string Line(string id, bool done = false) => done
                ? JsonConvert.SerializeObject(new { Envelope = new { EnvelopeID = id }, Delivered = true })
                : JsonConvert.SerializeObject(new { Envelope = new StimulusEnvelope { EnvelopeID = id, StewardID = "s1", HookID = "h", Payload = "é" }, DestinationAgentID = "commander", Delivered = false });
            string mixed = Path.Combine(Stimulus, "s1__h.queue.jsonl"), finished = Path.Combine(Stimulus, "s1__done.queue.jsonl"), untouched = Path.Combine(Stimulus, "s1__new.queue.jsonl");
            string second = Line("2"), third = Line("3");
            File.WriteAllLines(mixed, new[] { Line("1"), second, Line("1", done: true), "{torn", third });
            File.WriteAllLines(finished, new[] { Line("4"), Line("4", done: true) });
            File.WriteAllLines(untouched, new[] { Line("5") });
            string before = File.ReadAllText(untouched);

            var (exit, output) = Run();
            Assert.True(exit == 0, output);

            string index = Path.Combine(Artifacts, "s1.index.json");
            Assert.Equal((byte)'[', File.ReadAllBytes(index)[0]); // no BOM
            var records = JsonConvert.DeserializeObject<List<StewardArtifactStore.ArtifactRecord>>(File.ReadAllText(index))!.ToDictionary(r => r.ArtifactID);
            Assert.Equal(new[] { "a", "b", "c" }, records.Keys.Order());
            Assert.Equal("live b", records["b"].Description);
            Assert.Equal("Größe \"ü\"", records["c"].Description);
            Assert.Equal(new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc), records["a"].CapturedAt);
            Assert.Equal("z", (string?)JArray.Parse(File.ReadAllText(Path.Combine(Artifacts, "s2.index.json")))[0]["ArtifactID"]);
            Assert.Empty(Directory.GetFiles(Artifacts).Where(f => f.EndsWith(".jsonl")));
            Assert.Equal(3, Directory.GetFiles(Artifacts, "*.before-rollback-*").Length);

            Assert.Equal(new[] { second, "{torn", third }, File.ReadAllLines(mixed));
            Assert.False(File.Exists(finished));
            Assert.Equal(before, File.ReadAllText(untouched));

            string firstRun = File.ReadAllText(index);
            Assert.Equal(0, Run().Exit);
            Assert.Equal(firstRun, File.ReadAllText(index));
            Assert.Equal(3, File.ReadAllLines(mixed).Length);
            Assert.Empty(Directory.GetFiles(data, "*.tmp", SearchOption.AllDirectories));
        }

        [WindowsFact]
        public void ARunThatFoundAFileLocked_LosesNoRecordOnTheNext()
        {
            File.WriteAllText(Path.Combine(data, "stewards.json"), "[]");
            File.WriteAllLines(Path.Combine(Artifacts, "s1.degraded.jsonl"), new[] { Artifact("a", "degraded a") });
            File.WriteAllLines(Path.Combine(Artifacts, "s1.index.jsonl"), new[] { Artifact("b", "live b") });
            using (new FileStream(Path.Combine(Artifacts, "s1.index.jsonl"), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var (exit, output) = Run();
                Assert.NotEqual(0, exit);
                Assert.Contains("run this script again", output);
                Assert.Equal(2, Directory.GetFiles(Artifacts, "*.jsonl").Length);
            }

            Assert.Equal(0, Run().Exit);
            Assert.Equal(new[] { "a", "b" }, JArray.Parse(File.ReadAllText(Path.Combine(Artifacts, "s1.index.json"))).Select(r => (string?)r["ArtifactID"]).Order());
            Assert.Equal(2, Directory.GetFiles(Artifacts, "*.before-rollback-*").Length);
        }

        [WindowsFact]
        public void AFolderThatIsNotDemiurgesIsRefused()
        {
            File.WriteAllLines(Path.Combine(Artifacts, "s1.index.jsonl"), new[] { Artifact("a", "a") });
            var (exit, output) = Run();
            Assert.NotEqual(0, exit);
            Assert.Contains("Nothing was changed", output);
            Assert.True(File.Exists(Path.Combine(Artifacts, "s1.index.jsonl")));
        }
    }
}
