using System.IO.Compression;
using Omnipotent.Data_Handling;

namespace Omnipotent.Services.KliveGames.Games.Minecraft
{
    /// <summary>
    /// Downloads and caches an Eclipse Temurin JRE per Java major version (Windows x64) from the Adoptium
    /// API, so users never have to install Java. Each major is cached under Runtimes/jre-{major}/ and reused.
    /// </summary>
    public sealed class JavaProvisioner
    {
        private readonly HttpClient _http;
        private readonly Func<string, Task> _logError;
        private readonly SemaphoreSlim _gate = new(1, 1);

        // Written last, once the whole runtime is on disk. java.exe lands before lib/ does, so java.exe
        // alone does not mean a usable runtime.
        private const string CompleteMarker = ".klivegames-complete";

        public JavaProvisioner(Func<string, Task> logError)
        {
            _logError = logError;
            _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true })
            {
                Timeout = TimeSpan.FromMinutes(15)
            };
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("KliveGames/1.0 (+https://klive.dev)");
        }

        /// <summary>Best-effort mapping of a Minecraft version to its required Java major when the
        /// authoritative Mojang value is unavailable (e.g. for Paper/Fabric/Forge installs).</summary>
        public static int FallbackJavaMajor(string mcVersion)
        {
            // Only used when the authoritative Mojang lookup is unavailable. Prefer over-provisioning
            // (a newer JRE runs older bytecode) so a server never starts under too old a runtime.
            try
            {
                var parts = mcVersion.Split('.', '-');
                if (parts.Length >= 1 && int.TryParse(parts[0], out int major))
                {
                    if (major == 1 && parts.Length >= 2 && int.TryParse(parts[1], out int minor))
                    {
                        // Classic "1.MINOR(.PATCH)" scheme.
                        int patch = parts.Length >= 3 && int.TryParse(parts[2], out int p) ? p : 0;
                        if (minor >= 21) return 21;
                        if (minor == 20) return patch >= 5 ? 21 : 17;
                        if (minor >= 18) return 17;
                        if (minor == 17) return 16;
                        return 8;
                    }
                    if (major != 1)
                        return 25; // new year-based scheme (e.g. "26.2") — assume a current LTS runtime
                }
            }
            catch { }
            return 21; // safe modern default
        }

        /// <summary>Ensures a Temurin JRE of the given major is available locally; returns the java.exe path.</summary>
        public async Task<string> EnsureJavaAsync(int major, IProgress<string>? progress, CancellationToken ct)
        {
            string baseDir = OmniPaths.GetPath(Path.Combine(OmniPaths.GlobalPaths.KliveGamesRuntimesDirectory, $"jre-{major}"));

            string? existing = FindCompleteJavaExe(baseDir);
            if (existing != null) return existing;

            await _gate.WaitAsync(ct);
            try
            {
                existing = FindCompleteJavaExe(baseDir);
                if (existing != null) return existing;

                // A runtime unpacked before the marker existed: keep it if it is whole. Its archive was
                // deleted right after extraction, so one still lying there means extraction was cut off.
                string tempZip = Path.Combine(baseDir, $"temurin-{major}.zip");
                existing = FindJavaExe(baseDir);
                if (existing != null && !File.Exists(tempZip) && IsWholeRuntime(existing))
                {
                    File.WriteAllText(Path.Combine(baseDir, CompleteMarker), DateTime.UtcNow.ToString("o"));
                    return existing;
                }

                progress?.Report($"Downloading Java {major} runtime…");

                if (Directory.Exists(baseDir)) Directory.Delete(baseDir, true); // an earlier, incomplete attempt
                Directory.CreateDirectory(baseDir);

                string url = $"https://api.adoptium.net/v3/binary/latest/{major}/ga/windows/x64/jre/hotspot/normal/eclipse";
                using (var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    resp.EnsureSuccessStatusCode();
                    await using var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None);
                    await resp.Content.CopyToAsync(fs, ct);
                }

                progress?.Report($"Extracting Java {major} runtime…");
                ZipFile.ExtractToDirectory(tempZip, baseDir, overwriteFiles: true);
                try { File.Delete(tempZip); } catch { }

                existing = FindJavaExe(baseDir);
                if (existing == null || !IsWholeRuntime(existing))
                    throw new Exception($"Java {major} was downloaded but no complete runtime could be located under {baseDir}.");

                File.WriteAllText(Path.Combine(baseDir, CompleteMarker), DateTime.UtcNow.ToString("o"));
                return existing;
            }
            finally
            {
                _gate.Release();
            }
        }

        internal static string? FindCompleteJavaExe(string baseDir)
            => File.Exists(Path.Combine(baseDir, CompleteMarker)) ? FindJavaExe(baseDir) : null;

        /// <summary>Does the runtime around this java.exe have its class library (lib/modules, or rt.jar for Java 8)?</summary>
        internal static bool IsWholeRuntime(string javaExe)
        {
            string? home = Path.GetDirectoryName(Path.GetDirectoryName(javaExe));
            if (home == null) return false;
            return File.Exists(Path.Combine(home, "lib", "modules")) || File.Exists(Path.Combine(home, "lib", "rt.jar"));
        }

        private static string? FindJavaExe(string baseDir)
        {
            if (!Directory.Exists(baseDir)) return null;
            try
            {
                // Prefer one under a /bin/ folder.
                return Directory.EnumerateFiles(baseDir, "java.exe", SearchOption.AllDirectories)
                    .OrderByDescending(p => p.Replace('\\', '/').Contains("/bin/"))
                    .FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }
    }
}
