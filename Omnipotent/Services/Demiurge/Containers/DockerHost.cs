using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>Docker Desktop's processes on this computer. The oldest one tells when this run of it
    /// began: it opens more of them later, for its window.</summary>
    internal sealed record DockerProcesses(int Count, DateTime? OldestStartUtc)
    {
        public static readonly DockerProcesses None = new(0, null);
        public bool Running => Count > 0;
    }

    /// <summary>What WSL said. <see cref="Answers"/> is false when it hung. Without a real listing
    /// (<see cref="Listed"/>) an empty <see cref="RunningDistros"/> means unknown, not none.</summary>
    internal sealed record WslState(bool Answers, string Status, bool Listed, IReadOnlyList<string> RunningDistros);

    /// <summary>Facts gathered after a failed start, for the reason shown to people and the log.</summary>
    internal sealed record DockerHostFacts(
        string DockerVersion, int WindowsBuild, WslState Wsl, double? FreeDiskGB, double? FreeMemoryGB,
        string Services, IReadOnlyList<string> DockerLog, bool DockerRunning);

    /// <summary>Everything recovery does to, or asks of, the computer Docker runs on. An interface so the
    /// order and the limits of recovery can be tested without a computer to break.</summary>
    internal interface IDockerHost
    {
        DateTime UtcNow { get; }
        DateTime BootedUtc { get; }
        Task DelayAsync(TimeSpan time, CancellationToken ct);

        string? FindDockerDesktop();
        /// <summary>Null when it was installed, else why not.</summary>
        Task<string?> InstallDockerAsync(CancellationToken ct);
        DockerProcesses GetDockerProcesses();
        Task StartDockerAsync(string exe, CancellationToken ct);
        /// <summary>Ends Docker Desktop's processes and stops its Windows service.</summary>
        Task StopDockerAsync(CancellationToken ct);

        Task<WslState> GetWslAsync(CancellationToken ct);
        /// <summary>Whether a program in that distro still runs, i.e. someone could be using it.</summary>
        Task<bool> DistroAnswersAsync(string distro, CancellationToken ct);
        Task TerminateDistroAsync(string distro, CancellationToken ct);
        /// <summary>Stops the whole WSL virtual machine; false when WSL did not finish doing so.</summary>
        Task<bool> ShutDownWslAsync(CancellationToken ct);
        /// <summary>Restarts WSL's own Windows service, also when it hangs.</summary>
        Task<string> RestartWslServiceAsync(CancellationToken ct);
        /// <summary>Restarts the Windows service that runs WSL's virtual machine. Does nothing while
        /// other virtual machines run.</summary>
        Task<string> RestartVirtualMachineServiceAsync(CancellationToken ct);

        /// <summary>One-time repairs of WSL itself. A text means Windows must restart before Docker can run.</summary>
        Task<string?> RepairWslPackageAsync(string wslStatus, CancellationToken ct);
        string? CapMemory();
        double? FreeMemoryGB();
        /// <summary>Has Docker's Linux machine give back the memory it only keeps read files in.</summary>
        Task<bool> ReleaseDockerMemoryAsync(CancellationToken ct);
        Task<DockerHostFacts> GetFactsAsync(string dockerExe, WslState wsl, CancellationToken ct);

        string? ReadState();
        void WriteState(string json);
    }

    [SupportedOSPlatform("windows")]
    internal sealed class WindowsDockerHost : IDockerHost
    {
        private static readonly string StateDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Omnipotent", "DockerRecovery");
        private static readonly string Wsl = Path.Combine(Environment.SystemDirectory, "wsl.exe");
        private readonly Action<string> log;

        public WindowsDockerHost(Action<string> log) => this.log = log;

        public DateTime UtcNow => DateTime.UtcNow;
        public DateTime BootedUtc => DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        public Task DelayAsync(TimeSpan time, CancellationToken ct) => Task.Delay(time, ct);

        // ── Docker Desktop ──

        public string? FindDockerDesktop()
        {
            foreach (var root in new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetEnvironmentVariable("ProgramW6432"),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            })
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                string candidate = Path.Combine(root, "Docker", "Docker", "Docker Desktop.exe");
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }

        public async Task<string?> InstallDockerAsync(CancellationToken ct)
        {
            var result = await RunAsync("winget", new[]
            {
                "install", "-e", "--id", "Docker.DockerDesktop", "--silent", "--disable-interactivity",
                "--accept-package-agreements", "--accept-source-agreements",
            }, TimeSpan.FromMinutes(20), ct);
            return result.ExitCode == 0 ? null : $"exit {result.ExitCode}: {result.Output}";
        }

        // The window, the engine's Windows half and its helpers. The command line tools people and agents
        // run (docker.exe, docker-compose.exe) are left out: ending those repairs nothing.
        private static readonly string[] DockerProcessNames =
        {
            "Docker Desktop", "com.docker.backend", "com.docker.proxy", "com.docker.dev-envs", "com.docker.build",
            "com.docker.extensions", "com.docker.wsl-distro-proxy", "com.docker.vpnkit", "vpnkit", "vpnkit-bridge",
            "docker-index", "docker-mutagen", "com.docker.service",
        };

        public DockerProcesses GetDockerProcesses()
        {
            int count = 0;
            DateTime? oldest = null;
            foreach (string name in new[] { "Docker Desktop", "com.docker.backend" })
                foreach (var process in Process.GetProcessesByName(name))
                    using (process)
                    {
                        count++;
                        try
                        {
                            var started = process.StartTime.ToUniversalTime();
                            if (oldest == null || started < oldest) oldest = started;
                        }
                        catch { } // another account's process; its age is unknown
                    }
            return new DockerProcesses(count, oldest);
        }

        public async Task StartDockerAsync(string exe, CancellationToken ct)
        {
            // An older Docker Desktop needs its service and asks on the screen for permission to start it,
            // where nobody is looking. A newer one runs without it, so a refusal here is no failure.
            await PowerShellAsync("Start-Service -Name 'com.docker.service' -ErrorAction SilentlyContinue", TimeSpan.FromSeconds(45), ct);
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden })?.Dispose();
        }

        public async Task StopDockerAsync(CancellationToken ct)
        {
            // The service first, so it does not start again what is being ended. A service that hangs in
            // "Stopping" is ended with the rest below.
            var stopped = await PowerShellAsync(
                "$s = Get-Service -Name 'com.docker.service' -ErrorAction SilentlyContinue; " +
                "if (!$s) { 'absent'; exit 0 }; if ($s.Status -eq 'Stopped') { 'stopped'; exit 0 }; " +
                "Stop-Service -Name 'com.docker.service' -Force -NoWait -ErrorAction Stop; " +
                "try { $s.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20)); 'stopped' } catch { 'did not stop in 20 s' }",
                TimeSpan.FromSeconds(45), ct);
            if (stopped.ExitCode != 0 || stopped.Output.Contains("did not stop", StringComparison.Ordinal))
                log($"Docker recovery: Docker's Windows service did not stop cleanly ({OneLine(stopped.Output, 200)}).");

            var survivors = new List<string>();
            for (int round = 0; round < 3; round++)
            {
                survivors.Clear();
                foreach (string name in DockerProcessNames)
                    foreach (var process in Process.GetProcessesByName(name))
                        using (process)
                        {
                            try
                            {
                                process.Kill(entireProcessTree: true);
                                if (!process.WaitForExit(5_000)) survivors.Add(name);
                            }
                            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException)
                            {
                                try { if (!process.HasExited) survivors.Add(name); } catch { survivors.Add(name); }
                            }
                        }
                if (survivors.Count == 0) break;
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            if (survivors.Count > 0) log($"Docker recovery: could not end {string.Join(", ", survivors.Distinct())}.");
        }

        // ── WSL ──

        public async Task<WslState> GetWslAsync(CancellationToken ct)
        {
            var status = new List<string>();
            foreach (string wsl in new[] { Wsl, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WSL", "wsl.exe") }
                .Where(File.Exists))
            {
                var result = await RunAsync(wsl, new[] { "--status" }, TimeSpan.FromSeconds(20), ct);
                status.Add($"{wsl} --status (exit {result.ExitCode}): {result.Output}");
            }
            if (status.Count == 0) return new WslState(false, "wsl.exe not found", false, Array.Empty<string>());
            var list = await RunAsync(Wsl, new[] { "-l", "-v" }, TimeSpan.FromSeconds(20), ct);
            // A computer with no distro at all exits with an error but did answer; only a hang did not.
            bool answers = !IsTimeout(list);
            status.Add($"distros (exit {list.ExitCode}): {list.Output}");
            bool listed = list.ExitCode == 0 && ContainerDependencyBootstrapper.IsDistroListing(list.Output);
            return new WslState(answers, string.Join(" | ", status), listed,
                listed ? ContainerDependencyBootstrapper.ParseRunningDistros(list.Output) : Array.Empty<string>());
        }

        public async Task<bool> DistroAnswersAsync(string distro, CancellationToken ct) =>
            (await RunAsync(Wsl, new[] { "-d", distro, "-e", "true" }, TimeSpan.FromSeconds(15), ct)).ExitCode == 0;

        public Task TerminateDistroAsync(string distro, CancellationToken ct) =>
            RunAsync(Wsl, new[] { "--terminate", distro }, TimeSpan.FromSeconds(30), ct);

        public async Task<bool> ShutDownWslAsync(CancellationToken ct) =>
            (await RunAsync(Wsl, new[] { "--shutdown" }, TimeSpan.FromSeconds(60), ct)).ExitCode == 0;

        // WSL's service is LxssManager in Windows itself and WslService in the separate package. When it
        // hangs it does not stop on request, so its process is ended, if no other service shares it.
        private const string RestartServiceScript =
            "function Restart-Hung($name) { " +
            "$s = Get-Service -Name $name -ErrorAction SilentlyContinue; if (!$s) { return }; " +
            "$own = Get-CimInstance Win32_Service -Filter \"Name='$name'\"; " +
            "if ($s.Status -ne 'Stopped') { " +
            "Stop-Service -Name $name -Force -NoWait -ErrorAction SilentlyContinue; " +
            "try { $s.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(20)) } catch { " +
            "$sharing = @(Get-CimInstance Win32_Service -Filter \"ProcessId=$($own.ProcessId)\"); " +
            "if ($own.ProcessId -gt 0 -and $sharing.Count -eq 1) { Stop-Process -Id $own.ProcessId -Force -ErrorAction SilentlyContinue; Start-Sleep 2 } } }; " +
            "try { Start-Service -Name $name -ErrorAction Stop; \"$name restarted\" } catch { \"$name did not start: $($_.Exception.Message)\" } }; ";

        public async Task<string> RestartWslServiceAsync(CancellationToken ct) => OneLine((await PowerShellAsync(
            RestartServiceScript + "Restart-Hung 'LxssManager'; Restart-Hung 'WslService'", TimeSpan.FromSeconds(90), ct)).Output, 300);

        public async Task<string> RestartVirtualMachineServiceAsync(CancellationToken ct) => OneLine((await PowerShellAsync(
            RestartServiceScript +
            "$others = @(Get-CimInstance -Namespace root/virtualization/v2 -ClassName Msvm_ComputerSystem -ErrorAction SilentlyContinue | " +
            "Where-Object { $_.Name -match '^[0-9A-Fa-f-]{36}$' -and $_.EnabledState -ne 3 }); " +
            "if ($others.Count -gt 0) { \"left alone: $($others.Count) other virtual machine(s) are on\"; exit 0 }; " +
            // The worker of a virtual machine that never stopped keeps its disk locked for the next one.
            "Get-Process -Name vmwp -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue; " +
            "Restart-Hung 'vmcompute'", TimeSpan.FromSeconds(90), ct)).Output, 300);

        public Task<string?> RepairWslPackageAsync(string wslStatus, CancellationToken ct) =>
            WslHostCompatibility.RepairIncompatiblePackageAsync(wslStatus, StateDirectory, log, ct);

        public string? CapMemory() => WslHostCompatibility.EnsureMemoryCap(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

        // ── facts ──

        public async Task<DockerHostFacts> GetFactsAsync(string dockerExe, WslState wsl, CancellationToken ct)
        {
            string version;
            try { version = FileVersionInfo.GetVersionInfo(dockerExe).FileVersion ?? "?"; } catch { version = "?"; }
            var services = await PowerShellAsync(
                "(Get-Service -Name com.docker.service,LxssManager,WslService,vmcompute -ErrorAction SilentlyContinue | " +
                "ForEach-Object { \"$($_.Name) $($_.Status)\" }) -join ', '", TimeSpan.FromSeconds(20), ct);
            return new DockerHostFacts(version, Environment.OSVersion.Version.Build, wsl, FreeDiskGB(), FreeMemoryGB(),
                OneLine(services.Output, 300), ReadDockerLog(), GetDockerProcesses().Running);
        }

        /// <summary>The fuller of the two drives Docker writes to: Windows' and the one with its data.</summary>
        private static double? FreeDiskGB()
        {
            double? least = null;
            foreach (string folder in new[] { Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) })
                try
                {
                    double free = new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace / (1024.0 * 1024 * 1024);
                    if (least == null || free < least) least = free;
                }
                catch { }
            return least;
        }

        public async Task<bool> ReleaseDockerMemoryAsync(CancellationToken ct) =>
            (await RunAsync(Wsl, new[] { "-d", "docker-desktop", "-u", "root", "-e", "sh", "-c",
                "echo 1 > /proc/sys/vm/drop_caches; echo 1 > /proc/sys/vm/compact_memory" }, TimeSpan.FromSeconds(30), ct)).ExitCode == 0;

        public double? FreeMemoryGB()
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return GlobalMemoryStatusEx(ref status) ? status.AvailablePhysical / (1024.0 * 1024 * 1024) : null;
        }

        /// <summary>The last complaints in Docker Desktop's own log, newest last.</summary>
        private static List<string> ReadDockerLog()
        {
            var found = new List<string>();
            try
            {
                string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Docker");
                var files = new[] { root, Path.Combine(root, "log", "host") }.Where(Directory.Exists)
                    .SelectMany(folder => new DirectoryInfo(folder).EnumerateFiles("*"))
                    .Where(f => f.Name is "log.txt" or "com.docker.backend.exe.log" or "Docker Desktop.exe.log" or "com.docker.service.log")
                    .OrderByDescending(f => f.LastWriteTimeUtc).Take(2);
                foreach (var file in files)
                {
                    using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    stream.Seek(-Math.Min(stream.Length, 256 * 1024), SeekOrigin.End);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    found.AddRange(DockerLogComplaints(reader.ReadToEnd()));
                }
            }
            catch { } // the log is a help, never a condition
            return found.Distinct(StringComparer.Ordinal).TakeLast(6).ToList();
        }

        /// <summary>Pure: the lines of a Docker Desktop log that report something going wrong, without
        /// their timestamps, repeated ones once.</summary>
        internal static List<string> DockerLogComplaints(string text)
        {
            var complaints = new List<string>();
            foreach (string raw in text.Split('\n'))
            {
                if (!System.Text.RegularExpressions.Regex.IsMatch(raw, @"\b(error|fatal|failed|failure|exception|cannot|HCS_E_\w+|0x8\w{7})\b",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)) continue;
                string line = System.Text.RegularExpressions.Regex.Replace(raw, @"^\s*(\[[^\]]{0,60}\]\s*)+", "").Trim();
                if (line.Length < 12) continue;
                line = OneLine(line, 260);
                complaints.Remove(line);
                complaints.Add(line);
            }
            return complaints.TakeLast(6).ToList();
        }

        // ── state ──

        public string? ReadState()
        {
            try { string path = Path.Combine(StateDirectory, "state.json"); return File.Exists(path) ? File.ReadAllText(path) : null; }
            catch { return null; }
        }

        public void WriteState(string json)
        {
            try
            {
                Directory.CreateDirectory(StateDirectory);
                string path = Path.Combine(StateDirectory, "state.json"), pending = path + ".new";
                File.WriteAllText(pending, json);
                File.Move(pending, path, overwrite: true);
            }
            catch (Exception ex) { log($"Docker recovery: could not save its state ({ex.Message}); a restart of Omnipotent would begin it again."); }
        }

        // ── plumbing ──

        private static bool IsTimeout((int ExitCode, string Output) result) =>
            result.ExitCode == -1 && result.Output.StartsWith("Timed out", StringComparison.Ordinal);

        private static Task<(int ExitCode, string Output)> RunAsync(string exe, string[] arguments, TimeSpan budget, CancellationToken ct) =>
            ContainerDependencyBootstrapper.RunProcessAsync(exe, arguments, budget, ct);

        private static Task<(int ExitCode, string Output)> PowerShellAsync(string script, TimeSpan budget, CancellationToken ct) =>
            RunAsync(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                new[] { "-NoProfile", "-NonInteractive", "-Command", script }, budget, ct);

        internal static string OneLine(string text, int max)
        {
            string line = System.Text.RegularExpressions.Regex.Replace(text.Replace("\0", ""), @"\s+", " ").Trim();
            return line.Length <= max ? line : line[..max] + "…";
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatus
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile, TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    }
}
