using System.Diagnostics;

namespace Omnipotent.Tests
{
    /// <summary>Runs on Windows only, and reports Skipped elsewhere instead of a pass that ran nothing.</summary>
    public sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Windows only.";
        }
    }

    /// <summary>Needs a Python interpreter on PATH; reports Skipped without one.</summary>
    public sealed class PythonFactAttribute : FactAttribute
    {
        private static readonly Lazy<string?> Found = new(Find);

        /// <summary>The interpreter to start. Only for tests marked [PythonFact].</summary>
        public static string Interpreter =>
            Found.Value ?? throw new InvalidOperationException("Python was not found on PATH.");

        public PythonFactAttribute()
        {
            if (Found.Value == null) Skip = "Python not found on PATH.";
        }

        private static string? Find()
        {
            foreach (string candidate in new[] { "python3", "python" })
            {
                try
                {
                    using var probe = Process.Start(new ProcessStartInfo(candidate, "-c \"import http.server\"")
                    {
                        UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true,
                    });
                    if (probe != null && probe.WaitForExit(15000) && probe.ExitCode == 0) return candidate;
                }
                catch { }
            }
            return null;
        }
    }

    /// <summary>Needs Node.js on PATH; reports Skipped without it.</summary>
    public sealed class NodeFactAttribute : FactAttribute
    {
        private static readonly Lazy<string?> Found = new(Find);

        /// <summary>The interpreter to start. Only for tests marked [NodeFact].</summary>
        public static string Interpreter =>
            Found.Value ?? throw new InvalidOperationException("Node.js was not found on PATH.");

        public NodeFactAttribute()
        {
            if (Found.Value == null) Skip = "Node.js not found on PATH.";
        }

        private static string? Find()
        {
            try
            {
                using var probe = Process.Start(new ProcessStartInfo("node", "--version")
                {
                    UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true,
                });
                return probe != null && probe.WaitForExit(15000) && probe.ExitCode == 0 ? "node" : null;
            }
            catch { return null; }
        }
    }

    /// <summary>Needs to create file symbolic links, which Windows refuses an ordinary user; reports
    /// Skipped where it cannot.</summary>
    public sealed class SymlinkFactAttribute : FactAttribute
    {
        private static readonly Lazy<bool> Allowed = new(Probe);

        public SymlinkFactAttribute()
        {
            if (!Allowed.Value) Skip = "Creating symlinks needs Developer Mode or elevation.";
        }

        private static bool Probe()
        {
            string target = Path.Combine(Path.GetTempPath(), "symlink-probe-" + Guid.NewGuid().ToString("N"));
            string link = target + ".link";
            try
            {
                File.WriteAllText(target, "");
                File.CreateSymbolicLink(link, target);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
            finally
            {
                try { File.Delete(link); } catch { }
                try { File.Delete(target); } catch { }
            }
        }
    }

    /// <summary>Needs a bash that sees this machine's own files (Git for Windows, or the system's own
    /// elsewhere); reports Skipped without one.</summary>
    public sealed class BashTheoryAttribute : TheoryAttribute
    {
        private static readonly Lazy<string?> Found = new(Find);

        /// <summary>The bash to start. Only for tests marked [BashTheory].</summary>
        public static string Bash => Found.Value ?? throw new InvalidOperationException("bash was not found.");

        public BashTheoryAttribute()
        {
            if (Found.Value == null) Skip = "bash not found (install Git for Windows or put bash on PATH).";
        }

        private static string? Find()
        {
            bool windows = OperatingSystem.IsWindows();
            if (windows)
            {
                string git = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe");
                if (File.Exists(git)) return git;
            }
            // Windows' own bash.exe is the WSL launcher, which fails when no distribution is installed.
            string system = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(folder => !windows || !(folder.StartsWith(system, StringComparison.OrdinalIgnoreCase)
                    || folder.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)))
                .Select(folder => Path.Combine(folder, windows ? "bash.exe" : "bash"))
                .FirstOrDefault(File.Exists);
        }
    }
}
