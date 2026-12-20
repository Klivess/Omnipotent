using System.IO.Compression;
using System.Text;

namespace Omnipotent.Services.Stratum
{
    /// <summary>JSON shape of a firmware project (the model authors these files directly).</summary>
    public class FirmwareProject
    {
        public List<FirmwareFile> Files { get; set; } = new();
        public string Notes { get; set; } = "";
    }

    public class FirmwareFile
    {
        public string Path { get; set; } = "";
        public string Content { get; set; } = "";
    }

    /// <summary>
    /// Firmware project validation, packaging, and PlatformIO compile plumbing — extracted
    /// from the legacy StratumFirmwareAgent so the Stratum Engineer's tools own one copy.
    /// </summary>
    public static class StratumFirmwareOps
    {
        // moduleId → PlatformIO board id. Limited to MCUs we actually ship in the catalog.
        public static readonly Dictionary<string, (string Board, string Framework)> McuToBoard =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["mcu.arduino_nano"] = ("nanoatmega328", "arduino"),
                ["mcu.esp32_devkit"] = ("esp32doit-devkit-v1", "arduino"),
                ["mcu.rp2040_pico"] = ("pico", "arduino"),
            };

        public static string ResolvePlatform(string board) => board switch
        {
            "nanoatmega328" => "atmelavr",
            "esp32doit-devkit-v1" => "espressif32",
            "pico" => "raspberrypi",
            _ => "atmelavr",
        };

        /// <summary>Resolves the design's MCU instance and its PlatformIO target, or an error.</summary>
        public static (ElectronicsModuleInstance? mcu, (string Board, string Framework) target, string? error) ResolveTarget(StratumElectronicsDesign design)
        {
            var mcuInstance = design.Modules.FirstOrDefault(m =>
            {
                var spec = StratumModuleLibrary.Find(m.ModuleId);
                return spec != null && string.Equals(spec.Category, "MCU", StringComparison.OrdinalIgnoreCase);
            });
            if (mcuInstance == null)
                return (null, default, "Electronics design has no MCU instance — cannot target firmware.");
            if (!McuToBoard.TryGetValue(mcuInstance.ModuleId, out var target))
                return (null, default, $"No PlatformIO board mapping for moduleId '{mcuInstance.ModuleId}'.");
            return (mcuInstance, target, null);
        }

