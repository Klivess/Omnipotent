using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using Omnipotent.Data_Handling;

namespace Omnipotent.Services.Stratum
{
    /// <summary>
    /// Locates / installs the native CLI tools used by Stratum's Simulation Agent:
    ///   * gmsh         — STEP → mesh
    ///   * CalculiX ccx — FEA solver
    ///   * (OpenFOAM    — CFD; not auto-installable on Windows; status surfaced for UI only)
    ///
    /// The strategy is identical to <see cref="StratumPythonRunner"/>: prefer system-PATH binaries,
    /// fall back to a previously-installed self-contained copy under <c>StratumToolsDirectory</c>,
    /// and on Windows attempt a one-time download of the official binary archive. On non-Windows
    /// hosts, surface a clear error directing the user to install via their package manager.
    /// </summary>
    public class StratumToolManager
    {
        private const string GmshVersion = "4.13.1";
        private const string CalculixVersion = "2.20";
        public const string CalculixSha256Setting = "StratumCalculixArchiveSha256";

        private static readonly string GmshWinUrl = $"https://gmsh.info/bin/Windows/gmsh-{GmshVersion}-Windows64.zip";

        // The SHA-256 the Chocolatey gmsh 4.13.1 package pins for this same URL.
        private const string GmshWinSha256 = "2a98173869aa2bab77b19be361cfa371f6e4e826535e6386768c1b34ba30cd2e";

        // The CalculiX author's own site.
        private static readonly string CalculixWinUrl = $"https://www.dhondt.de/calculix_{CalculixVersion}_4win.zip";

        private readonly Func<Task<string>> calculixSha256;
        private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> versionProbes = new(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim installLock = new(1, 1);

        public string ToolsRoot { get; } = OmniPaths.GetPath(OmniPaths.GlobalPaths.StratumToolsDirectory);
        public string GmshDir => Path.Combine(ToolsRoot, "gmsh-" + GmshVersion);
        public string CalculixDir => Path.Combine(ToolsRoot, "calculix-" + CalculixVersion);

        /// <param name="calculixSha256">The SHA-256 the CalculiX archive must have. Nobody publishes one, so without it the archive is not installed.</param>
        public StratumToolManager(Func<Task<string>>? calculixSha256 = null)
        {
            this.calculixSha256 = calculixSha256 ?? (() => Task.FromResult(""));
            Directory.CreateDirectory(ToolsRoot);
        }

        // ── status ──
        /// <summary>Never waits for a tool to run: a version is null until its one background probe has answered.</summary>
        public ToolsStatus Status()
        {
            var gmsh = ResolveGmsh();
            var ccx = ResolveCalculix();
            return new ToolsStatus
            {
                GmshPath = gmsh,
                GmshVersion = gmsh != null ? KnownVersion(gmsh, exe => TryGetVersion(exe, "--version")) : null,
                CalculixPath = ccx,
                // ccx prints version banner to stdout/stderr when run with no input; bounded probe.
                CalculixVersion = ccx != null ? KnownVersion(ccx, TryGetCcxVersion) : null,
                OpenFoamConfigured = false, // Phase 4: not auto-installed.
            };
        }

        // One probe per executable, repeated only if the file changes.
        internal string? KnownVersion(string exe, Func<string, string?> probe)
        {
            var task = versionProbes.GetOrAdd($"{exe}|{File.GetLastWriteTimeUtc(exe).Ticks}", _ => new(() => Task.Run(() => probe(exe)))).Value;
            return task.IsCompletedSuccessfully ? task.Result : null;
        }

        public string ResolveGmshOrThrow() => ResolveGmsh() ?? throw new Exception("gmsh not installed. Trigger /stratum/tools/install or call EnsureGmshAsync first.");
        public string ResolveCalculixOrThrow() => ResolveCalculix() ?? throw new Exception("CalculiX (ccx) not installed. Trigger /stratum/tools/install or call EnsureCalculixAsync first.");

        // ── ensure (lazy install) ──

        public async Task EnsureGmshAsync(Action<string> progress, CancellationToken ct)
        {
            if (ResolveGmsh() != null) return;
            await installLock.WaitAsync(ct);
            try
            {
                if (ResolveGmsh() != null) return;
                if (!OperatingSystem.IsWindows())
                    throw new Exception("gmsh auto-install is only implemented on Windows. Install gmsh via your package manager and ensure it is on PATH.");

                progress($"Downloading gmsh {GmshVersion} (~25 MB)…");
                string zip = Path.Combine(ToolsRoot, $"gmsh-{GmshVersion}.zip");
                await DownloadAsync(GmshWinUrl, zip, ct);
                await VerifyArchiveAsync(zip, GmshWinSha256, ct);

                progress("Extracting gmsh…");
                if (Directory.Exists(GmshDir)) Directory.Delete(GmshDir, true);
                Directory.CreateDirectory(GmshDir);
                ZipFile.ExtractToDirectory(zip, GmshDir, true);
                File.Delete(zip);

                if (ResolveGmsh() == null)
                    throw new Exception("gmsh extracted but gmsh.exe could not be located.");
                progress("gmsh installed.");
            }
            finally { installLock.Release(); }
        }

        public async Task EnsureCalculixAsync(Action<string> progress, CancellationToken ct)
        {
            if (ResolveCalculix() != null) return;
            await installLock.WaitAsync(ct);
            try
            {
                if (ResolveCalculix() != null) return;
                if (!OperatingSystem.IsWindows())
                    throw new Exception("CalculiX auto-install is only implemented on Windows. Install ccx via your package manager.");

                string expectedHash = ((await calculixSha256()) ?? "").Trim();
                if (expectedHash.Length == 0)
                    throw new Exception($"CalculiX is not installed automatically: its author publishes no checksum to verify the download against. Put ccx.exe on PATH or under {CalculixDir}, or save the SHA-256 of {CalculixWinUrl} in the {CalculixSha256Setting} setting.");

                progress($"Downloading CalculiX {CalculixVersion} (~30 MB)…");
                string zip = Path.Combine(ToolsRoot, $"calculix-{CalculixVersion}.zip");
                await DownloadAsync(CalculixWinUrl, zip, ct);
                await VerifyArchiveAsync(zip, expectedHash, ct);

                progress("Extracting CalculiX…");
                if (Directory.Exists(CalculixDir)) Directory.Delete(CalculixDir, true);
                Directory.CreateDirectory(CalculixDir);
                ZipFile.ExtractToDirectory(zip, CalculixDir, true);
                File.Delete(zip);

                if (ResolveCalculix() == null)
                    throw new Exception("CalculiX extracted but ccx.exe could not be located.");
                progress("CalculiX installed.");
            }
            finally { installLock.Release(); }
        }

        // ── resolution ──

        private string? ResolveGmsh()
        {
            // 1. System PATH.
            string? sys = WhichOnPath(OperatingSystem.IsWindows() ? "gmsh.exe" : "gmsh");
            if (sys != null) return sys;
            // 2. Local install.
            if (Directory.Exists(GmshDir))
            {
                var found = Directory.EnumerateFiles(GmshDir, OperatingSystem.IsWindows() ? "gmsh.exe" : "gmsh", SearchOption.AllDirectories).FirstOrDefault();
                if (found != null) return found;
            }
            return null;
        }

        private string? ResolveCalculix()
        {
            string exeName = OperatingSystem.IsWindows() ? "ccx.exe" : "ccx";
            string? sys = WhichOnPath(exeName);
            if (sys != null) return sys;
            // CalculiX Windows zip lays out as bin/ccx*.exe — name varies slightly by build.
            if (Directory.Exists(CalculixDir))
            {
                foreach (var path in Directory.EnumerateFiles(CalculixDir, "ccx*.exe", SearchOption.AllDirectories))
                {
                    return path;
                }
                if (!OperatingSystem.IsWindows())
                {
                    var fallback = Directory.EnumerateFiles(CalculixDir, "ccx*", SearchOption.AllDirectories).FirstOrDefault();
                    if (fallback != null) return fallback;
                }
            }
            return null;
        }

        // ── helpers ──
        private static string? WhichOnPath(string exeName)
        {
            string? path = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(path)) return null;
            foreach (var dir in path.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                string full;
                try { full = Path.Combine(dir, exeName); } catch { continue; }
                if (File.Exists(full)) return full;
            }
            return null;
        }

