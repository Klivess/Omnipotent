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
                string path = NormalisePath(f.Path);
                if (path.Contains("..") || Path.IsPathRooted(path) || path.Contains(':'))
                { errors.Add($"Unsafe file path '{f.Path}'."); continue; }
                string? hostRunnable = HostRunnableFileReason(path);
                if (hostRunnable != null) { errors.Add($"File '{f.Path}' is not allowed: {hostRunnable}"); continue; }
                if (!seenPaths.Add(path)) errors.Add($"Duplicate file path '{f.Path}'.");
                if (f.Content == null) errors.Add($"File '{f.Path}' has null content.");
            }
            bool hasIni = project.Files.Any(f => IsPlatformIOIni(f));
            bool hasMain = project.Files.Any(f =>
            {
                var p = NormalisePath(f.Path);
                return p.Equals("src/main.cpp", StringComparison.OrdinalIgnoreCase)
                    || p.Equals("src/main.ino", StringComparison.OrdinalIgnoreCase)
                    || p.EndsWith("/main.cpp", StringComparison.OrdinalIgnoreCase)
                    || p.EndsWith(".ino", StringComparison.OrdinalIgnoreCase);
            });
            if (!hasIni) errors.Add("Project must include a top-level `platformio.ini`.");
            else
            {
                var iniFile = project.Files.First(f => IsPlatformIOIni(f));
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
            var ini = project.Files.FirstOrDefault(f => IsPlatformIOIni(f));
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
                // Comments go here, line by line as PlatformIO's parser does it, so everything that
                // is left gets checked and only checked text is written back.
                string trimmed = StripIniComment(rawLine);
                if (trimmed.Length == 0) continue;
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
                var value = kv.Value;
                string? bad = kv.Key.Equals("lib_deps", StringComparison.OrdinalIgnoreCase)
                    ? ResolveLibDeps(kv.Value, out value)
                    : CheckIniValue(kv.Key, kv.Value);
                if (bad != null) { errors.Add($"{kv.Key}: {bad}"); continue; }
                settings.RemoveAll(s => s.Key.Equals(kv.Key, StringComparison.OrdinalIgnoreCase));
                settings.Add(new KeyValuePair<string, List<string>>(kv.Key.ToLowerInvariant(), value));
            }
            return (settings, errors);
        }

        private static string StripIniComment(string line)
        {
            for (int i = 0; i < line.Length; i++)
                if ((line[i] == ';' || line[i] == '#') && (i == 0 || char.IsWhiteSpace(line[i - 1])))
                    return line.Substring(0, i).Trim();
            return line.Trim();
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
                    // One line at a time, as PlatformIO splits them: `-I` cannot take its folder from the next line.
                    return lines.Select(CheckCompilerFlags).FirstOrDefault(e => e != null);
                case "build_type":
                    return joined is "release" or "debug" ? null : "must be release or debug.";
                case "lib_ldf_mode":
                    return joined is "off" or "chain" or "deep" or "chain+" or "deep+" ? null : "must be off, chain, deep, chain+ or deep+.";
                case "lib_compat_mode":
                    return joined is "off" or "soft" or "strict" ? null : "must be off, soft or strict.";
                case "monitor_speed":
                    return System.Text.RegularExpressions.Regex.IsMatch(joined, @"^[0-9]{1,8}\z") ? null : "must be a number.";
                case "board_build.f_cpu":
                    return System.Text.RegularExpressions.Regex.IsMatch(joined, @"^[0-9]{1,10}L?\z") ? null : "must be a number such as 16000000L.";
            }
            return "not allowed.";
        }

        // Compiler flags reach SCons, which runs them through `cmd /C` and hands anything it does not
        // know to the linker, so each whitespace-separated token must match one of these shapes in
        // full. No quotes, backslashes or shell characters outside the two string-define forms.
        private static readonly System.Text.RegularExpressions.Regex DefineRx = new(
            @"^[A-Za-z_][A-Za-z0-9_]*(=([A-Za-z0-9_.+-]*|\\""[A-Za-z0-9_.,:/@+-]*\\""|'""[A-Za-z0-9_.,:/@+-]*""'))?\z");
        private static readonly System.Text.RegularExpressions.Regex QuotedDefineRx = new(
            @"^('-D[A-Za-z_][A-Za-z0-9_]*=""[A-Za-z0-9_.,:/@+-]*""'|""-D[A-Za-z_][A-Za-z0-9_]*=\\""[A-Za-z0-9_.,:/@+-]*\\"""")\z");
        private static readonly System.Text.RegularExpressions.Regex UndefineRx = new(@"^[A-Za-z_][A-Za-z0-9_]*\z");
        private static readonly System.Text.RegularExpressions.Regex IncludeDirRx = new(
            @"^(\./)?[A-Za-z0-9_][A-Za-z0-9_.+-]*(/[A-Za-z0-9_][A-Za-z0-9_.+-]*)*/?\z");
        private static readonly System.Text.RegularExpressions.Regex CodegenFlagRx = new(@"^-(O|W|g|f|m|std=)[A-Za-z0-9_=+.-]*\z");
        // Options that load a program or write a file under a name the model picks.
        private static readonly string[] RefusedFlagPrefixes = { "-fplugin", "-fuse-ld", "-fmodule", "-foffload", "-mdynconfig", "-fdump", "-fopt-info", "-fprofile", "-fauto-profile" };

        private static string? CheckCompilerFlags(string value)
        {
            var tokens = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string t = tokens[i];
                if (QuotedDefineRx.IsMatch(t)) continue;
                string opt = t.Length >= 2 ? t.Substring(0, 2) : t;
                if (opt is "-D" or "-U" or "-I")
                {
                    string arg = t.Length > 2 ? t.Substring(2) : (i + 1 < tokens.Length ? tokens[++i] : "");
                    if (opt == "-I")
                    {
                        if (!IncludeDirRx.IsMatch(arg) || arg.Contains(".."))
                            return $"include dir '{Trunc(arg)}' must be a folder inside the project.";
                    }
                    else if (!(opt == "-D" ? DefineRx : UndefineRx).IsMatch(arg))
                        return $"define '{Trunc(arg)}' is not allowed (use NAME, NAME=value or NAME=\\\"text\\\" without spaces or shell characters; put anything else in a header).";
                    continue;
                }
                if (!CodegenFlagRx.IsMatch(t) || RefusedFlagPrefixes.Any(p => t.StartsWith(p, StringComparison.Ordinal)))
                    return $"flag '{Trunc(t)}' is not allowed (use -D, -U, -I<project dir>, -O, -W, -g, -f, -m, -std=).";
            }
            return null;
        }

        /// <summary>
        /// Registry libraries a firmware project may name in lib_deps. Installing a library can run
        /// its install/build scripts on this host, so only well-known ones are fetched. When two
        /// share a name, the first is what a bare name means.
        /// </summary>
        public static readonly IReadOnlyList<string> KnownLibraries = new[]
        {
            // LEDs and displays
            "adafruit/Adafruit NeoPixel", "fastled/FastLED", "makuna/NeoPixelBus",
            "adafruit/Adafruit GFX Library", "adafruit/Adafruit SSD1306", "adafruit/Adafruit SH110X",
            "adafruit/Adafruit ST7735 and ST7789 Library", "adafruit/Adafruit ILI9341", "adafruit/Adafruit LED Backpack Library",
            "olikraus/U8g2", "bodmer/TFT_eSPI", "lovyan03/LovyanGFX", "zinggjm/GxEPD2", "lvgl/lvgl",
            "marcoschwartz/LiquidCrystal_I2C", "arduino-libraries/LiquidCrystal",
            "majicdesigns/MD_MAX72XX", "majicdesigns/MD_Parola", "wayoda/LedControl",
            // Sensors
            "adafruit/Adafruit BusIO", "adafruit/Adafruit Unified Sensor",
            "adafruit/DHT sensor library", "beegee-tokyo/DHT sensor library for ESPx", "robtillaart/DHTNEW",
            "adafruit/Adafruit BMP280 Library", "adafruit/Adafruit BME280 Library", "adafruit/Adafruit BMP085 Library",
            "adafruit/Adafruit BMP3XX Library", "adafruit/Adafruit BME680 Library", "adafruit/Adafruit AHTX0",
            "adafruit/Adafruit SHT31 Library", "adafruit/Adafruit SCD30", "sensirion/Sensirion Core", "sensirion/Sensirion I2C SCD4x",
            "adafruit/Adafruit MPU6050", "electroniccats/MPU6050", "rfetick/MPU6050_light", "jrowberg/I2Cdevlib-MPU6050",
            "adafruit/Adafruit BNO055", "adafruit/Adafruit LSM6DS", "adafruit/Adafruit ADXL345", "adafruit/Adafruit HMC5883 Unified",
            "mprograms/QMC5883LCompass", "adafruit/Adafruit INA219", "robtillaart/INA219", "adafruit/Adafruit INA260 Library",
            "teckel12/NewPing", "martinsos/HCSR04", "pololu/VL53L0X", "pololu/VL53L1X", "adafruit/Adafruit TCS34725",
            "claws/BH1750", "adafruit/Adafruit MAX31855 library", "adafruit/MAX6675 library",
            "paulstoffregen/OneWire", "milesburton/DallasTemperature", "bogde/HX711", "robtillaart/HX711", "olkal/HX711_ADC",
            "sparkfun/SparkFun MAX3010x Pulse and Proximity Sensor Library", "adafruit/Adafruit Fingerprint Sensor Library",
            "miguelbalboa/MFRC522", "adafruit/Adafruit ADS1X15", "adafruit/Adafruit MCP4725",
            "adafruit/Adafruit GPS Library", "mikalhart/TinyGPSPlus",
            // Motors, drivers and inputs
            "arduino-libraries/Servo", "madhephaestus/ESP32Servo", "adafruit/Adafruit PWM Servo Driver Library",
            "arduino-libraries/Stepper", "waspinator/AccelStepper", "gin66/FastAccelStepper", "laurb9/StepperDriver", "teemuatlut/TMCStepper",
            "andrealombardo/L298N", "sparkfun/SparkFun TB6612FNG Motor Driver Library", "adafruit/Adafruit Motor Shield V2 Library",
            "askuric/Simple FOC", "br3ttb/PID", "paulstoffregen/Encoder", "madhephaestus/ESP32Encoder",
            "thomasfredericks/Bounce2", "mathertel/OneButton", "bxparks/AceButton", "chris--a/Keypad",
            "adafruit/Adafruit PCF8574", "adafruit/Adafruit MCP23017 Arduino Library",
            // Radio, network, storage and time
            "nrf24/RF24", "nrf24/RF24Network", "nrf24/RF24Mesh", "sandeepmistry/LoRa", "jgromes/RadioLib",
            "arduino-irremote/IRremote", "z3t0/IRremote", "crankyoldgit/IRremoteESP8266",
            "h2zero/NimBLE-Arduino", "arduino-libraries/ArduinoBLE", "knolleary/PubSubClient", "adafruit/Adafruit MQTT Library",
            "links2004/WebSockets", "tzapu/WiFiManager", "esp32async/ESPAsyncWebServer", "esp32async/AsyncTCP",
            "esphome/ESPAsyncWebServer-esphome", "blynkkk/Blynk", "arduino-libraries/Ethernet", "arduino-libraries/NTPClient",
            "arduino-libraries/SD", "greiman/SdFat", "adafruit/RTClib", "northernwidget/DS3231", "makuna/RTC",
            "dfrobot/DFRobotDFPlayerMini", "bblanchon/ArduinoJson", "arkhipenko/TaskScheduler", "contrem/arduino-timer",
            "ivanseidel/ArduinoThread",
        };

        private static readonly System.Text.RegularExpressions.Regex LibraryNameRx = new(
            @"^[A-Za-z0-9_][A-Za-z0-9_-]*/[A-Za-z0-9_][A-Za-z0-9_.+ -]*\z");
        private static readonly System.Text.RegularExpressions.Regex LibraryVersionRx = new(
            @"^(\*|(\^|~|==|=|>=|<=|>|<)?\s*[0-9]+(\.[0-9]+){0,3}([+-][A-Za-z0-9.+-]+)?)\z");
        private static volatile string[] extraLibraries = Array.Empty<string>();

        /// <summary>Libraries Klives allows beyond <see cref="KnownLibraries"/>: "owner/name" entries,
        /// comma or newline separated (OmniSetting StratumFirmwareExtraLibraries).</summary>
        public static void SetExtraLibraries(string? list) =>
            extraLibraries = (list ?? "").Split(new[] { ',', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim()).Where(l => LibraryNameRx.IsMatch(l)).ToArray();

        // Checks every lib_deps entry and rewrites it as "owner/name@version", one per line.
        private static string? ResolveLibDeps(List<string> lines, out List<string> resolved)
        {
            resolved = new List<string>();
            var allowed = KnownLibraries.Concat(extraLibraries).ToList();
            var refused = new List<string>();
            foreach (var item in lines.SelectMany(l => l.Split(',')).Select(i => i.Trim()).Where(i => i.Length > 0))
            {
                int at = item.IndexOf('@');
                string name = (at < 0 ? item : item.Substring(0, at)).Trim();
                string version = at < 0 ? "" : item.Substring(at + 1).Trim();
                string? match = allowed.FirstOrDefault(a => a.Equals(name, StringComparison.OrdinalIgnoreCase))
                    ?? allowed.FirstOrDefault(a => a.Substring(a.IndexOf('/') + 1).Equals(name, StringComparison.OrdinalIgnoreCase));
                if (match == null) { refused.Add($"'{Trunc(item)}'"); continue; }
                if (at >= 0 && !LibraryVersionRx.IsMatch(version))
                    return $"'{Trunc(item)}' has an unreadable version (use one requirement such as {match}@^1.2.0).";
                resolved.Add(at < 0 ? match : $"{match}@{version}");
            }
            if (refused.Count == 0) return null;
            return $"{string.Join(", ", refused)} cannot be installed on this host. Use a library from this list, or put plain sources under lib/<name>/ "
                + "(Wire, SPI, EEPROM, WiFi and other framework libraries need no lib_deps entry). URLs, git and file paths are not allowed. "
                + $"Allowed: {string.Join("; ", allowed)}.";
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

        private static string NormalisePath(string? path) => (path ?? "").Replace('\\', '/');

        private static bool IsPlatformIOIni(FirmwareFile f) =>
            NormalisePath(f.Path).Equals("platformio.ini", StringComparison.OrdinalIgnoreCase);

        // Plain ASCII names only: Windows drops trailing dots and spaces ("platformio.ini." is
        // platformio.ini), `~1` names alias long ones, and file names end up on `cmd /C` lines.
        private static readonly System.Text.RegularExpressions.Regex PathSegmentRx = new(
            @"^[A-Za-z0-9_][A-Za-z0-9_.+-]*( [A-Za-z0-9_][A-Za-z0-9_.+-]*)*\z");

        // Outside data/ (the flash filesystem image) only sources and notes: `cmd` looks for the
        // compiler in the project folder first, so a file such as avr-g++.bat would be run.
        private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".c", ".cc", ".cpp", ".cxx", ".h", ".hh", ".hpp", ".hxx", ".ino", ".pde", ".s",
            ".inc", ".inl", ".ipp", ".tpp", ".md", ".txt", ".csv",
        };

        // Files PlatformIO (or SCons under it) would run or that would replace the target board.
        private static string? HostRunnableFileReason(string p)
        {
            string name = p.Substring(p.LastIndexOf('/') + 1);
            var segments = p.Split('/');
            if (segments.Any(seg => seg.StartsWith("."))) return "hidden folders and files are not part of a firmware project.";
            if (segments.Any(seg => !PathSegmentRx.IsMatch(seg) || seg.EndsWith('.')))
                return "file and folder names may use letters, digits, '_', '-', '+', '.' and single spaces, and may not end in a dot or space.";
            if (p.StartsWith("boards/", StringComparison.OrdinalIgnoreCase)) return "custom board definitions are not allowed; the board comes from the electronics design.";
            if (name.EndsWith(".py", StringComparison.OrdinalIgnoreCase)) return "Python build scripts are not allowed.";
            if (name.Equals("library.json", StringComparison.OrdinalIgnoreCase) || name.Equals("library.properties", StringComparison.OrdinalIgnoreCase))
                return "library manifests can run commands during the build; plain sources under lib/<name>/ need no manifest.";
            if (name.StartsWith("SConscript", StringComparison.OrdinalIgnoreCase) || name.StartsWith("SConstruct", StringComparison.OrdinalIgnoreCase)) return "SCons scripts are not allowed.";
            if (name.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
                return p.Equals("platformio.ini", StringComparison.OrdinalIgnoreCase) ? null : "only the top-level platformio.ini is allowed.";
            if (!p.StartsWith("data/", StringComparison.OrdinalIgnoreCase)
                && !SourceExtensions.Contains(Path.GetExtension(name))
                && !name.Equals("README", StringComparison.OrdinalIgnoreCase) && !name.Equals("LICENSE", StringComparison.OrdinalIgnoreCase))
                return $"outside data/ only source and text files are allowed ({string.Join(" ", SourceExtensions)}).";
            return null;
        }

        private static string Trunc(string s) => s.Length <= 60 ? s : s.Substring(0, 60) + "…";

        /// <summary>
        /// Writes the project under workDir, platformio.ini last. Throws before writing anything if
        /// a file would land outside workDir or two entries name the same file on disk.
        /// </summary>
        public static void WriteProjectToDisk(FirmwareProject project, string workDir)
        {
            string root = Path.GetFullPath(workDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targets = new List<(string full, FirmwareFile file)>();
            foreach (var f in project.Files.OrderBy(f => IsPlatformIOIni(f) ? 1 : 0))
            {
                string full = Path.GetFullPath(Path.Combine(root, NormalisePath(f.Path)));
                if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"File '{f.Path}' resolves outside the project folder.");
                if (!seen.Add(full))
                    throw new InvalidOperationException($"File '{f.Path}' names the same file on disk as another entry.");
                targets.Add((full, f));
            }
            foreach (var (full, f) in targets)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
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
            var ini = project.Files.FirstOrDefault(f => IsPlatformIOIni(f));
            var boardMatch = ini == null ? null : System.Text.RegularExpressions.Regex.Match(ini.Content ?? "", @"^\s*board\s*=\s*(\S+)", System.Text.RegularExpressions.RegexOptions.Multiline);
            var known = McuToBoard.Values.FirstOrDefault(t => boardMatch != null && boardMatch.Success && t.Board == boardMatch.Groups[1].Value);
            if (known.Board == null) errors.Add("platformio.ini does not target a supported board.");
            if (errors.Count == 0 && ini != null)
            {
                var (settings, _) = ParseModelIni(ini.Content);
                ini.Content = BuildPlatformIOIni(known, settings, new List<string>());
            }
            if (errors.Count > 0)
                return (-1, "", "Firmware project refused before compiling:\n- " + string.Join("\n- ", errors));

            Directory.CreateDirectory(workDir);
            try { WriteProjectToDisk(project, workDir); }
            catch (InvalidOperationException ex) { return (-1, "", "Firmware project refused before compiling: " + ex.Message); }
            return await pythonRunner.RunPlatformIOAsync(new[] { "run", "-d", workDir }, null, timeout, _ => { }, ct);
        }
    }
}
