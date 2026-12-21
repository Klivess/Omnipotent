using System.Text.RegularExpressions;

namespace Omnipotent.Services.KliveGames.Games.Minecraft
{
    /// <summary>
    /// What a server's own "JVM args" field may hold. java.exe runs as the Omnipotent account, and several
    /// JVM options run a program or load code (-XX:OnOutOfMemoryError=, -javaagent, -agentpath, @argfiles,
    /// JMX remote, -Dfabric.addMods), so the field takes only tuning flags: -XX switches with plain values,
    /// a list of known harmless -D properties, -Xss/-Xmn and the module-access options. Memory is set by the
    /// RAM field, so -Xmx/-Xms and their -XX equivalents are refused too.
    /// </summary>
    public static class JvmArgsPolicy
    {
        private static readonly Regex SplitRx = new(@"[\""].+?[\""]|[^ ]+", RegexOptions.Compiled);
        private static readonly Regex SwitchRx = new(@"\A-XX:[+-][A-Za-z0-9_]+\z", RegexOptions.Compiled);
        private static readonly Regex ValueRx = new(@"\A-XX:([A-Za-z0-9_]+)=[A-Za-z0-9._,+%-]*\z", RegexOptions.Compiled);
        private static readonly Regex PropertyRx = new(@"\A-D([A-Za-z0-9._-]+)(?:=(.*))?\z", RegexOptions.Compiled | RegexOptions.Singleline);
        private static readonly Regex SizeRx = new(@"\A-X(?:ss|mn)[0-9]+[kKmMgG]?\z", RegexOptions.Compiled);
        private static readonly Regex ModuleRx = new(@"\A--(?:add-opens|add-exports|add-reads|add-modules|enable-native-access)=[A-Za-z0-9._,/=-]+\z", RegexOptions.Compiled);