        /// <summary>Structural validation: path safety, required platformio.ini + main source file.</summary>
        public static List<string> ValidateProject(FirmwareProject project)
        {
            var errors = new List<string>();
            if (project?.Files == null || project.Files.Count == 0)
            {
                errors.Add("Project has no files.");
                return errors;
            }
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in project.Files)
            {
                if (string.IsNullOrWhiteSpace(f.Path)) { errors.Add("File entry with empty Path."); continue; }
                if (f.Path.Contains("..") || Path.IsPathRooted(f.Path) || f.Path.Contains(':'))
                { errors.Add($"Unsafe file path '{f.Path}'."); continue; }
                string? hostRunnable = HostRunnableFileReason(f.Path);
                if (hostRunnable != null) { errors.Add($"File '{f.Path}' is not allowed: {hostRunnable}"); continue; }
                if (!seenPaths.Add(f.Path)) errors.Add($"Duplicate file path '{f.Path}'.");
                if (f.Content == null) errors.Add($"File '{f.Path}' has null content.");
            }
            bool hasIni = project.Files.Any(f => string.Equals(f.Path.Replace('\\', '/'), "platformio.ini", StringComparison.OrdinalIgnoreCase));
            bool hasMain = project.Files.Any(f =>
            {
                var p = f.Path.Replace('\\', '/');
                return p.Equals("src/main.cpp", StringComparison.OrdinalIgnoreCase)
                    || p.Equals("src/main.ino", StringComparison.OrdinalIgnoreCase)
                    || p.EndsWith("/main.cpp", StringComparison.OrdinalIgnoreCase)
                    || p.EndsWith(".ino", StringComparison.OrdinalIgnoreCase);
            });
            if (!hasIni) errors.Add("Project must include a top-level `platformio.ini`.");
            else
            {
                var iniFile = project.Files.First(f => string.Equals(f.Path.Replace('\\', '/'), "platformio.ini", StringComparison.OrdinalIgnoreCase));
                var (_, iniErrors) = ParseModelIni(iniFile.Content);
                errors.AddRange(iniErrors.Select(e => "platformio.ini: " + e));
            }
            if (!hasMain) errors.Add("Project must include a `src/main.cpp` (or `src/main.ino`).");
            return errors;
        }

        /// <summary>
        /// Rewrites platformio.ini from the target board/framework plus the model's allowed
        /// settings only. `pio run` executes extra_scripts, `!command` values, library.json
        /// scripts and compiler wrappers on the host, so the model's ini is never used as written.
        /// </summary>
        public static FirmwareProject EnsurePlatformIOIniMatchesTarget(FirmwareProject project, (string Board, string Framework) target)
        {
            var ini = project.Files.FirstOrDefault(f => string.Equals(f.Path.Replace('\\', '/'), "platformio.ini", StringComparison.OrdinalIgnoreCase));
            if (ini == null) return project;
            var (settings, errors) = ParseModelIni(ini.Content);
            ini.Content = BuildPlatformIOIni(target, settings, errors);
            return project;
        }

        // Model settings copied into the generated ini (each value is checked in CheckIniValue).
        private static readonly HashSet<string> KeptIniKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "build_flags", "build_unflags", "build_type", "lib_deps", "lib_ldf_mode", "lib_compat_mode",
            "monitor_speed", "board_build.f_cpu",
        };

        // Settings the host decides (target) or that `pio run` never uses: accepted and left out.
        private static readonly HashSet<string> IgnoredIniKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "platform", "board", "framework", "default_envs", "description", "upload_port", "upload_protocol",
            "upload_speed", "monitor_port", "monitor_filters",
        };

        /// <summary>
        /// Reads the model's platformio.ini into the settings the host will keep. Anything that
        /// could run code on the host (extra_scripts, `!command` values, interpolation, compiler
        /// wrappers/plugins/spec files, URL or path library sources) is reported as an error.
        /// </summary>
        public static (List<KeyValuePair<string, List<string>>> settings, List<string> errors) ParseModelIni(string? content)
        {
            var raw = new List<KeyValuePair<string, List<string>>>();
            var errors = new List<string>();
            string section = "";
            List<string>? current = null;
            foreach (var rawLine in (content ?? "").Replace("\r", "").Split('\n'))
            {
                string trimmed = rawLine.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith(";") || trimmed.StartsWith("#")) continue;
                if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                {
                    section = trimmed.Substring(1, trimmed.Length - 2).Trim();
                    current = null;
                    continue;
                }
                // Only [env] / [env:*] settings are read; [platformio] and helper sections are
                // dropped because the host writes the whole file.
                bool inEnv = section.Equals("env", StringComparison.OrdinalIgnoreCase)
                    || section.StartsWith("env:", StringComparison.OrdinalIgnoreCase);
                if (!inEnv) continue;
                if (char.IsWhiteSpace(rawLine[0]) && current != null)
                {
                    current.Add(trimmed);
                    continue;
                }
                int eq = trimmed.IndexOf('=');
                if (eq <= 0)
                {
                    errors.Add($"unreadable line '{Trunc(trimmed)}'.");
                    current = null;
                    continue;
                }
                string key = trimmed.Substring(0, eq).Trim();
                string first = trimmed.Substring(eq + 1).Trim();
                current = new List<string>();
                if (first.Length > 0) current.Add(first);
                raw.Add(new KeyValuePair<string, List<string>>(key, current));
            }

            var settings = new List<KeyValuePair<string, List<string>>>();
            foreach (var kv in raw)
            {
                if (IgnoredIniKeys.Contains(kv.Key)) continue;
                if (!KeptIniKeys.Contains(kv.Key))
                {
                    errors.Add($"setting '{kv.Key}' is not allowed (allowed: {string.Join(", ", KeptIniKeys)}).");
                    continue;
                }
                string? bad = CheckIniValue(kv.Key, kv.Value);
                if (bad != null) { errors.Add($"{kv.Key}: {bad}"); continue; }
                settings.RemoveAll(s => s.Key.Equals(kv.Key, StringComparison.OrdinalIgnoreCase));
                settings.Add(new KeyValuePair<string, List<string>>(kv.Key.ToLowerInvariant(), kv.Value));
            }
            return (settings, errors);
        }

        private static string? CheckIniValue(string key, List<string> lines)
        {
            foreach (var line in lines)
            {
                if (line.StartsWith("!")) return "`!command` values are not allowed.";
                if (line.Contains('$') || line.Contains('`')) return "interpolation (`$`, backticks) is not allowed.";
            }
            string joined = string.Join(" ", lines).Trim();
            switch (key.ToLowerInvariant())
            {
                case "build_flags":
                case "build_unflags":
                    return CheckCompilerFlags(joined);
                case "lib_deps":
                    foreach (var item in lines.SelectMany(l => l.Split(',')).Select(i => i.Trim()).Where(i => i.Length > 0))
                    {
                        if (item.StartsWith(";") || item.StartsWith("#")) break;
                        if (!System.Text.RegularExpressions.Regex.IsMatch(item, @"^[A-Za-z0-9_][A-Za-z0-9_.\-/ @^~=<>*]*$") || item.Contains(".."))
                            return $"'{Trunc(item)}' must be a registry library ('owner/name@version'); URLs, git and file paths are not allowed.";
                    }
                    return null;
                case "build_type":
                    return joined is "release" or "debug" ? null : "must be release or debug.";
                case "lib_ldf_mode":
                    return joined is "off" or "chain" or "deep" or "chain+" or "deep+" ? null : "must be off, chain, deep, chain+ or deep+.";
                case "lib_compat_mode":
                    return joined is "off" or "soft" or "strict" ? null : "must be off, soft or strict.";
                case "monitor_speed":
                    return System.Text.RegularExpressions.Regex.IsMatch(joined, @"^\d{1,8}$") ? null : "must be a number.";
                case "board_build.f_cpu":
                    return System.Text.RegularExpressions.Regex.IsMatch(joined, @"^\d{1,10}L?$") ? null : "must be a number such as 16000000L.";
            }
            return "not allowed.";
        }

        // Compiler flags: defines, include dirs inside the project, optimisation/warning/debug,
        // -f/-m code-gen and -std. Flags that hand the compiler a program, plugin, spec file,
        // response file or linker/assembler passthrough are refused.
        private static string? CheckCompilerFlags(string value)
        {
            var tokens = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                // Leading quotes/backslashes are dropped by the shell-style split PlatformIO does.
                string t = tokens[i].TrimStart('"', '\'', '\\').TrimEnd('"', '\'');
                if (t.StartsWith(";")) break; // inline comment
                if (t.StartsWith("@")) return "response files (@file) are not allowed.";
                if (!t.StartsWith("-")) continue; // argument of -D/-U or part of a quoted define
                if (t.StartsWith("-D", StringComparison.Ordinal) || t.StartsWith("-U", StringComparison.Ordinal)) continue;
                if (t.StartsWith("-I", StringComparison.Ordinal))
                {
                    string dir = t.Length > 2 ? t.Substring(2) : (i + 1 < tokens.Length ? tokens[++i].Trim('"', '\'') : "");
                    if (dir.Length == 0 || dir.Contains("..") || dir.Contains(':') || Path.IsPathRooted(dir) || dir.StartsWith("~"))
                        return $"include dir '{Trunc(dir)}' must be a folder inside the project.";
                    continue;
                }
                bool allowedPrefix = t.StartsWith("-O", StringComparison.Ordinal) || t.StartsWith("-W", StringComparison.Ordinal)
                    || t.StartsWith("-g", StringComparison.Ordinal) || t.StartsWith("-f", StringComparison.Ordinal)
                    || t.StartsWith("-m", StringComparison.Ordinal) || t.StartsWith("-std=", StringComparison.Ordinal);
                if (!allowedPrefix
                    || t.StartsWith("-Wl,", StringComparison.Ordinal) || t.StartsWith("-Wa,", StringComparison.Ordinal) || t.StartsWith("-Wp,", StringComparison.Ordinal)
                    || t.StartsWith("-fplugin", StringComparison.Ordinal) || t.StartsWith("-fuse-ld", StringComparison.Ordinal)
                    || t.Contains('/') || t.Contains('\\') || t.Contains(':'))
                    return $"flag '{Trunc(t)}' is not allowed (use -D, -U, -I<project dir>, -O, -W, -g, -f, -m, -std=).";
            }
            return null;
        }

        private static string BuildPlatformIOIni((string Board, string Framework) target,
            List<KeyValuePair<string, List<string>>> settings, List<string> dropped)
        {
            var sb = new StringBuilder();
            sb.AppendLine("[env:default]");
            sb.AppendLine($"platform = {ResolvePlatform(target.Board)}");
            sb.AppendLine($"board = {target.Board}");
            sb.AppendLine($"framework = {target.Framework}");
            if (!settings.Any(s => s.Key == "monitor_speed")) sb.AppendLine("monitor_speed = 115200");
            foreach (var kv in settings)
            {
                if (kv.Value.Count <= 1) sb.AppendLine($"{kv.Key} = {kv.Value.FirstOrDefault() ?? ""}");
                else
                {
                    sb.AppendLine($"{kv.Key} =");
                    foreach (var line in kv.Value) sb.AppendLine("    " + line);
                }
            }
            if (dropped.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("; --- settings left out by the host ---");
                foreach (var d in dropped) sb.AppendLine("; " + d.Replace("\n", " "));
            }
            return sb.ToString();
        }

        // Files PlatformIO (or SCons under it) would run or that would replace the target board.
        private static string? HostRunnableFileReason(string path)
        {
            string p = path.Replace('\\', '/');
            string name = p.Contains('/') ? p.Substring(p.LastIndexOf('/') + 1) : p;
            if (p.Split('/').Any(seg => seg.StartsWith("."))) return "hidden folders and files are not part of a firmware project.";
            if (p.StartsWith("boards/", StringComparison.OrdinalIgnoreCase)) return "custom board definitions are not allowed; the board comes from the electronics design.";
            if (name.EndsWith(".py", StringComparison.OrdinalIgnoreCase)) return "Python build scripts are not allowed.";
            if (name.Equals("library.json", StringComparison.OrdinalIgnoreCase)) return "library.json can run build scripts; use library.properties or plain lib/<name>/ sources.";
            if (name.StartsWith("SConscript", StringComparison.OrdinalIgnoreCase) || name.StartsWith("SConstruct", StringComparison.OrdinalIgnoreCase)) return "SCons scripts are not allowed.";
            if (name.EndsWith(".ini", StringComparison.OrdinalIgnoreCase) && !p.Equals("platformio.ini", StringComparison.OrdinalIgnoreCase)) return "only the top-level platformio.ini is allowed.";
            return null;
        }

        private static string Trunc(string s) => s.Length <= 60 ? s : s.Substring(0, 60) + "…";

        public static void WriteProjectToDisk(FirmwareProject project, string workDir)
        {
            foreach (var f in project.Files)
            {
                string rel = f.Path.Replace('\\', '/');
                string full = Path.Combine(workDir, rel);
                string? dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(full, f.Content ?? "");
            }
        }

        public static byte[] ZipProject(FirmwareProject project)
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var f in project.Files)
                {
                    string rel = f.Path.Replace('\\', '/');
                    var entry = zip.CreateEntry(rel, CompressionLevel.Optimal);
                    using var es = entry.Open();
                    var bytes = Encoding.UTF8.GetBytes(f.Content ?? "");
                    es.Write(bytes, 0, bytes.Length);
                }
            }
            return ms.ToArray();
        }

        public static FirmwareProject UnzipProject(byte[] zipBytes)
        {
            var project = new FirmwareProject();
            using var ms = new MemoryStream(zipBytes);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
                using var sr = new StreamReader(entry.Open(), Encoding.UTF8);
                project.Files.Add(new FirmwareFile { Path = entry.FullName, Content = sr.ReadToEnd() });
            }
            return project;
        }

        /// <summary>Writes the project to a work dir and runs `pio run`. Returns exit + logs.</summary>
        public static async Task<(int exit, string stdout, string stderr)> CompileAsync(
            StratumPythonRunner pythonRunner, FirmwareProject project, string workDir, TimeSpan timeout, CancellationToken ct)
        {
            // Stored projects predate (or bypass) write-time checks, so everything is checked again
            // here and the ini is rebuilt from a known board before `pio run` sees it.
            var errors = ValidateProject(project);
            var ini = project.Files.FirstOrDefault(f => string.Equals(f.Path.Replace('\\', '/'), "platformio.ini", StringComparison.OrdinalIgnoreCase));
            var boardMatch = ini == null ? null : System.Text.RegularExpressions.Regex.Match(ini.Content ?? "", @"^\s*board\s*=\s*(\S+)", System.Text.RegularExpressions.RegexOptions.Multiline);
            var known = McuToBoard.Values.FirstOrDefault(t => boardMatch != null && boardMatch.Success && t.Board == boardMatch.Groups[1].Value);
            if (known.Board == null) errors.Add("platformio.ini does not target a supported board.");
            if (errors.Count == 0 && ini != null)
            {
                var (settings, _) = ParseModelIni(ini.Content);
                if (settings.Any(s => s.Key == "lib_deps") && !await pythonRunner.FirmwareLibraryDepsAllowed())
                    errors.Add("lib_deps is switched off on this host (registry libraries can run install and build scripts). Vendor the library sources under lib/<name>/ instead.");
                ini.Content = BuildPlatformIOIni(known, settings, new List<string>());
            }
            if (errors.Count > 0)
                return (-1, "", "Firmware project refused before compiling:\n- " + string.Join("\n- ", errors));

            Directory.CreateDirectory(workDir);
            WriteProjectToDisk(project, workDir);
            return await pythonRunner.RunPlatformIOAsync(new[] { "run", "-d", workDir }, null, timeout, _ => { }, ct);
        }
    }
}
