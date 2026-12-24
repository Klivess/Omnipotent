using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>
    /// What Windows wrote down about the machine: stops nobody asked for, blue screens, hardware and disk errors,
    /// running out of memory, and Omnipotent's own crashes.
    /// </summary>
    internal static class WindowsEvents
    {
        internal const int Days = 30, AtMost = 60;
        /// <summary>A disk in trouble can write thousands. The newest are enough to say so.</summary>
        private const int ReadAtMost = 1000;
        /// <summary>One stop is written down by up to three parts of Windows as it starts again.</summary>
        private static readonly TimeSpan SameStart = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan SameCrash = TimeSpan.FromMinutes(2);

        /// <param name="Data">By name, or by position ("0", "1") where Windows gives none.</param>
        internal sealed record LogEntry(string Provider, int Id, int Level, long AtMs, Dictionary<string, string> Data, string? Binary, XElement? User = null);

        /// <summary>One question to one log. What matters most is asked for on its own, so that a flood of the rest cannot push it out.</summary>
        /// <param name="Data">A second condition, on what the entry says rather than who wrote it.</param>
        private sealed record Question(string Log, string What, string From, string? Data = null);

        private const string Stopped = """
            (Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41)
            or (Provider[@Name='EventLog'] and EventID=6008)
            or Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting']
            or (Provider[@Name='Microsoft-Windows-Resource-Exhaustion-Detector'] and EventID=2004)
            """;
        private const string Parts = """
            Provider[@Name='Microsoft-Windows-WHEA-Logger' or @Name='disk' or @Name='Ntfs'
                or @Name='Microsoft-Windows-Ntfs' or @Name='storahci' or @Name='stornvme' or @Name='volmgr'] and EventID!=98
            """;
        // Some of the worst are written down as mere warnings: see One.
        private const string Serious = "(Level=1 or Level=2 or EventID=29 or EventID=52 or EventID=150 or EventID=154) and ";
        private const string Mild = "Level=3 and EventID!=29 and EventID!=52 and EventID!=150 and EventID!=154 and ";

        /// <summary>Where the entries come from; a test has its own.</summary>
        internal interface ILog
        {
            /// <summary>Newest first.</summary>
            IEnumerable<LogEntry> Entries(string log, string filter);
            DateTime Oldest(string log);
        }

        /// <param name="diskName">What the disk with this number is called now.</param>
        /// <returns>What was found, and how far back both logs go: null when one of them would not open.</returns>
        public static (List<MachineEvent> Events, long? FromMs) Read(List<string> notKnown, long bootedMs, Func<int, string?> diskName, CancellationToken ct, string program = "Omnipotent.exe", ILog? source = null)
        {
            source ??= new WindowsLog();
            var questions = new Question[]
            {
                new("System", "Power cuts, blue screens and running out of memory", Stopped),
                new("System", "Serious hardware and disk errors", Serious + Parts),
                new("System", "Warnings about hardware and disks", Mild + Parts),
                // Windows writes 98 for every healthy drive as well, and not as an error for the others.
                new("System", "Damaged drives", "Provider[@Name='Microsoft-Windows-Ntfs'] and EventID=98", "Data[@Name='CorruptionActionState']!='0'"),
                new("Application", "Crashes of Omnipotent", "(Provider[@Name='Application Error'] and EventID=1000) or (Provider[@Name='Application Hang'] and EventID=1002)", $"Data='{program}'"),
                new("Application", "The reasons for crashes of Omnipotent", "Provider[@Name='.NET Runtime'] and EventID=1026"),
            };
            var raw = new List<LogEntry>();
            var now = DateTime.UtcNow;
            DateTime? from = now.AddDays(-Days);
            foreach (var (log, what) in new[] { ("System", "power cuts, blue screens and hardware errors"), ("Application", "crashes of Omnipotent") })
            {
                try
                {
                    foreach (var question in questions.Where(q => q.Log == log))
                        if (Ask(source, question, raw, ct) is { } reached)
                            notKnown.Add(string.Create(CultureInfo.InvariantCulture, $"{question.What} from more than {Span(now - reached)} ago: so many were written down since then that only the newest {ReadAtMost:N0} were read."));
                    var oldest = source.Oldest(log);
                    if (oldest > from) from = oldest;
                    if (now - oldest < TimeSpan.FromDays(Days - 1))
                        notKnown.Add($"Earlier {what}: Windows' {log.ToLowerInvariant()} log only goes back {Span(now - oldest)}.");
                }
                catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
                {
                    from = null;
                    notKnown.Add($"{char.ToUpperInvariant(what[0])}{what[1..]}: Windows would not open its {log.ToLowerInvariant()} log.");
                }
            }
            var events = Describe(raw, program, bootedMs, diskName);
            if (events.Count > AtMost)
            {
                notKnown.Add($"Another {events.Count - AtMost} of the errors Windows wrote down: only the {AtMost} that matter most are listed.");
                events = MostTelling(events);
            }
            return (events, from is { } known ? new DateTimeOffset(known).ToUnixTimeMilliseconds() : null);
        }

        /// <summary>Hardware and disk errors make room for the rest, the mild ones first and then the oldest.</summary>
        private static List<MachineEvent> MostTelling(List<MachineEvent> events) =>
            events.OrderBy(e => e.Kind is not ("hardware" or "disk") ? 0 : e.Severity == HealthTone.Crit ? 1 : 2)
                .ThenByDescending(e => e.AtMs).Take(AtMost).OrderByDescending(e => e.AtMs).ToList();

        /// <summary>Null when everything was read, else how far back it got before there were too many.</summary>
        private static DateTime? Ask(ILog source, Question question, List<LogEntry> into, CancellationToken ct)
        {
            string from = string.Join(' ', question.From.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            string filter = $"*[System[TimeCreated[timediff(@SystemTime) <= {(long)TimeSpan.FromDays(Days).TotalMilliseconds}] and ({from})]{(question.Data == null ? "" : $" and EventData[{question.Data}]")}]";
            int read = 0;
            foreach (var entry in source.Entries(question.Log, filter))
            {
                if (ct.IsCancellationRequested) return null;
                if (read++ == ReadAtMost) return DateTimeOffset.FromUnixTimeMilliseconds(into[^1].AtMs).UtcDateTime;
                into.Add(entry);
            }
            return null;
        }

        private sealed class WindowsLog : ILog
        {
            public IEnumerable<LogEntry> Entries(string log, string filter)
            {
                using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, filter) { ReverseDirection = true });
                while (true)
                {
                    using var record = reader.ReadEvent();
                    if (record == null) yield break;
                    yield return Parse(record.ToXml());
                }
            }

            public DateTime Oldest(string log)
            {
                using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName));
                using var first = reader.ReadEvent();
                return first?.TimeCreated?.ToUniversalTime() ?? DateTime.UtcNow;
            }
        }

        internal static LogEntry Parse(string xml)
        {
            var root = XElement.Parse(xml);
            XNamespace ns = root.Name.Namespace;
            var system = root.Element(ns + "System")!;
            var at = DateTimeOffset.Parse(system.Element(ns + "TimeCreated")!.Attribute("SystemTime")!.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            var data = new Dictionary<string, string>();
            var given = root.Element(ns + "EventData");
            int position = 0;
            foreach (var item in given?.Elements(ns + "Data") ?? [])
            {
                data[position++.ToString()] = item.Value;
                if (item.Attribute("Name") is { } name) data[name.Value] = item.Value;
            }
            return new LogEntry(system.Element(ns + "Provider")!.Attribute("Name")!.Value, (int)system.Element(ns + "EventID")!, (int?)system.Element(ns + "Level") ?? 4,
                at.ToUnixTimeMilliseconds(), data, given?.Element(ns + "Binary")?.Value, root.Element(ns + "UserData"));
        }

        /// <summary>In words, with what belongs together put together, newest first.</summary>
        internal static List<MachineEvent> Describe(IReadOnlyList<LogEntry> raw, string program, long bootedMs, Func<int, string?> diskName)
        {
            var found = new List<MachineEvent>();
            found.AddRange(Stops(raw.Where(IsStop)));
            found.AddRange(Crashes(raw.Where(e => e.Provider is "Application Error" or ".NET Runtime" or "Application Hang"), program));
            foreach (var e in raw)
                if (One(e, bootedMs, diskName) is { } known) found.Add(known);

            var merged = new List<MachineEvent>();
            foreach (var e in found.OrderByDescending(e => e.AtMs))
            {
                var same = merged.Find(m => m.Kind == e.Kind && m.Title == e.Title && m.Detail == e.Detail && m.AtMs - e.AtMs < TimeSpan.FromDays(1).TotalMilliseconds);
                if (same != null) same.Count++;
                else merged.Add(e);
            }
            return merged;
        }

        private static bool IsStop(LogEntry e) =>
            (e.Provider == "Microsoft-Windows-Kernel-Power" && e.Id == 41) || (e.Provider == "EventLog" && e.Id == 6008)
            || (e.Provider == "Microsoft-Windows-WER-SystemErrorReporting" && e.Id == 1001);

        private static IEnumerable<MachineEvent> Stops(IEnumerable<LogEntry> events)
        {
            var group = new List<LogEntry>();
            foreach (var e in events.OrderBy(e => e.AtMs))
            {
                // A second "41" is a second stop, however soon it came.
                if (group.Count > 0 && (e.AtMs - group[^1].AtMs > SameStart.TotalMilliseconds || (e.Id == 41 && group.Exists(g => g.Id == 41))))
                {
                    yield return Stop(group);
                    group.Clear();
                }
                group.Add(e);
            }
            if (group.Count > 0) yield return Stop(group);
        }

        private static MachineEvent Stop(List<LogEntry> group)
        {
            var power = group.Find(e => e.Id == 41);
            var report = group.Find(e => e.Id == 1001);
            long cameBack = group[0].AtMs;
            // The entry is written when Windows starts again. Only one of them says when it had stopped.
            long? stopped = group.Select(e => e.Id == 6008 ? StoppedAt(e.Binary) : null).FirstOrDefault(at => at != null);
            if (stopped > cameBack || cameBack - stopped > TimeSpan.FromDays(Days).TotalMilliseconds) stopped = null;

            uint code = report != null ? HexCode(report.Data.GetValueOrDefault("param1") ?? report.Data.GetValueOrDefault("0")) : 0;
            if (code == 0 && uint.TryParse(power?.Data.GetValueOrDefault("BugcheckCode"), out uint fromPower)) code = fromPower;
            bool heldDown = long.TryParse(power?.Data.GetValueOrDefault("PowerButtonTimestamp"), out long pressed) && pressed != 0;

            var detail = new List<string>();
            if (code != 0) detail.Add(StopCodeInWords(code));
            else if (heldDown) detail.Add("Someone held the power button down.");
            if (stopped is { } from) detail.Add($"It was back after {Span(TimeSpan.FromMilliseconds(cameBack - from))}.");
            bool blueScreen = code != 0 || report != null;
            return new MachineEvent
            {
                AtMs = stopped ?? cameBack,
                BackMs = cameBack,
                Kind = blueScreen ? "bluescreen" : "shutdown",
                Severity = HealthTone.Crit,
                Title = blueScreen ? "Windows crashed with a blue screen" : "The server stopped without shutting down (power cut, freeze or reset)",
                Detail = detail.Count > 0 ? string.Join(' ', detail) : null,
            };
        }

        /// <summary>Two dates of 16 bytes, the second in universal time. The text next to them follows the language of Windows.</summary>
        internal static long? StoppedAt(string? binary)
        {
            if (binary is not { Length: >= 64 }) return null;
            try
            {
                var bytes = Convert.FromHexString(binary.AsSpan(32, 32));
                int Part(int i) => BitConverter.ToUInt16(bytes, i * 2);
                return new DateTimeOffset(Part(0), Part(1), Part(3), Part(4), Part(5), Part(6), TimeSpan.Zero).ToUnixTimeMilliseconds();
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                return null;
            }
        }

        private static uint HexCode(string? text) =>
            text != null && Regex.Match(text, "0x([0-9a-fA-F]+)") is { Success: true } match
            && uint.TryParse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint code) ? code : 0;

        private static string StopCodeInWords(uint code)
        {
            string? why = code switch
            {
                0x0A or 0xD1 or 0x3B or 0x7E or 0x1E or 0x139 or 0xC4 or 0xC2 or 0x18 => "a driver or a part of Windows did something it must not",
                0x1A or 0x50 or 0x4E or 0x19 => "something in memory was damaged, by faulty memory or by a driver",
                0x9F => "a device would not go to sleep or wake up",
                0x116 or 0x117 or 0x119 or 0x10E => "the graphics card or its driver stopped answering",
                0x124 => "the hardware reported an error it could not correct",
                0x133 or 0x101 => "a driver or a processor core kept Windows waiting too long",
                0xEF or 0xF4 => "a program Windows cannot do without stopped",
                0x77 or 0x7A or 0x24 or 0x7B or 0xED => "a drive could not be read",
                0x154 => "the compressed memory store failed, often because of a drive or faulty memory",
                _ => null,
            };
            return why != null ? $"The reason it gave: {why} (code 0x{code:X})." : $"The code it gave is 0x{code:X}.";
        }

        private static MachineEvent? One(LogEntry e, long bootedMs, Func<int, string?> diskName)
        {
            MachineEvent Event(string kind, string severity, string title, (string? Detail, string? About) known = default) =>
                new() { AtMs = e.AtMs, Kind = kind, Severity = severity, Title = title, Detail = known.Detail, About = known.About };

            switch (e.Provider)
            {
                case "Microsoft-Windows-WHEA-Logger":
                    (string?, string?) where = e.Id switch
                    {
                        16 or 17 => ("It was in a graphics card, SSD, network card or their slot.", "Card or slot"),
                        18 or 19 or 28 or 29 => ("The processor reported it.", "Processor"),
                        46 or 47 => ("A memory module reported it.", "Memory module"),
                        _ => default,
                    };
                    // Windows writes 29 down as a mere warning, but it is a fatal one.
                    return e.Level == 3 && e.Id != 29
                        ? Event("hardware", HealthTone.Warn, "The hardware made an error and corrected it", where)
                        : Event("hardware", HealthTone.Crit, "The hardware made an error it could not correct", where);

                case "disk" or "storahci" or "stornvme":
                    // Disk numbers can change when the machine starts, so an older entry cannot be put to a disk by name.
                    (string?, string?) on = e.AtMs >= bootedMs && Regex.Match(e.Data.GetValueOrDefault("0") ?? "", @"Harddisk(\d+)\\") is { Success: true } match
                        && diskName(int.Parse(match.Groups[1].Value)) is { } name ? ($"It was {name}.", name) : default;
                    return e.Id switch
                    {
                        7 => Event("disk", HealthTone.Crit, "A disk has a part that can no longer be read", on),
                        52 => Event("disk", HealthTone.Crit, "A disk expects to fail soon", on),
                        154 => Event("disk", HealthTone.Crit, "A disk failed to do what it was asked", on),
                        157 => Event("disk", HealthTone.Warn, "A disk was disconnected while in use", on),
                        51 => Event("disk", HealthTone.Warn, "Moving memory to or from a disk went wrong", on),
                        129 => Event("disk", HealthTone.Warn, "A disk stopped answering and was reset", on),
                        153 => Event("disk", HealthTone.Warn, "A disk was too slow to answer and had to be asked again", on),
                        11 => Event("disk", HealthTone.Warn, "A disk's connection had an error", on),
                        _ => Event("disk", HealthTone.Warn, "A disk reported a problem", on),
                    };

                case "Ntfs" or "Microsoft-Windows-Ntfs":
                    string named = new[] { "DriveName", "VolumeId", "VolumeName", "0" }.Select(name => e.Data.GetValueOrDefault(name)).FirstOrDefault(value => value != null) ?? "";
                    (string?, string?) drive = Regex.Match(named, @"\b[A-Z]:") is { Success: true } letter ? ($"It was drive {letter.Value[0]}.", letter.Value) : default;
                    return e.Id switch
                    {
                        55 or 98 or 131 => Event("disk", HealthTone.Crit, "The files on a drive are damaged and it needs checking", drive),
                        150 => Event("disk", HealthTone.Crit, "A disk has a part that can no longer be read", drive),
                        162 => Event("disk", HealthTone.Crit, "A drive gave back something else than was written to it", drive),
                        130 => Event("disk", HealthTone.Warn, "Damaged files on a drive were repaired", drive),
                        50 or 57 or 140 => Event("disk", HealthTone.Warn, "Windows could not save everything to a drive", drive),
                        _ => Event("disk", HealthTone.Warn, "A drive's file system reported a problem", drive),
                    };

                // The others are about where a crash report would go, and come back at every start.
                case "volmgr" when e.Id == 161:
                    return Event("disk", HealthTone.Warn, "Windows could not save its report of a crash");

                case "Microsoft-Windows-Resource-Exhaustion-Detector":
                    return Event("memory", HealthTone.Crit, "Windows ran out of memory to give to programs", (LargestHolders(e.User), null));

                default:
                    return null;
            }
        }

        /// <summary>The entry lists the three programs that held most.</summary>
        internal static string? LargestHolders(XElement? user)
        {
            if (user == null) return null;
            var holders = new List<string>();
            foreach (var process in user.Descendants().Where(e => Regex.IsMatch(e.Name.LocalName, @"^Process_\d$")))
            {
                string? file = process.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value;
                if (string.IsNullOrWhiteSpace(file) || !double.TryParse(process.Elements().FirstOrDefault(e => e.Name.LocalName == "CommitCharge")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double bytes)) continue;
                holders.Add($"{ProgramNames.For(file).Name} ({bytes / (1024.0 * 1024 * 1024):0.0} GB)");
            }
            return holders.Count > 0 ? $"Most was held by {string.Join(", ", holders)}." : null;
        }

        private static IEnumerable<MachineEvent> Crashes(IEnumerable<LogEntry> events, string program)
        {
            // Unhandled .NET errors are written down twice, and only the first says what the error was.
            long lastExplained = long.MinValue;
            foreach (var e in events.OrderBy(e => e.AtMs).ThenBy(e => e.Provider == ".NET Runtime" ? 0 : 1))
            {
                string first = e.Data.GetValueOrDefault("0") ?? "";
                if (e.Provider == ".NET Runtime")
                {
                    if (!first.Contains($"Application: {program}", StringComparison.OrdinalIgnoreCase)) continue;
                    lastExplained = e.AtMs;
                    yield return Crash(e, "Omnipotent crashed", Explain(first));
                    continue;
                }
                if (!first.Equals(program, StringComparison.OrdinalIgnoreCase)) continue;
                if (e.Provider == "Application Hang") yield return Crash(e, "Omnipotent stopped responding", null);
                else if (lastExplained == long.MinValue || e.AtMs - lastExplained > SameCrash.TotalMilliseconds)
                    yield return Crash(e, "Omnipotent crashed", NativeCrash(e.Data.GetValueOrDefault("3"), e.Data.GetValueOrDefault("6")));
            }

            static MachineEvent Crash(LogEntry e, string title, string? detail) =>
                new() { AtMs = e.AtMs, Kind = "omnipotent-crash", Severity = HealthTone.Crit, Title = title, Detail = detail };
        }

        /// <summary>"NullReferenceException in OmniDefence.ServiceMain: Object reference not set…" out of the runtime's report.</summary>
        internal static string? Explain(string report)
        {
            string? Line(string start) => report.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(start, StringComparison.Ordinal))?[start.Length..].Trim();

            string? where = Regex.Match(report, @"at (Omnipotent\.[^\s(\[]+)") is { Success: true } frame ? MethodIn(frame.Groups[1].Value) : null;
            if (Line("Exception Info:") is { Length: > 0 } error)
            {
                int colon = error.IndexOf(':');
                string type = (colon < 0 ? error : error[..colon]).Split(' ')[0].Split('.')[^1], message = colon < 0 ? "" : error[(colon + 1)..].Trim();
                return Shorten($"{type}{(where == null ? "" : $" in {where}")}{(message.Length > 0 ? $": {message}" : "")}");
            }
            if (report.Contains("stack overflow", StringComparison.OrdinalIgnoreCase)) return $"A method kept calling itself until there was no room left{(where == null ? "" : $", in {where}")}.";
            if (Line("Message:") is { Length: > 0 } message2) return Shorten(message2);
            return Line("Description:");
        }

        /// <summary>"Store.Save" out of "Omnipotent.Services.X.Store.&lt;&gt;c.&lt;&lt;Save&gt;b__12_0&gt;d.MoveNext": the compiler keeps the real name of an async method or lambda in angle brackets.</summary>
        internal static string MethodIn(string frame)
        {
            int made = frame.IndexOf('<');
            var parts = (made < 0 ? frame : frame[..made]).Split('.', '+').Where(part => part.Length > 0).ToList();
            if (made >= 0 && Regex.Match(frame, @"<(\w+)>") is { Success: true } real) parts.Add(real.Groups[1].Value);
            return string.Join('.', parts.TakeLast(2));
        }

        private static string? NativeCrash(string? module, string? code)
        {
            string? why = code?.ToLowerInvariant() switch
            {
                "c0000005" => "It used memory that was not its own",
                "c00000fd" => "A method kept calling itself until there was no room left",
                "c0000374" => "Its memory was damaged",
                "c0000409" => "It found itself damaged and stopped",
                "c0000017" or "e0000008" => "Windows had no memory left to give it",
                _ => null,
            };
            // What Windows writes when it crashed in code that .NET had compiled.
            if (string.IsNullOrWhiteSpace(module) || module.Equals("unknown", StringComparison.OrdinalIgnoreCase)) return why == null ? null : why + ".";
            return why == null ? $"It happened in {module}." : $"{why}, in {module}.";
        }

        private static string Shorten(string text) => text.Length <= 240 ? text : text[..239].TrimEnd() + "…";

        internal static string Span(TimeSpan time)
        {
            static string Of(double count, string unit) => $"{count:0} {unit}{(Math.Round(count) == 1 ? "" : "s")}";
            return time.TotalMinutes < 1.5 ? "about a minute"
                : time.TotalMinutes < 90 ? Of(time.TotalMinutes, "minute")
                : time.TotalHours < 36 ? Of(time.TotalHours, "hour")
                : Of(time.TotalDays, "day");
        }
    }
}
