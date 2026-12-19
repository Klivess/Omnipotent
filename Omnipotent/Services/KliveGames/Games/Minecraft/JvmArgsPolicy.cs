using System.Text.RegularExpressions;

namespace Omnipotent.Services.KliveGames.Games.Minecraft
{
    /// <summary>
    /// What a server's own "JVM args" field may hold. java.exe runs as the Omnipotent account, and several
    /// JVM options run a program or load code (-XX:OnOutOfMemoryError=, -javaagent, -agentpath, @argfiles,
    /// JMX remote), so the field takes only tuning flags: -XX switches with plain values, -D properties
    /// outside the JDK's own namespaces, -Xss/-Xmn and the module-access options. Memory is set by the RAM
    /// field, so -Xmx/-Xms are refused too.
    /// </summary>
    public static class JvmArgsPolicy
    {
        private static readonly Regex SplitRx = new(@"[\""].+?[\""]|[^ ]+", RegexOptions.Compiled);
        private static readonly Regex SwitchRx = new(@"\A-XX:[+-][A-Za-z0-9_]+\z", RegexOptions.Compiled);
        private static readonly Regex ValueRx = new(@"\A-XX:([A-Za-z0-9_]+)=[A-Za-z0-9._,+%-]*\z", RegexOptions.Compiled);
        private static readonly Regex PropertyRx = new(@"\A-D([A-Za-z0-9._-]+)(?:=(.*))?\z", RegexOptions.Compiled | RegexOptions.Singleline);
        private static readonly Regex SizeRx = new(@"\A-X(?:ss|mn)[0-9]+[kKmMgG]?\z", RegexOptions.Compiled);
        private static readonly Regex ModuleRx = new(@"\A--(?:add-opens|add-exports|add-reads|add-modules|enable-native-access)=[A-Za-z0-9._,/=-]+\z", RegexOptions.Compiled);

        private static readonly string[] DeniedValueNames = { "Flags", "VMOptionsFile" };
        private static readonly string[] JdkPropertyPrefixes = { "java.", "javax.", "jdk.", "sun.", "com.sun." };
        private static readonly HashSet<string> AllowedJdkProperties = new(StringComparer.OrdinalIgnoreCase)
        {
            "java.net.preferIPv4Stack", "java.net.preferIPv6Addresses", "java.awt.headless",
            "sun.stdout.encoding", "sun.stderr.encoding",
        };
        private static readonly HashSet<string> AllowedLog4jProperties = new(StringComparer.OrdinalIgnoreCase)
        {
            "log4j2.formatMsgNoLookups", "log4j.skipJansi", "log4j2.skipJansi",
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
            if (SwitchRx.IsMatch(arg) || SizeRx.IsMatch(arg) || ModuleRx.IsMatch(arg) || arg == "--enable-preview")
                return null;

            var value = ValueRx.Match(arg);
            if (value.Success)
            {
                string name = value.Groups[1].Value;
                if (name.StartsWith("On", StringComparison.OrdinalIgnoreCase) || DeniedValueNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    return "it can run a program or read options from a file";
                return null;
            }

            var prop = PropertyRx.Match(arg);
            if (prop.Success)
            {
                string key = prop.Groups[1].Value;
                string val = prop.Groups[2].Success ? prop.Groups[2].Value : "";
                if (JdkPropertyPrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)) && !AllowedJdkProperties.Contains(key))
                    return "JDK system properties can load code or open remote management";
                if (key.Contains("log4j", StringComparison.OrdinalIgnoreCase) && !AllowedLog4jProperties.Contains(key))
                    return "logging configuration can load scripts";
                if (val.Contains('\\') || val.Contains("..") || val.Contains("file:", StringComparison.OrdinalIgnoreCase)
                    || val.Any(char.IsControl) || Path.IsPathRooted(val))
                    return "property values may not name a path outside the server folder";
                return null;
            }

            return "only -XX tuning flags, -D properties, -Xss/-Xmn and module-access options are allowed";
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
        /// Launch-time backstop for any java command line, whoever built it: the options that make the JVM
        /// run a program or load code from outside the server folder. Catches arguments saved before
        /// <see cref="Validate"/> existed.
        /// </summary>
        public static string? HostCodeRisk(string arg, string workingDirectory)
        {
            string[] denied =
            {
                "-XX:On", "-XX:Flags=", "-XX:VMOptionsFile=", "-javaagent", "-agentpath", "-agentlib", "-Xrun",
                "-Xbootclasspath", "-Djava.system.class.loader", "-Dcom.sun.management", "-Djava.rmi.", "-Dsun.rmi.",
                "-Djava.security.",
            };
            if (denied.Any(d => arg.StartsWith(d, StringComparison.OrdinalIgnoreCase)))
                return $"JVM argument '{arg}' can run a program on the host";
            if (arg.StartsWith("-D", StringComparison.Ordinal) && arg.Contains("log4j", StringComparison.OrdinalIgnoreCase)
                && (arg.Contains("config", StringComparison.OrdinalIgnoreCase) || arg.Contains("script", StringComparison.OrdinalIgnoreCase)))
                return $"JVM argument '{arg}' can load logging scripts";
            if (arg.StartsWith("@", StringComparison.Ordinal) && !string.IsNullOrEmpty(workingDirectory))
            {
                string root = Path.GetFullPath(workingDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string file;
                try { file = Path.GetFullPath(Path.Combine(workingDirectory, arg.Substring(1))); }
                catch { return $"JVM argument file '{arg}' is not a valid path"; }
                if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    return $"JVM argument file '{arg}' is outside the server folder";
            }
            return null;
        }
    }
}
