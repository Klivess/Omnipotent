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
        [InlineData("git add deploy.sh 2>&1 | Out-String")]
        [InlineData("scp deploy.sh deploy@vps: 2>&1 | tail -5")]
        [InlineData("scp deploy.sh deploy@vps: |& tail -5 && echo sent")]
        [InlineData("git diff deploy.sh | head -50")]
        [InlineData("git log -p deploy.sh | grep -v '^index' | sort | tee changes.log | wc -l")]
        [InlineData("git diff deploy.sh |\n  # the start is enough\n  head -50")]
        [InlineData("(cd /project && git add deploy.sh && git commit -m x) 2>&1 | tail -3")]
        [InlineData("if [ -f deploy.sh ]; then scp deploy.sh deploy@vps:; else echo missing; fi")]
        [InlineData("[[ -x deploy.sh ]] && scp deploy.sh deploy@vps:")]
        [InlineData("for h in a b; do scp deploy.sh $h:; done 2>&1 | tail -5")]
        [InlineData("git add deploy.sh\nfor f in a b; do echo $f; done | xargs echo")]
        [InlineData("ssh vps 'bash -c \"cd /srv && ./deploy.sh\"'")]
        [InlineData("ssh vps 'set -e && bash -x deploy.sh'")]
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
        [InlineData("git show deploy.sh | head -50 | bash")]
        [InlineData("git show deploy.sh |& bash")]
        [InlineData("git show deploy.sh |\n\n  bash")]
        [InlineData("git show deploy.sh | tee >(bash)")]
        [InlineData("git show deploy.sh &> >(bash)")]
        [InlineData("git show deploy.sh | xargs -0 bash -c")]
        [InlineData("(git show deploy.sh) | bash")]
        [InlineData("(git show deploy.sh; echo) 2>/dev/null | bash")]
        [InlineData("bash <(git show deploy.sh)")]
        [InlineData("if true; then git show deploy.sh; fi | bash")]
        [InlineData("for f in a; do\n git show deploy.sh\ndone | bash")]
        [InlineData("[ -f deploy.sh ] && bash deploy.sh")]
        [InlineData("git add deploy.sh | head -5; ./deploy.sh")]
        [InlineData("git rebase -x ./deploy.sh main")]
        public void AFileThatCouldRunHere_IsStillRead(string script) => Assert.NotNull(Check(script));

        [Theory]
        [InlineData("git add C:\\work\\\nbash deploy.sh")] // a backslash continues nothing in PowerShell
        [InlineData("git commit -m \"it's\" ; & ./fix.ps1")]
        [InlineData("git show HEAD:fix.ps1 | iex; ./fix.ps1")]
        [InlineData("git show HEAD:fix.ps1 fix.ps1 | Out-String | iex")]
        [InlineData("git show HEAD:fix.ps1 fix.ps1\n  | iex")]
        [InlineData("git show HEAD:fix.ps1 fix.ps1 | tee -Variable s; iex $s")]
        [InlineData("git show HEAD:fix.ps1 fix.ps1 | Select-Object @{ n = 'x'; e = { iex $_ } }")]
        [InlineData("& (git show HEAD:fix.ps1 fix.ps1)")]
        [InlineData("(git show HEAD:fix.ps1 fix.ps1).Trim() | iex")]
        [InlineData("(git show HEAD:fix.ps1 fix.ps1) -join '\n' | iex")]
        [InlineData("$s = if ($true) { git show HEAD:fix.ps1 fix.ps1 }; iex $s")]
        [InlineData("iex $(try { git show HEAD:fix.ps1 fix.ps1 } catch { })")]
        [InlineData("foreach ($line in (git show HEAD:fix.ps1 fix.ps1)) { iex $line }")]
        [InlineData("if ($true) { git show HEAD:fix.ps1 fix.ps1 } | iex")]
        [InlineData("try { git show HEAD:fix.ps1 fix.ps1 } catch { } | iex")]
        [InlineData("try { ./fix.ps1 } catch { $_ }")]
        [InlineData("if (Test-Path fix.ps1) { git add fix.ps1; & ./fix.ps1 }")]
        public void APowerShellCommandThatRunsTheFile_IsStillRead(string script) => Assert.NotNull(Check(script, "run_powershell"));

        [Theory]
        [InlineData("scp C:\\project\\key `\r\n  fix.ps1 deploy@vps.example.com:")]
        [InlineData("git add deploy.sh 2>&1 | Out-String")]
        [InlineData("git diff deploy.sh | Select-Object -First 20 | Format-Table -AutoSize | Out-Host")]
        [InlineData("try { git add deploy.sh; git commit -m x } catch { $_ }")]
        [InlineData("try\r\n{\r\n  git add deploy.sh\r\n}\r\ncatch [System.Exception]\r\n{\r\n  $_\r\n}\r\nfinally { git status }")]
        [InlineData("if (Test-Path deploy.sh) { scp deploy.sh deploy@vps: }")]
        [InlineData("if (-not (Test-Path deploy.sh)) { exit 1 } else { scp deploy.sh deploy@vps: 2>&1 | Out-String }")]
        [InlineData("foreach ($h in 'a', 'b')\n{\n  try { scp deploy.sh \"deploy@$h\" | Out-Null } catch { throw }\n  scp deploy.sh vps:\n}")]
        public void APowerShellCommandThatOnlyCopiesTheFile_IsNotRefused(string script) => Assert.Null(Check(script, "run_powershell"));

        [Fact]
        public void TheRefusalNamesTheWayToWorkOnAnotherMachine() =>
            Assert.Contains("computer_terminal", Check("docker stop app"));

        [Fact]
        public void ALongScriptIsCheckedQuickly()
        {
            string line = "git add " + string.Join(" ", Enumerable.Repeat("a/b/deploy.sh", 600)) + "\n";
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Check(string.Concat(Enumerable.Repeat(line, 40)));
            Check(line + string.Concat(Enumerable.Repeat("if (a) { b | ", 60_000)));
            Check(line + new string('\n', 500_000) + "|" + string.Concat(Enumerable.Repeat("(a);", 100_000)));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
        }
    }
}
