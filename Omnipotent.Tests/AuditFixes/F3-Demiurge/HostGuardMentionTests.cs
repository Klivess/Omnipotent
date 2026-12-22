using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.AuditFixes.F3_Demiurge
{
    public sealed class HostGuardMentionTests : IDisposable
    {
        private readonly string volume = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "f3-guard-" + Guid.NewGuid().ToString("N"))).FullName;

        public HostGuardMentionTests()
        {
            foreach (string name in new[] { "deploy.sh", "fix.ps1" })
                File.WriteAllText(Path.Combine(volume, name), "docker stop app && docker rm app\n");
        }

        public void Dispose() => Directory.Delete(volume, recursive: true);

        private string? Check(string script, string tool = "run_bash") => StewardHostInfrastructurePolicy.FindViolation(
            tool, JsonConvert.SerializeObject(new { script }), volume);

        [Theory]
        [InlineData("git add deploy.sh")]
        [InlineData("cd /project && git add deploy.sh fix.ps1 && git commit -m 'Add deploy.sh; it restarts the app' && git push")]
        [InlineData("git -C /project commit -m \"deploy.sh | fix.ps1\"")]
        [InlineData("scp deploy.sh deploy@vps.example.com:")]
        [InlineData("scp -i key \\\n  deploy.sh deploy@vps.example.com:")]
        [InlineData("rsync -av -e 'ssh -p 22' deploy.sh deploy@vps.example.com:/srv/ 2>&1")]
        [InlineData("ssh deploy@vps.example.com 'cd /srv; bash deploy.sh'")]
        [InlineData("ssh deploy@vps.example.com bash < deploy.sh")]
        [InlineData("# don't forget\ngit add deploy.sh")]
        [InlineData("git.exe diff deploy.sh || echo same")]
        public void AFileThatIsOnlyCommittedCopiedOrRunElsewhere_IsNotRefused(string script) => Assert.Null(Check(script));

        [Theory]
        [InlineData("bash deploy.sh")]
        [InlineData("git add deploy.sh; bash deploy.sh")]
        [InlineData("git add deploy.sh && ./deploy.sh")]
        [InlineData("cat deploy.sh | bash")]
        [InlineData("bash < deploy.sh")]
        [InlineData("git show HEAD:./deploy.sh deploy.sh | bash")]
        [InlineData("git show deploy.sh 2>&1 | bash")]
        [InlineData("iex (git show fix.ps1)")]
        [InlineData("& { git show fix.ps1 } | iex")]
        [InlineData("git commit -m \"$(bash deploy.sh)\"")]
        [InlineData("git commit -m `bash deploy.sh`")]
        [InlineData("git bisect run ./deploy.sh")]
        [InlineData("git -c core.sshCommand='bash deploy.sh' fetch")]
        [InlineData("rsync -e 'bash deploy.sh' a b:")]
        [InlineData("ssh -o ProxyCommand='bash deploy.sh' vps")]
        [InlineData("ssh localhost 'bash deploy.sh'")]
        [InlineData("echo '\ngit add '; bash deploy.sh '")]
        public void AFileThatCouldRunHere_IsStillRead(string script) => Assert.NotNull(Check(script));

        [Theory]
        [InlineData("git add C:\\work\\\nbash deploy.sh")] // a backslash continues nothing in PowerShell
        [InlineData("git commit -m \"it's\" ; & ./fix.ps1")]
        [InlineData("git show HEAD:fix.ps1 | iex; ./fix.ps1")]
        public void APowerShellCommandThatRunsTheFile_IsStillRead(string script) => Assert.NotNull(Check(script, "run_powershell"));

        [Fact]
        public void APowerShellCommandThatOnlyCopiesTheFile_IsNotRefused() =>
            Assert.Null(Check("scp C:\\project\\key `\r\n  fix.ps1 deploy@vps.example.com:", "run_powershell"));

        [Fact]
        public void TheRefusalNamesTheWayToWorkOnAnotherMachine() =>
            Assert.Contains("computer_terminal", Check("docker stop app"));

        [Fact]
        public void ALongScriptIsCheckedQuickly()
        {
            string line = "git add " + string.Join(" ", Enumerable.Repeat("a/b/deploy.sh", 600)) + "\n";
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Check(string.Concat(Enumerable.Repeat(line, 40)));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
        }
    }
}
