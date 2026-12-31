using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Omnipotent.Data_Handling
{
    /// <summary>
    /// Runs shell scripts on the HOST machine (the box Omnipotent itself runs on), used by both
    /// KliveAgent and Projects. Scripts inherit Omnipotent's own security context â€” if Omnipotent
    /// is running elevated ("as admin"), so do these; this deliberately does NOT trigger a UAC
    /// prompt (that can't work headless) â€” elevation is a property of how Omnipotent was launched.
    ///
    /// PowerShell scripts use a temporary .ps1; Bash scripts are streamed on stdin so the same path
    /// works with WSL and Git Bash. Stdout/stderr are captured concurrently, and a timeout kills
    /// the whole process tree rather than hanging a wake forever.
    /// </summary>
    public static class HostShell
    {
        public sealed record ShellResult(int ExitCode, string Stdout, string Stderr, bool TimedOut, string Interpreter)
        {
            public bool Success => !TimedOut && ExitCode == 0;

            /// <summary>A single agent-facing block: status line + stdout + stderr, capped in size.</summary>
            public string Format(int maxChars = 16000)
            {
                var sb = new StringBuilder();
                sb.AppendLine(TimedOut
                    ? $"[{Interpreter}] TIMED OUT â€” process tree killed."
                    : $"[{Interpreter}] exit code {ExitCode}{(Success ? " (success)" : " (non-zero)")}.");
                if (!string.IsNullOrWhiteSpace(Stdout)) { sb.AppendLine("â”€â”€ stdout â”€â”€"); sb.AppendLine(Stdout.TrimEnd()); }
                if (!string.IsNullOrWhiteSpace(Stderr)) { sb.AppendLine("â”€â”€ stderr â”€â”€"); sb.AppendLine(Stderr.TrimEnd()); }
                string s = sb.ToString().TrimEnd();
                return s.Length <= maxChars ? s : s[..maxChars] + $"\n[â€¦output truncated to {maxChars} chars]";
            }
        }

        private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(120);

        /// <summary>Characters kept from the start of each stream; the last 64K are kept besides. A caller
        /// that saves long output to a file asks for more.</summary>
        private const int DefaultKeptChars = 64 * 1024;

        /// <summary>Every script that comes here was written by an agent; the Steam identity secret is out of bounds for all of them.</summary>
        private static string? RefusalOf(string? script) =>
            Services.CS2ArbitrageBot.Steam.SteamIdentityVault.RefusalForCommand(script) is { } refusal ? $"Not run: {refusal}." : null;

        /// <summary>
        /// Runs a PowerShell script. Prefers PowerShell 7 (pwsh) and falls back to Windows
        /// PowerShell (powershell.exe). Runs with -NoProfile -NonInteractive and ExecutionPolicy
        /// Bypass so an unsigned throwaway script isn't blocked.
        /// </summary>
        public static Task<ShellResult> RunPowerShellAsync(string script, TimeSpan? timeout = null, string? workingDir = null, CancellationToken ct = default,
            int keptChars = DefaultKeptChars)
        {
            if (RefusalOf(script) is { } refused) return Task.FromResult(new ShellResult(-1, "", refused, false, "powershell"));
            string exe = ResolveOnPath("pwsh.exe") ?? ResolveOnPath("pwsh") ?? "powershell.exe";
            return RunWithScriptFileAsync(exe,
                file => $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{file}\"",
                ".ps1", WrapPowerShell(script), timeout, workingDir, "powershell", ct, keptChars);
        }

        /// <summary>PowerShell itself exits zero after many failed native commands. Capture the
        /// final native exit code and convert terminating PowerShell errors into a process failure,
        /// while retaining the original stdout/stderr for diagnosis.</summary>
        private static string WrapPowerShell(string script) =>
            "$ErrorActionPreference = 'Stop'\n" +
            "$__omniNativeExit = 0\n" +
            "try {\n" + (script ?? "").Replace("\r\n", "\n").Replace('\r', '\n') + "\n" +
            "  if ($null -ne $LASTEXITCODE) { $__omniNativeExit = [int]$LASTEXITCODE }\n" +
            "} catch {\n" +
            "  [Console]::Error.WriteLine($_.Exception.ToString())\n" +
            "  exit 1\n" +
            "}\n" +
            "if ($__omniNativeExit -ne 0) { exit $__omniNativeExit }\n";

        /// <summary>
        /// Runs a Bash script. Resolves bash from PATH (WSL/Git Bash on Windows). Returns a clear
        /// error result if no bash is installed rather than throwing.
        /// </summary>
        public static async Task<ShellResult> RunBashAsync(string script, TimeSpan? timeout = null, string? workingDir = null, CancellationToken ct = default,
            int keptChars = DefaultKeptChars)
        {
            if (RefusalOf(script) is { } refused) return new ShellResult(-1, "", refused, false, "bash");
            string? bash = ResolveOnPath("bash.exe") ?? ResolveOnPath("bash");
            if (bash == null)
                return new ShellResult(-1, "", "bash is not installed or not on PATH on this host (install WSL or Git Bash, or use PowerShell).", false, "bash");
            // Feed the script on stdin. Converting a temp path to /mnt/c works for WSL but not Git
            // Bash (/c), which was why perfectly valid commands repeatedly exited 1 with no useful
            // output. Both interpreters accept `bash -s`, so stdin is the portable path.
            try
            {
                return await RunProcessAsync(bash, "--noprofile --norc -s", timeout ?? DefaultTimeout,
                    workingDir, "bash", ct, script.Replace("\r\n", "\n"), keptChars);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                return new ShellResult(-1, "", $"Failed to run bash: {ex.Message}", false, "bash");
            }
        }

        private static async Task<ShellResult> RunWithScriptFileAsync(
            string exe, Func<string, string> argsFor, string ext, string script,
            TimeSpan? timeout, string? workingDir, string label, CancellationToken ct, int keptChars)
        {
            string tempFile = Path.Combine(Path.GetTempPath(), "omni-shell-" + Guid.NewGuid().ToString("N") + ext);
            try
            {
                await File.WriteAllTextAsync(tempFile, script, ct);
                return await RunProcessAsync(exe, argsFor(tempFile), timeout ?? DefaultTimeout, workingDir, label, ct, keptChars: keptChars);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                return new ShellResult(-1, "", $"Failed to run {label}: {ex.Message}", false, label);
            }
            finally
            {
                try { File.Delete(tempFile); } catch { }
            }
        }

        private static async Task<ShellResult> RunProcessAsync(string exe, string arguments, TimeSpan timeout, string? workingDir, string label, CancellationToken ct,
            string? standardInput = null, int keptChars = DefaultKeptChars)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = standardInput != null,
                CreateNoWindow = true,
                WorkingDirectory = string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir)
                    ? Path.GetTempPath() : workingDir,
            };

            using var proc = new Process { StartInfo = psi };
            // Output is kept as a bounded head and tail, never whole: a script printing gigabytes
            // (a huge Get-Content, an endless loop) used to grow inside the shared process until
            // the timeout, which can run to 15 minutes.
            var stdout = new BoundedCapture(keptChars);
            var stderr = new BoundedCapture(keptChars);

            if (!proc.Start())
                return new ShellResult(-1, "", $"Failed to start {exe}.", false, label);

            using var outputLimit = new CancellationTokenSource();
            void CheckOutputLimit()
            {
                if (stdout.TotalChars + stderr.TotalChars <= MaxOutputChars) return;
                try { outputLimit.Cancel(); } catch (ObjectDisposedException) { }
            }
            var pumps = Task.WhenAll(
                PumpAsync(proc.StandardOutput, stdout, CheckOutputLimit),
                PumpAsync(proc.StandardError, stderr, CheckOutputLimit));

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, outputLimit.Token);
            timeoutCts.CancelAfter(timeout);
            try
            {
                if (standardInput != null)
                {
                    await proc.StandardInput.WriteAsync(standardInput.AsMemory(), timeoutCts.Token);
                    await proc.StandardInput.FlushAsync(timeoutCts.Token);
                    proc.StandardInput.Close();
                }
                await proc.WaitForExitAsync(timeoutCts.Token);
                // Read to the end of both pipes, so the last lines are captured.
                await pumps.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                // Give the readers a beat to flush what was produced before the kill.
                try { await pumps.WaitAsync(TimeSpan.FromMilliseconds(500), CancellationToken.None); } catch { }
                bool byCaller = ct.IsCancellationRequested;
                if (byCaller) ct.ThrowIfCancellationRequested();
                if (outputLimit.IsCancellationRequested)
                    return new ShellResult(-1, stdout.ToString(),
                        $"Output passed {MaxOutputChars / (1024 * 1024)}M characters; process tree killed.\n" + stderr,
                        false, label);
                return new ShellResult(-1, stdout.ToString(),
                    $"Timed out after {timeout.TotalSeconds:0}s.\n" + stderr,
                    true, label);
            }
            return new ShellResult(proc.ExitCode, stdout.ToString(), stderr.ToString(), false, label);
        }

        /// <summary>Past this much combined output the process tree is killed: nothing reads it all.</summary>
        private const long MaxOutputChars = 256L * 1024 * 1024;

        private static async Task PumpAsync(StreamReader reader, BoundedCapture capture, Action afterChunk)
        {
            var buffer = new char[8192];
            try
            {
                int read;
                while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
                {
                    capture.Append(buffer.AsSpan(0, read));
                    afterChunk();
                }
            }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
        }

        /// <summary>
        /// Keeps the first characters of a stream and its last 64K, plus a count of what was dropped
        /// between them. Callers cap the text far lower than this before an agent sees it.
        /// </summary>
        private sealed class BoundedCapture(int headChars)
        {
            private const int TailChars = 64 * 1024;
            private readonly object gate = new();
            private readonly StringBuilder head = new();
            private readonly char[] tail = new char[TailChars];
            private int tailStart, tailCount;
            private long dropped, total;

            public long TotalChars { get { lock (gate) return total; } }

            public void Append(ReadOnlySpan<char> data)
            {
                lock (gate)
                {
                    total += data.Length;
                    int toHead = Math.Min(headChars - head.Length, data.Length);
                    if (toHead > 0)
                    {
                        head.Append(data[..toHead]);
                        data = data[toHead..];
                    }
                    if (data.Length == 0) return;
                    if (data.Length >= TailChars)
                    {
                        dropped += tailCount + data.Length - TailChars;
                        data[^TailChars..].CopyTo(tail);
                        tailStart = 0;
                        tailCount = TailChars;
                        return;
                    }
                    int overflow = Math.Max(0, tailCount + data.Length - TailChars);
                    dropped += overflow;
                    tailStart = (tailStart + overflow) % TailChars;
                    tailCount -= overflow;
                    int writeAt = (tailStart + tailCount) % TailChars;
                    int first = Math.Min(data.Length, TailChars - writeAt);
                    data[..first].CopyTo(tail.AsSpan(writeAt));
                    data[first..].CopyTo(tail.AsSpan(0));
                    tailCount += data.Length;
                }
            }

            public override string ToString()
            {
                lock (gate)
                {
                    var sb = new StringBuilder(head.Length + tailCount + 80);
                    sb.Append(head);
                    if (dropped > 0) sb.Append($"\n[... {dropped:N0} characters of output dropped ...]\n");
                    int first = Math.Min(tailCount, TailChars - tailStart);
                    sb.Append(tail, tailStart, first);
                    sb.Append(tail, 0, tailCount - first);
                    return sb.ToString();
                }
            }
        }

        // ── background scripts ──

        /// <summary>The script's stdout and stderr, in the folder it was started in.</summary>
        public const string BackgroundOutputFile = "output.log";
        /// <summary>The script's exit code. It is there once the script has ended, whoever is still watching.</summary>
        public const string BackgroundExitFile = "exit";

        /// <summary>A script running on its own. The start time tells the process from a later one with the same pid.</summary>
        public sealed record BackgroundShell(int Pid, DateTime StartedUtc, string Interpreter);

        /// <summary>
        /// Starts a PowerShell script that outlives this call and this process: its output and its exit code go to
        /// files in <paramref name="folder"/>, so whoever asks later finds them, also after a restart.
        /// </summary>
        public static Task<BackgroundShell> StartPowerShellAsync(string script, string folder, string? workingDir = null, CancellationToken ct = default)
        {
            if (RefusalOf(script) is { } refused) return Task.FromException<BackgroundShell>(new UnauthorizedAccessException(refused));
            string exe = ResolveOnPath("pwsh.exe") ?? ResolveOnPath("pwsh") ?? "powershell.exe";
            // With a byte order mark: Windows PowerShell reads a script without one in the system's code page.
            return StartInBackgroundAsync(folder, "script.ps1", new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(WrapPowerShell(script))).ToArray(),
                $"\"{exe}\" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"%~dp0script.ps1\"", workingDir, "powershell", ct);
        }

        /// <summary>Starts a Bash script the same way (see <see cref="StartPowerShellAsync"/>). It is read from stdin,
        /// for the reason <see cref="RunBashAsync"/> gives.</summary>
        public static Task<BackgroundShell> StartBashAsync(string script, string folder, string? workingDir = null, CancellationToken ct = default)
        {
            if (RefusalOf(script) is { } refused) return Task.FromException<BackgroundShell>(new UnauthorizedAccessException(refused));
            string bash = ResolveOnPath("bash.exe") ?? ResolveOnPath("bash")
                ?? throw new FileNotFoundException("bash is not installed or not on PATH on this host (install WSL or Git Bash, or use PowerShell).");
            // Git Bash writes nothing to a file it may only append to. It gets the plain right to write, and opens the
            // file again for appending itself. The bash in Windows' own folder is WSL, which writes like any program.
            bool gitBash = !bash.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase);
            return StartInBackgroundAsync(folder, "script.sh",
                Encoding.UTF8.GetBytes((gitBash ? "exec >>/proc/self/fd/1 2>&1; " : "") + (script ?? "").Replace("\r\n", "\n")),
                $"\"{bash}\" --noprofile --norc -s < \"%~dp0script.sh\"", workingDir, "bash", ct, appendOnly: !gitBash);
        }

        private static async Task<BackgroundShell> StartInBackgroundAsync(string folder, string scriptFile, byte[] script,
            string command, string? workingDir, string label, CancellationToken ct, bool appendOnly = true)
        {
            folder = Path.GetFullPath(folder);
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(Path.Combine(folder, scriptFile), script, ct);
            // cmd waits for the interpreter and writes its exit code, also when the script ends itself with exit.
            // The rename makes the code appear whole.
            await File.WriteAllTextAsync(Path.Combine(folder, "run.cmd"),
                "@echo off\r\nchcp 65001 >nul\r\n" + command + "\r\n" +
                $">\"%~dp0{BackgroundExitFile}.tmp\" echo %ERRORLEVEL%\r\n" +
                $"move /y \"%~dp0{BackgroundExitFile}.tmp\" \"%~dp0{BackgroundExitFile}\" >nul\r\n", new UTF8Encoding(false), ct);
            string dir = string.IsNullOrWhiteSpace(workingDir) || !Directory.Exists(workingDir) ? Path.GetTempPath() : workingDir;
            string cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            int pid = await Task.Run(() => StartDetached($"\"{cmd}\" /d /s /c \"\"{Path.Combine(folder, "run.cmd")}\"\"", dir,
                Path.Combine(folder, BackgroundOutputFile), appendOnly), ct);
            return new BackgroundShell(pid, StartTimeOf(pid) ?? DateTime.UtcNow, label);
        }

        /// <summary>When the process with this pid started, or null when there is none.</summary>
        public static DateTime? StartTimeOf(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return process.HasExited ? null : process.StartTime.ToUniversalTime();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
        }

        /// <summary>Whether this very process still runs, not a later one that got its pid.</summary>
        public static bool IsRunning(int pid, DateTime startedUtc) =>
            StartTimeOf(pid) is { } started && (started - startedUtc).Duration() < TimeSpan.FromSeconds(5);

        /// <summary>Ends a background script and everything it started. False when it is not running.</summary>
        public static bool Stop(int pid, DateTime startedUtc)
        {
            if (!IsRunning(pid, startedUtc)) return false;
            try
            {
                using var process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfoEx
        {
            public uint cb;
            public IntPtr lpReserved, lpDesktop, lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute;
            public uint dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInfo
        {
            public IntPtr hProcess, hThread;
            public uint dwProcessId, dwThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SecurityAttributes
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessW(string? lpApplicationName, StringBuilder lpCommandLine, IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment,
            string? lpCurrentDirectory, ref StartupInfoEx lpStartupInfo, out ProcessInfo lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            ref SecurityAttributes lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue,
            IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        // NOTE: do NOT add DETACHED_PROCESS (0x08) here. It tells the OS the child is a console process with no
        // console that cannot use std/console handles; PowerShell and bash expect a console, so the child
        // initializes and self-exits 0 before it ever reads its script. CREATE_NO_WINDOW gives a hidden-but-valid
        // console instead, and CREATE_BREAKAWAY_FROM_JOB already keeps the child out of any job object.
        private const uint CREATE_NO_WINDOW = 0x08000000, CREATE_BREAKAWAY_FROM_JOB = 0x01000000, EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        private const uint STARTF_USESTDHANDLES = 0x100, FILE_APPEND_DATA = 0x4, GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, SYNCHRONIZE = 0x100000;
        private const uint ShareAll = 0x7, OPEN_EXISTING = 3, OPEN_ALWAYS = 4;
        private static readonly IntPtr PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002;

        /// <summary>
        /// Starts a process that nothing of ours waits for or kills, with its output going to a file. It gets
        /// exactly its three standard handles: passing on every inheritable one would hand it the pipes of a
        /// script another agent is running, which then never sees the end of its output.
        /// </summary>
        private static int StartDetached(string commandLine, string workingDirectory, string outputFile, bool appendOnly)
        {
            var inheritable = new SecurityAttributes { nLength = Marshal.SizeOf<SecurityAttributes>(), bInheritHandle = true };
            // With append access only, every write goes to the end: a file cut short while the script runs stays short.
            using var output = CreateFileW(outputFile, appendOnly ? FILE_APPEND_DATA | SYNCHRONIZE : GENERIC_WRITE, ShareAll, ref inheritable, OPEN_ALWAYS, 0, IntPtr.Zero);
            if (output.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "The output file could not be opened.");
            using var input = CreateFileW("NUL", GENERIC_READ, ShareAll, ref inheritable, OPEN_EXISTING, 0, IntPtr.Zero);
            if (input.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

            IntPtr size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            IntPtr attributes = Marshal.AllocHGlobal(size), handles = Marshal.AllocHGlobal(2 * IntPtr.Size);
            bool initialized = false;
            try
            {
                Marshal.WriteIntPtr(handles, 0, output.DangerousGetHandle());
                Marshal.WriteIntPtr(handles, IntPtr.Size, input.DangerousGetHandle());
                initialized = InitializeProcThreadAttributeList(attributes, 1, 0, ref size);
                if (!initialized || !UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles,
                        2 * IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                var startup = new StartupInfoEx
                {
                    cb = (uint)Marshal.SizeOf<StartupInfoEx>(), dwFlags = STARTF_USESTDHANDLES, lpAttributeList = attributes,
                    hStdInput = input.DangerousGetHandle(), hStdOutput = output.DangerousGetHandle(), hStdError = output.DangerousGetHandle(),
                };
                // ACCESS_DENIED means a job object this process is in does not let a child leave it. Without
                // leaving, the script still outlives the call; only a host that ends its whole job takes it along.
                foreach (uint leave in new[] { CREATE_BREAKAWAY_FROM_JOB, 0u })
                {
                    if (CreateProcessW(null, new StringBuilder(commandLine), IntPtr.Zero, IntPtr.Zero, true,
                            CREATE_NO_WINDOW | EXTENDED_STARTUPINFO_PRESENT | leave, IntPtr.Zero, workingDirectory, ref startup, out var started))
                    {
                        CloseHandle(started.hThread);
                        CloseHandle(started.hProcess);
                        return (int)started.dwProcessId;
                    }
                    int error = Marshal.GetLastWin32Error();
                    if (leave == 0 || error != 5) throw new System.ComponentModel.Win32Exception(error, $"The script could not be started (Windows error {error}).");
                }
                throw new InvalidOperationException("The script could not be started.");
            }
            finally
            {
                if (initialized) DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
                Marshal.FreeHGlobal(handles);
            }
        }

        /// <summary>Resolves an executable name against PATH (and PATHEXT-less direct hit), else null.</summary>
        private static string? ResolveOnPath(string exe)
        {
            try
            {
                if (Path.IsPathRooted(exe) && File.Exists(exe)) return exe;
                string? pathEnv = Environment.GetEnvironmentVariable("PATH");
                if (string.IsNullOrEmpty(pathEnv)) return null;
                foreach (var dir in pathEnv.Split(Path.PathSeparator))
                {
                    if (string.IsNullOrWhiteSpace(dir)) continue;
                    try { string candidate = Path.Combine(dir.Trim(), exe); if (File.Exists(candidate)) return candidate; }
                    catch { }
                }
            }
            catch { }
            return null;
        }
    }
}
