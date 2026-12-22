using System.Text.Json;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Modules.DataControls;
using Omnipotent.Tests.OmniscienceV3.WsC;

namespace Omnipotent.Tests.AuditFixes.P089OmniscienceV3
{
    /// <summary>A restore is a job: the request answers at once, and two of them never write the same files.</summary>
    public class RestoreJobTests
    {
        [Fact]
        public async Task ARestoreIsQueued_AskedForTwiceItIsOneJob_AndItsResultSaysWhatWasVerified()
        {
            if (!OperatingSystem.IsWindows()) return;
            await using var h = await SignalsHarness.StartAsync(datacontrols: true);
            var data = h.Data!;
            await h.PostAsync(SignalsHarness.General, SignalsHarness.Ben, "before the backup");
            var backup = await data.BackupAsync("manual", default);

            await Assert.ThrowsAsync<KeyNotFoundException>(() => data.RequestRestoreAsync("bk-nothing", default));
            var asked = await data.RequestRestoreAsync(backup.BackupId, default);
            Assert.NotNull(asked.JobId);
            Assert.Empty(asked.Files);
            Assert.False(Directory.Exists(asked.Folder) && Directory.GetFiles(asked.Folder).Length > 0);
            Assert.Equal(asked.JobId, (await data.RequestRestoreAsync(backup.BackupId, default)).JobId);

            await h.Driver.RunUntilIdleAsync(3_000);
            h.Driver.AssertNoFailures();
            var job = h.Runtime.Host.Jobs.Get(asked.JobId!.Value)!;
            Assert.Equal((DataControlsModule.RestoreKind, JobStates.Succeeded), (job.Kind, job.State));
            using var result = JsonDocument.Parse(job.ResultJson!);
            Assert.Equal(new[] { "corpus.db", "operator.db" }, result.RootElement.GetProperty("files").EnumerateArray().Select(f => f.GetString()).OrderBy(f => f, StringComparer.Ordinal));
            Assert.All(new[] { "corpus.db", "operator.db" }, f => Assert.True(File.Exists(Path.Combine(asked.Folder, f)), f));
        }

        [Fact]
        public async Task TwoRestoresOfOneBackup_RunOneAfterTheOther()
        {
            if (!OperatingSystem.IsWindows()) return;
            await using var h = await SignalsHarness.StartAsync(datacontrols: true);
            var data = h.Data!;
            for (int i = 0; i < 40; i++) await h.PostAsync(SignalsHarness.General, SignalsHarness.Ben, "a message " + i + " " + new string('x', 900));
            var backup = await data.BackupAsync("manual", default);
            var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => data.RestoreAsync(backup.BackupId, default))));
            Assert.All(both, r => Assert.Equal(2, r.Files.Count));
        }

        [Fact]
        public async Task ADamagedBackup_IsNotTriedAgain()
        {
            if (!OperatingSystem.IsWindows()) return;
            await using var h = await SignalsHarness.StartAsync(datacontrols: true);
            var data = h.Data!;
            var backup = await data.BackupAsync("manual", default);
            var asked = await data.RequestRestoreAsync(backup.BackupId, default);
            string file = Path.Combine(Path.GetDirectoryName(asked.Folder)!, backup.Files[0].File);
            byte[] bytes = File.ReadAllBytes(file);
            bytes[bytes.Length / 2] ^= 0xFF;
            File.WriteAllBytes(file, bytes);
            await h.Driver.RunUntilIdleAsync(3_000);
            var job = h.Runtime.Host.Jobs.Get(asked.JobId!.Value)!;
            Assert.Equal((JobStates.Dead, 1), (job.State, job.Attempts));
            Assert.Contains("damaged", Assert.Single(h.Driver.Ran, r => r.Kind == DataControlsModule.RestoreKind).Error);
        }
    }
}
