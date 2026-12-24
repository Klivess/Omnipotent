using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Omnipotent.Services.KliveTechHub
{
    /// <summary>
    /// The firmware compiler the server installs for itself: a pinned arduino-cli (kept only after its
    /// SHA-256 matches), the ESP32 board package, the Arduino libraries KliveTech sketches use, and the
    /// KliveTech library from GitHub. It has its own folders, so an Arduino IDE on the same machine is
    /// neither used nor changed. An interrupted install carries on from where it stopped.
    /// </summary>
    internal sealed class KliveTechToolchain
    {
        internal const string CliVersion = "1.6.1";
        internal const string Esp32CoreVersion = "3.3.11";
        private const string CliFile = "arduino-cli_" + CliVersion + "_Windows_64bit.zip";
        private const string CliUrl =
            "https://github.com/arduino/arduino-cli/releases/download/v" + CliVersion + "/" + CliFile;
        private const string CliSha256 = "af2575009a30a0e7963985322857c8ec2439f8ed026c06f293219ee314f99d87";
        private const string Esp32IndexUrl =
            "https://espressif.github.io/arduino-esp32/package_esp32_index.json";
        private const string LibraryZipUrl =
            "https://codeload.github.com/Klivess/KliveTech-Ecosystem/zip/refs/heads/master";
        private const string LibraryFolderName = "KliveTech_Ecosystem";
        private const int KeptLibraryVersions = 3;

        /// <summary>Exact versions, so a build does not change because a library published a new release.</summary>
        internal static readonly string[] Libraries =
        {
            "ArduinoJson@7.4.3",
            "WebSockets@2.7.2",
            "Adafruit BusIO@1.17.4",
            "Adafruit GFX Library@1.12.6",
            "Adafruit SSD1306@2.5.17",
            "Async TCP@3.6.1",
            "ESP Async WebServer@3.12.1",
            "ElegantOTA@4.0.0"
        };

        private static readonly TimeSpan IndexTimeout = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(90);
        private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);

        internal sealed record CommandResult(int ExitCode, string Output);
        internal delegate Task<CommandResult> CommandRunner(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken token);
        internal sealed record LibraryCopy(string Path, string Description);

        private readonly string root;
        private readonly Action<string> log;
        private readonly HttpMessageHandler? handler;
        private readonly CommandRunner run;
        private readonly CancellationToken lifetime;
        private readonly object installLock = new();
        private readonly SemaphoreSlim libraryGate = new(1, 1);
        private Task? install;
        private volatile string phase = string.Empty;
        private volatile string problem = string.Empty;
        private DateTime lastFailureUtc = DateTime.MinValue;

        /// <param name="lifetime">Ends an install in progress, when the service stops.</param>
        /// <param name="handler">Where downloads go (tests); the internet when null.</param>
        /// <param name="runner">What runs arduino-cli (tests); a real process when null.</param>
        public KliveTechToolchain(
            string rootDirectory,
            Action<string>? log,
            CancellationToken lifetime,
            HttpMessageHandler? handler = null,
            CommandRunner? runner = null)
        {
            root = Path.GetFullPath(rootDirectory);
            this.log = log ?? (_ => { });
            this.lifetime = lifetime;
            this.handler = handler;
            run = runner ?? RunProcessAsync;
        }

        /// <summary>
        /// A short path outside the SavedData tree: the ESP32 package nests deeply, and its compiler
        /// cannot open paths over 260 characters. Per-user, so no other account can swap the programs.
        /// </summary>
        public static string DefaultRoot(string fallbackDirectory)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrWhiteSpace(local)
                ? Path.Combine(fallbackDirectory, "Toolchain")
                : Path.Combine(local, "KliveTechToolchain");
        }

        public string ExecutablePath => Path.Combine(root, "cli-" + CliVersion, "arduino-cli.exe");
        public string ConfigPath => Path.Combine(root, "arduino-cli.yaml");
        private string MarkerPath => Path.Combine(root, "installed.txt");
        private string LibraryRoot => Path.Combine(root, "klivetech");
        private string CurrentLibraryPath => Path.Combine(LibraryRoot, "current.txt");

        private static string InstalledSpecification =>
            $"arduino-cli {CliVersion}\nesp32 {Esp32CoreVersion}\n{string.Join('\n', Libraries)}\n";

        public bool Installed
        {
            get
            {
                try
                {
                    return File.Exists(ExecutablePath) && File.Exists(ConfigPath) &&
                        File.Exists(MarkerPath) && File.ReadAllText(MarkerPath) == InstalledSpecification;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }
        }

        public bool Installing
        {
            get { lock (installLock) { return install is { IsCompleted: false }; } }
        }

        /// <summary>The part being installed now; empty when nothing is.</summary>
        public string Phase => phase;

        /// <summary>Why the last install failed; empty when it did not.</summary>
        public string Problem => problem;

        /// <summary>
        /// Installs whatever is missing. Everyone who asks shares one install, and giving up waiting
        /// (a cancelled build) does not stop it.
        /// </summary>
        public Task EnsureInstalledAsync(CancellationToken wait)
        {
            if (Installed)
            {
                return Task.CompletedTask;
            }
            lock (installLock)
            {
                if (install == null || install.IsCompleted)
                {
                    install = Task.Run(InstallAsync, CancellationToken.None);
                }
                return install.WaitAsync(wait);
            }
        }

        /// <summary>Starts an install without waiting for it, unless one failed within the hour.</summary>
        public void InstallInBackground()
        {
            if (Installed || Installing || lifetime.IsCancellationRequested ||
                DateTime.UtcNow - lastFailureUtc < RetryAfterFailure)
            {
                return;
            }
            // The failure is kept in Problem and logged, so there is nothing left to observe here.
            _ = EnsureInstalledAsync(CancellationToken.None).ContinueWith(
                task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }

        private async Task InstallAsync()
        {
            try
            {
                problem = string.Empty;
                log($"Installing the KliveTech firmware toolchain in {root}.");
                Directory.CreateDirectory(root);

                if (!File.Exists(ExecutablePath))
                {
                    phase = $"arduino-cli {CliVersion}";
                    await InstallCliAsync();
                }
                await WriteConfigAsync();

                phase = "the list of boards and libraries";
                await RunCliAsync(IndexTimeout, "core", "update-index");
                await RunCliAsync(IndexTimeout, "lib", "update-index");

                phase = $"the ESP32 board package {Esp32CoreVersion} (the largest part)";
                log($"KliveTech firmware toolchain: installing {phase}.");
                await RunCliAsync(InstallTimeout, "core", "install", $"esp32:esp32@{Esp32CoreVersion}");

                phase = "the Arduino libraries";
                await RunCliAsync(InstallTimeout, new[] { "lib", "install", "--no-deps" }.Concat(Libraries).ToArray());

                // The downloaded archives are not needed once unpacked. Failing to delete them is harmless.
                phase = "the last step";
                await run(ExecutablePath, CliArguments("cache", "clean"), IndexTimeout, lifetime);

                await File.WriteAllTextAsync(MarkerPath, InstalledSpecification, lifetime);
                log("The KliveTech firmware toolchain is installed.");
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastFailureUtc = DateTime.UtcNow;
                problem = $"Could not install {(phase.Length == 0 ? "the toolchain" : phase)}: {ex.Message}";
                log("KliveTech firmware toolchain: " + problem);
                throw new InvalidOperationException(problem, ex);
            }
            finally
            {
                phase = string.Empty;
            }
        }

        private async Task InstallCliAsync()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
                RuntimeInformation.OSArchitecture != Architecture.X64)
            {
                throw new PlatformNotSupportedException(
                    "automatic installation supports 64-bit Windows only. Install arduino-cli and set KliveTechArduinoCliPath.");
            }

            byte[] zip = await DownloadAsync(CliUrl, lifetime);
            if (!Convert.ToHexString(SHA256.HashData(zip)).Equals(CliSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"{CliFile} did not match its expected SHA-256.");
            }

            string directory = Path.GetDirectoryName(ExecutablePath)!;
            Directory.CreateDirectory(directory);
            string staged = Path.Combine(directory, "arduino-cli.tmp");
            using (ZipArchive archive = new(new MemoryStream(zip), ZipArchiveMode.Read))
            {
                ZipArchiveEntry entry = archive.GetEntry("arduino-cli.exe")
                    ?? throw new InvalidDataException($"{CliFile} has no arduino-cli.exe.");
                entry.ExtractToFile(staged, overwrite: true);
            }
            File.Move(staged, ExecutablePath, overwrite: true);
        }

        private Task WriteConfigAsync()
        {
            static string Quote(string path) => "'" + path.Replace("'", "''") + "'";
            string yaml =
                "board_manager:\n" +
                "  additional_urls:\n" +
                $"    - {Esp32IndexUrl}\n" +
                "directories:\n" +
                $"  data: {Quote(Path.Combine(root, "data"))}\n" +
                $"  downloads: {Quote(Path.Combine(root, "downloads"))}\n" +
                $"  user: {Quote(Path.Combine(root, "user"))}\n" +
                "build_cache:\n" +
                $"  path: {Quote(Path.Combine(root, "cache"))}\n" +
                "network:\n" +
                "  connection_timeout: 1800s\n" +
                "updater:\n" +
                "  enable_notification: false\n";
            return File.WriteAllTextAsync(ConfigPath, yaml, new UTF8Encoding(false), lifetime);
        }

        private string[] CliArguments(params string[] arguments) =>
            new[] { "--config-file", ConfigPath, "--no-color" }.Concat(arguments).ToArray();

        private async Task RunCliAsync(TimeSpan timeout, params string[] arguments)
        {
            CommandResult result = await run(ExecutablePath, CliArguments(arguments), timeout, lifetime);
            if (result.ExitCode != 0)
            {
                string[] lines = result.Output.Split(
                    '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                string reason = string.Join(" ", lines.TakeLast(3));
                throw new InvalidOperationException(
                    $"arduino-cli {arguments[0]} {arguments[1]} failed: " +
                    (reason.Length == 0 ? $"exit code {result.ExitCode}." : reason[..Math.Min(reason.Length, 400)]));
            }
        }

        /// <summary>
        /// The newest KliveTech library from GitHub. If GitHub cannot be reached, the copy from last
        /// time is used and the description says so. Each version has its own folder, so a build that is
        /// already running keeps the one it started with.
        /// </summary>
        public async Task<LibraryCopy> GetLibraryAsync(CancellationToken token)
        {
            await libraryGate.WaitAsync(token);
            try
            {
                try
                {
                    return await DownloadLibraryAsync(token);
                }
                catch (Exception ex) when (!token.IsCancellationRequested &&
                    ex is HttpRequestException or IOException or InvalidDataException or
                        UnauthorizedAccessException or OperationCanceledException)
                {
                    LibraryCopy? previous = ReadCurrentLibrary();
                    if (previous == null)
                    {
                        throw new InvalidOperationException(
                            $"The KliveTech library could not be downloaded: {ex.Message}", ex);
                    }
                    log($"KliveTech library update failed ({ex.Message}); building with the previous copy.");
                    return previous with
                    {
                        Description = previous.Description + " (GitHub could not be reached, so this may be out of date)"
                    };
                }
            }
            finally
            {
                libraryGate.Release();
            }
        }

        /// <summary>Whether a build has a KliveTech library to use without downloading one.</summary>
        public bool HasLibrary => ReadCurrentLibrary() != null;

        private async Task<LibraryCopy> DownloadLibraryAsync(CancellationToken token)
        {
            byte[] zip = await DownloadAsync(LibraryZipUrl, token);
            using ZipArchive archive = new(new MemoryStream(zip), ZipArchiveMode.Read);
            // GitHub puts the commit in the archive's comment.
            string commit = archive.Comment.Trim();
            string version = commit.Length == 40 && commit.All(char.IsAsciiHexDigit)
                ? commit[..12].ToLowerInvariant()
                : Convert.ToHexString(SHA256.HashData(zip))[..12].ToLowerInvariant();

            string versionDirectory = Path.Combine(LibraryRoot, version);
            if (DescribeLibrary(version) == null)
            {
                string staging = Path.Combine(LibraryRoot, "staging");
                DeleteDirectory(staging);
                Directory.CreateDirectory(staging);
                archive.ExtractToDirectory(staging);
                string source = Directory.EnumerateDirectories(staging)
                    .FirstOrDefault(path => File.Exists(Path.Combine(path, "library.properties")))
                    ?? throw new InvalidDataException("the downloaded archive has no library.properties.");
                DeleteDirectory(versionDirectory);
                Directory.CreateDirectory(versionDirectory);
                Directory.Move(source, Path.Combine(versionDirectory, LibraryFolderName));
                DeleteDirectory(staging);
            }

            await File.WriteAllTextAsync(CurrentLibraryPath, version, token);
            DeleteOldLibraries(version);
            return DescribeLibrary(version)
                ?? throw new InvalidDataException("the downloaded KliveTech library is incomplete.");
        }

        private LibraryCopy? ReadCurrentLibrary()
        {
            try
            {
                string version = File.Exists(CurrentLibraryPath) ? File.ReadAllText(CurrentLibraryPath).Trim() : string.Empty;
                return version.Length > 0 && version.All(char.IsAsciiHexDigit) ? DescribeLibrary(version) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private LibraryCopy? DescribeLibrary(string version)
        {
            string path = Path.Combine(LibraryRoot, version, LibraryFolderName);
            string properties = Path.Combine(path, "library.properties");
            if (!File.Exists(properties))
            {
                return null;
            }
            string release = File.ReadLines(properties)
                .FirstOrDefault(line => line.StartsWith("version=", StringComparison.Ordinal))?["version=".Length..].Trim()
                ?? "of unknown version";
            return new LibraryCopy(path, $"KliveTech library {release} from GitHub, commit {version}");
        }

        private void DeleteOldLibraries(string current)
        {
            foreach (DirectoryInfo old in new DirectoryInfo(LibraryRoot).EnumerateDirectories()
                         .Where(directory => directory.Name.Length == 12 && directory.Name.All(char.IsAsciiHexDigit) &&
                             directory.Name != current)
                         .OrderByDescending(directory => directory.CreationTimeUtc)
                         .Skip(KeptLibraryVersions - 1)
                         .ToList())
            {
                try
                {
                    DeleteDirectory(old.FullName);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A build is still reading it; the next download tries again.
                }
            }
        }

        private static void DeleteDirectory(string path)
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }

        private async Task<byte[]> DownloadAsync(string url, CancellationToken token)
        {
            using HttpClient http = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            http.Timeout = TimeSpan.FromMinutes(5);
            http.DefaultRequestHeaders.UserAgent.ParseAdd("KliveTechHub/1.0");
            return await http.GetByteArrayAsync(url, token);
        }

        private static async Task<CommandResult> RunProcessAsync(
            string executable,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            CancellationToken token)
        {
            ProcessStartInfo info = new()
            {
                FileName = executable,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (string argument in arguments)
            {
                info.ArgumentList.Add(argument);
            }

            using Process process = new() { StartInfo = info };
            process.Start();
            Task<string> output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(deadline.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                token.ThrowIfCancellationRequested();
                throw new TimeoutException($"it did not finish within {timeout.TotalMinutes:0} minutes.");
            }
            string text = await output;
            string problems = await errors;
            return new CommandResult(process.ExitCode, string.IsNullOrWhiteSpace(problems) ? text : problems);
        }
    }
}