        private static async Task DownloadAsync(string url, string dest, CancellationToken ct)
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true })
            {
                Timeout = TimeSpan.FromMinutes(15),
            };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Stratum/1.0");
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            await using var fs = File.Create(dest);
            await resp.Content.CopyToAsync(fs, ct);
        }

        /// <summary>Deletes the archive and throws unless its SHA-256 is the expected one. Runs before anything is extracted.</summary>
        internal static async Task VerifyArchiveAsync(string path, string expectedSha256, CancellationToken ct)
        {
            string actual;
            await using (var fs = File.OpenRead(path)) actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
            if (string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase)) return;
            File.Delete(path);
            throw new Exception($"{Path.GetFileName(path)} was not installed: its SHA-256 is {actual.ToLowerInvariant()}, expected {expectedSha256.ToLowerInvariant()}.");
        }

        private static string? TryGetVersion(string exe, string arg)
        {
            try
            {
                var psi = new ProcessStartInfo(exe, arg)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var p = Process.Start(psi);
                if (p == null) return null;
                if (!p.WaitForExit(5000)) { try { p.Kill(true); } catch { } return null; }
                string s = (p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd()).Trim();
                return string.IsNullOrEmpty(s) ? null : s.Split('\n')[0].Trim();
            }
            catch { return null; }
        }

        private static string? TryGetCcxVersion(string exe)
        {
            // ccx with no args prints "You are using an executable made on <date>\n Usage: CalculiX.exe -i jobname"
            try
            {
                var psi = new ProcessStartInfo(exe)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var p = Process.Start(psi);
                if (p == null) return null;
                if (!p.WaitForExit(5000)) { try { p.Kill(true); } catch { } return null; }
                string s = (p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd()).Trim();
                if (string.IsNullOrEmpty(s)) return null;
                var firstLine = s.Split('\n')[0].Trim();
                return string.IsNullOrEmpty(firstLine) ? "ccx" : firstLine;
            }
            catch { return null; }
        }
    }

    public class ToolsStatus
    {
        public string? GmshPath;
        public string? GmshVersion;
        public string? CalculixPath;
        public string? CalculixVersion;
        public bool OpenFoamConfigured;
    }
}