        private static readonly Regex PlainValueRx = new(@"\A(?:[A-Za-z0-9_+.-]+(?:/[A-Za-z0-9_+.-]+)*)?\z", RegexOptions.Compiled);
        private static readonly Regex Log4jFileRx = new(@"\A[A-Za-z0-9_+.-]+(?:[\\/][A-Za-z0-9_+.-]+)*\.xml\z", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DriveRx = new(@"(?<![A-Za-z])[A-Za-z]:", RegexOptions.Compiled);

        private const string AikarFlagsUrl = "https://mcflags.emc.gs";

        // -XX options that read more options from a file, or load native code.
        private static readonly string[] DeniedValueNames = { "Flags", "VMOptionsFile", "AOTLibrary", "JVMCILibPath" };
        // The later value wins in HotSpot, so these would override the RAM field's -Xmx/-Xms.
        private static readonly string[] HeapSizeNames = { "MaxHeapSize", "InitialHeapSize", "MinHeapSize" };

        /// <summary>The only -D properties that can be entered. None of them names code, a file or a server.</summary>
        private static readonly HashSet<string> AllowedProperties = new(StringComparer.OrdinalIgnoreCase)
        {
            "using.aikars.flags", "aikars.new.flags", "com.mojang.eula.agree", "IReallyKnowWhatIAmDoingISwear",
            "file.encoding", "stdout.encoding", "stderr.encoding", "sun.stdout.encoding", "sun.stderr.encoding", "sun.jnu.encoding",
            "user.language", "user.country", "user.timezone",
            "java.net.preferIPv4Stack", "java.net.preferIPv6Addresses", "java.awt.headless",
            "log4j2.formatMsgNoLookups", "log4j.skipJansi", "log4j2.skipJansi",
            "fml.readTimeout", "fml.loginTimeout", "fml.queryResult", "fml.doNotBackup", "fabric.log.level",
        };
        private static readonly string[] AllowedPropertyPrefixes = { "paper.", "terminal." };

        // Log4j's own file setting stays usable: Mojang's Log4Shell fix for 1.7-1.16.5 servers is
        // -Dlog4j.configurationFile=log4j2_112-116.xml.
        private static readonly string[] Log4jFileProperties = { "log4j.configurationFile", "log4j2.configurationFile" };

        // Launch check only: properties that name code or a remote endpoint whatever their value.
        private static readonly string[] CodeLoadingPropertyPrefixes =
        {
            "fabric.", "loader.", "fml.", "java.system.class.loader", "java.class.path", "java.rmi.", "java.security.",
            "java.naming.", "java.protocol.handler.pkgs", "java.util.logging.config", "jdk.module.", "sun.boot.", "sun.rmi.",
            "com.sun.management", "com.sun.jndi", "logback.configurationFile",
        };
        // Launch check only: java options that put other code on the command line, as "opt value" or "opt=value".
        private static readonly string[] CodePathOptions =
        {
            "-cp", "-classpath", "--class-path", "-p", "--module-path", "--upgrade-module-path", "--patch-module",
            "-m", "--module", "--source",
        };
        private static readonly string[] ModuleOptions =
        {
            "--add-opens", "--add-exports", "--add-reads", "--add-modules", "--limit-modules", "--enable-native-access",
        };

        /// <summary>Splits the field the way the launcher does: on spaces, a double-quoted group staying one argument.</summary>
        public static IEnumerable<string> Split(string raw)
        {
            foreach (Match m in SplitRx.Matches(raw ?? ""))
                yield return m.Value.Trim('"');
        }

        /// <summary>Why this argument is refused, or null when it is allowed.</summary>
        public static string? Refusal(string arg)
        {
            if (arg.StartsWith("-Xmx", StringComparison.Ordinal) || arg.StartsWith("-Xms", StringComparison.Ordinal))
                return "memory is set by the RAM field";
            if (arg.Equals("-XX:+AggressiveHeap", StringComparison.OrdinalIgnoreCase))
                return "memory is set by the RAM field"; // sizes the heap from the host's RAM
            if (SwitchRx.IsMatch(arg) || SizeRx.IsMatch(arg) || ModuleRx.IsMatch(arg) || arg == "--enable-preview")
                return null;

            var value = ValueRx.Match(arg);
            if (value.Success)
            {
                string name = value.Groups[1].Value;
                if (name.StartsWith("On", StringComparison.OrdinalIgnoreCase) || DeniedValueNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    return "it can run a program, load code or read options from a file";
                if (HeapSizeNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    return "memory is set by the RAM field";
                return null;
            }

            var prop = PropertyRx.Match(arg);
            if (prop.Success)
            {
                string key = prop.Groups[1].Value;
                string val = prop.Groups[2].Success ? prop.Groups[2].Value : "";
                if (Log4jFileProperties.Contains(key, StringComparer.OrdinalIgnoreCase))
                    return IsLog4jFileInServerFolder(val) ? null : "the logging configuration must be an .xml file inside the server folder, given as a relative path";
                if (!AllowedProperties.Contains(key) && !AllowedPropertyPrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                    return "that -D property is not on the list of known harmless ones, and some load code";
                if (key.Equals("using.aikars.flags", StringComparison.OrdinalIgnoreCase) && val == AikarFlagsUrl)
                    return null;
                if (!PlainValueRx.IsMatch(val) || val.Contains(".."))
                    return "property values must be plain text, not a path or an address";
                return null;
            }

            return "only -XX tuning flags, known harmless -D properties, -Xss/-Xmn and module-access options are allowed";
        }

        /// <summary>Throws <see cref="ArgumentException"/> naming the first argument that is not allowed.</summary>
        public static void Validate(string raw)
        {
            foreach (var arg in Split(raw))
            {
                string? why = Refusal(arg);
                if (why != null) throw new ArgumentException($"JVM argument '{arg}' is not allowed: {why}.");
            }
        }

        /// <summary>
        /// Launch-time backstop for a whole java command line, whoever built it: why it would run a program or
        /// code from outside the server folder, or null. Catches arguments saved before <see cref="Validate"/>
        /// existed. Follows the java launcher's own parsing: the first bare word is the main class, and
        /// everything after -jar or the argument file belongs to the server.
        /// </summary>
        public static string? LaunchRisk(IReadOnlyList<string> args, string workingDirectory)
        {
            // The provider adds exactly one of these, after the saved arguments, so a second one was injected.
            // Forge's own run script also passes user_jvm_args.txt.
            bool IsEntry(string a) => a == "-jar"
                || (a.StartsWith('@') && !IsSameFile(a.Substring(1), "user_jvm_args.txt", workingDirectory));
            int entries = args.Count(IsEntry);
            if (entries > 1) return "the java command names more than one jar or argument file to run";

            for (int i = 0; i < args.Count; i++)
            {
                string arg = args[i];
                string? risk = HostCodeRisk(arg, workingDirectory);
                if (risk != null) return risk;

                if (IsEntry(arg))
                {
                    if (arg != "-jar") return null;
                    string jar = i + 1 < args.Count ? args[i + 1] : "";
                    return jar.Length > 0 && IsInside(jar, workingDirectory) ? null : $"the jar '{jar}' is outside the server folder";
                }
                if (ModuleOptions.Contains(arg, StringComparer.Ordinal) && i + 1 < args.Count
                    && !args[i + 1].StartsWith('-') && !args[i + 1].StartsWith('@'))
                {
                    i++; // "--add-opens java.base/x=ALL-UNNAMED" written as two arguments
                    continue;
                }
                if (!arg.StartsWith('-') && !arg.StartsWith('@'))
                    return $"java would run '{arg}' instead of the server";
            }
            return "the java command names no jar to run";
        }

        /// <summary>Why this one argument would run host code or load code from outside the server folder, or null.</summary>
        public static string? HostCodeRisk(string arg, string workingDirectory)
        {
            string[] denied =
            {
                "-XX:On", "-XX:Flags=", "-XX:VMOptionsFile=", "-XX:AOTLibrary=", "-XX:JVMCILibPath=",
                "-javaagent", "-agentpath", "-agentlib", "-Xrun", "-Xbootclasspath",
            };
            if (denied.Any(d => arg.StartsWith(d, StringComparison.OrdinalIgnoreCase)))
                return $"JVM argument '{arg}' can run a program on the host";
            if (CodePathOptions.Any(o => arg == o || arg.StartsWith(o + "=", StringComparison.Ordinal)))
                return $"JVM argument '{arg}' can load code from outside the server folder";
            foreach (var archive in new[] { "-XX:SharedArchiveFile=", "-XX:AOTCache=" })
                if (arg.StartsWith(archive, StringComparison.OrdinalIgnoreCase) && NamesOutsidePath(arg.Substring(archive.Length), workingDirectory))
                    return $"JVM argument '{arg}' loads classes from outside the server folder";
            if (arg.StartsWith("-D", StringComparison.Ordinal))
                return PropertyRisk(arg, workingDirectory);
            if (arg.StartsWith('@') && !IsInside(arg.Substring(1), workingDirectory))
                return $"JVM argument file '{arg}' is outside the server folder";
            return null;
        }

        private static string? PropertyRisk(string arg, string workingDirectory)
        {
            int eq = arg.IndexOf('=');
            string key = eq < 0 ? arg.Substring(2) : arg.Substring(2, eq - 2);
            string val = eq < 0 ? "" : arg.Substring(eq + 1);

            if (Log4jFileProperties.Contains(key, StringComparer.OrdinalIgnoreCase) && IsLog4jFileInServerFolder(val))
                return null;
            if (key.Contains("log4j", StringComparison.OrdinalIgnoreCase)
                && (key.Contains("config", StringComparison.OrdinalIgnoreCase) || key.Contains("script", StringComparison.OrdinalIgnoreCase)))
                return $"JVM argument '{arg}' can load logging scripts";

            // Harmless settings that often hold an absolute path or a file: URL. A shared temp folder is not
            // one of them: servers unpack native libraries there and load them.
            if (key.Equals("java.security.egd", StringComparison.OrdinalIgnoreCase)
                || (key.Equals("java.io.tmpdir", StringComparison.OrdinalIgnoreCase) && !IsNetworkPath(val)))
                return null;

            if (!AllowedProperties.Contains(key) && CodeLoadingPropertyPrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                return $"JVM argument '{arg}' can load code or open remote management";
            if (NamesOutsidePath(val, workingDirectory))
                return $"JVM argument '{arg}' names a path outside the server folder";
            return null;
        }

        private static bool IsLog4jFileInServerFolder(string value) => Log4jFileRx.IsMatch(value) && !value.Contains("..");

        private static bool IsNetworkPath(string value) => value.Replace('\\', '/').Contains("//");

        /// <summary>True when any entry of a property value (a path list may join them with ';' or ',') is a path outside the server folder.</summary>
        private static bool NamesOutsidePath(string value, string workingDirectory)
        {
            foreach (var raw in value.Split(';', ','))
            {
                string part = raw.Trim().TrimStart('@');
                if (part.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || part.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (part.Contains("file:", StringComparison.OrdinalIgnoreCase) || IsNetworkPath(part)) return true;
                var drive = DriveRx.Match(part);
                if (drive.Success && drive.Index > 0) return true;
                if ((drive.Success || part.StartsWith('/') || part.StartsWith('\\') || part.Contains("..")) && !IsInside(part, workingDirectory))
                    return true;
            }
            return false;
        }

        private static bool IsInside(string path, string workingDirectory)
        {
            string? full = Resolve(path, workingDirectory);
            string? root = Resolve("", workingDirectory);
            return full != null && root != null
                && full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSameFile(string path, string other, string workingDirectory)
            => Resolve(path, workingDirectory) is string full
                && string.Equals(full, Resolve(other, workingDirectory), StringComparison.OrdinalIgnoreCase);

        private static string? Resolve(string path, string workingDirectory)
        {
            try { return Path.GetFullPath(Path.Combine(workingDirectory, path)); }
            catch { return null; }
        }
    }
}
