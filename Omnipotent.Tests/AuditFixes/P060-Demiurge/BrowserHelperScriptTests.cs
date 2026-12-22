using System.Diagnostics;

namespace Omnipotent.Tests.AuditFixes.P060_Demiurge
{
    /// <summary>Runs the script tests of the in-container browser helpers. Each reports Skipped where
    /// its interpreter is not installed.</summary>
    public class BrowserHelperScriptTests
    {
        [PythonFact]
        public void BrowserInspectAndServiceHelpers()
            => RunScript(PythonFactAttribute.Interpreter, "-I", "browser_helpers_test.py");

        [NodeFact]
        public void FingerprintPatch_ExportsAreStableAndLeaveTheCanvasAlone()
            => RunScript(NodeFactAttribute.Interpreter, null, "fp-patch.test.cjs");

        private static void RunScript(string interpreter, string? option, string script)
        {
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
