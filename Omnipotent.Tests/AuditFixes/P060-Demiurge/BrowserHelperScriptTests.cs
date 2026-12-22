using System.Diagnostics;

namespace Omnipotent.Tests.AuditFixes.P060_Demiurge
{
    /// <summary>Runs the script tests of the in-container browser helpers. Like the other tests that
    /// need Python, they pass without running where the interpreter is not installed.</summary>
    public class BrowserHelperScriptTests
    {
        [Fact]
        public void BrowserInspectAndServiceHelpers()
            => RunScript(new[] { "python3", "python" }, "-I", "browser_helpers_test.py");

        [Fact]
        public void FingerprintPatch_ExportsAreStableAndLeaveTheCanvasAlone()
            => RunScript(new[] { "node" }, null, "fp-patch.test.cjs");

        private static void RunScript(string[] interpreters, string? option, string script)
        {
            string? interpreter = interpreters.FirstOrDefault(candidate => Run(candidate, "--version").exit == 0);
            if (interpreter == null) return;
            string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "..", "..", "..", "AuditFixes", "P060-Demiurge", script));
            Assert.True(File.Exists(path), path);
            var (exit, output) = Run(interpreter, $"{option} \"{path}\"");
            Assert.True(exit == 0, output);
        }

        private static (int exit, string output) Run(string file, string arguments)
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(file, arguments)
                {
                    UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true,
                })!;
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(60_000))
                {
                    process.Kill(entireProcessTree: true);
                    return (-1, $"{file} {arguments} did not finish within 60 s.");
                }
                return (process.ExitCode, stdout.Result + stderr.Result);
            }
            catch (System.ComponentModel.Win32Exception ex) { return (-1, ex.Message); }
        }
    }
}
