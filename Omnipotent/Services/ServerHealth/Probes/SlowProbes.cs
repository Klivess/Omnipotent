using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>
    /// What changes by the day rather than the second: the machine, its parts and their health. Nothing here throws;
    /// what could not be read is said in <see cref="HardwareReport.NotKnown"/>.
    /// </summary>
    internal sealed class SlowProbes : IDisposable
    {
        private const double GB = 1024.0 * 1024 * 1024;
        private readonly object gate = new();
        private readonly ThermalZones zones = new();
        /// <summary>Memory cannot be swapped while the machine runs, so it is asked once.</summary>
        private List<MemoryModule>? modules;

        public MachineInfo ReadMachine()
        {
            var machine = new MachineInfo { Name = Environment.MachineName, Os = "Windows", LogicalProcessors = Environment.ProcessorCount };
            Try(() => machine.Os = OsName(), null, null);
            Try(() => machine.Processor = ProcessorName(), null, null);
            Try(() => machine.Cores = Cores(), null, null);
            Try(() => machine.MemoryTotalMB = NativeMethods.GetPhysicallyInstalledSystemMemory(out long kb) ? kb / 1024.0 : UsableMemoryMB(), null, null);
            machine.BootedMs = BootedMs();
            Try(() =>
            {
                using var self = Process.GetCurrentProcess();
                machine.OmnipotentStartedMs = new DateTimeOffset(self.StartTime).ToUnixTimeMilliseconds();
            }, null, null);
            return machine;
        }

        public HardwareReport ReadHardware(CancellationToken ct)
        {
            lock (gate)
            {
                var report = new HardwareReport { AtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                var missing = report.NotKnown;
                Try(() => report.Disks = DiskHealth.Read(missing), missing, "The health of the disks");
                if (ct.IsCancellationRequested) return report;

                Try(() => report.Memory = modules ??= MemoryModules(), missing, "The memory modules");
                Try(() => report.Temperatures = Temperatures(), missing, "Temperatures");
                if (!report.Temperatures.Any(t => t.Name == "Processor"))
                    missing.Add(zones.OnlyMadeUp
                        ? "The processor's temperature: the mainboard has no real sensor for Windows, it always gives the same made-up figure."
                        : "The processor's temperature: this machine does not give it to Windows.");
                if (ct.IsCancellationRequested) return report;

                Try(() => (report.Events, report.EventsFromMs) = WindowsEvents.Read(missing, BootedMs(), index => report.Disks.Find(d => d.Index == index) is { } disk ? NameWithDrives(disk.Name, disk.Drives) : null, ct),
                    missing, "Crashes, power cuts and hardware errors");
                Try(() =>
                {
                    report.RestartReasons = WindowsUpdates.RestartReasons();
                    report.RestartPending = report.RestartReasons.Count > 0;
                }, missing, "Whether Windows wants a restart");
                Try(() =>
                {
                    if (WindowsUpdates.Last() is { } last) (report.LastWindowsUpdateMs, report.LastWindowsUpdate) = (last.AtMs, last.Title);
                    else missing.Add("The last Windows update: there is no record of one.");
                }, missing, "The last Windows update");
                Try(() => (report.Model, report.Bios) = ModelAndBios(), missing, "The model of the machine");
                Try(() => report.PowerPlan = PowerPlan(), missing, "The power plan");
                Try(() => report.OnBattery = OnBattery(), missing, "Whether it runs on battery");
                return report;
            }
        }

        public List<VolumeNow> ReadVolumes()
        {
            var volumes = new List<VolumeNow>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady || drive.TotalSize <= 0) continue;
                    double total = drive.TotalSize / GB, free = drive.TotalFreeSpace / GB;
                    volumes.Add(new VolumeNow
                    {
                        Drive = drive.Name.TrimEnd('\\'),
                        Label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? null : drive.VolumeLabel,
                        TotalGB = total,
                        FreeGB = free,
                        UsedPct = 100 * (total - free) / total,
                    });
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Unplugged or locked between being listed and being asked.
                }
            }
            return volumes;
        }

        /// <summary>What Windows can hand out once its page files have grown as far as they may and their drives have room for, MB. NaN when that cannot be told.</summary>
        public double ReadCommitCeilingMB()
        {
            double ceiling = double.NaN;
            Try(() =>
            {
                var memory = new MemoryNow();
                MemoryCounters.Read(memory);
                ceiling = memory.CommitLimitMB + PageFiles.CanGrowMB(PageFiles.Read(), FreeMB);
            }, null, null);
            return ceiling;

            static double FreeMB(string letter) => new DriveInfo(letter) is { IsReady: true } drive ? drive.TotalFreeSpace / (1024.0 * 1024) : 0;
        }

        public List<TemperatureReading> ReadTemperatures()
        {
            lock (gate)
            {
                var result = new List<TemperatureReading>();
                Try(() => result = Temperatures(), null, null);
                return result;
            }
        }

        private List<TemperatureReading> Temperatures()
        {
            var result = zones.Read();
            var drives = DiskList.DrivesByDisk();
            foreach (int index in DiskList.Indexes(drives.Keys))
            {
                using var handle = NativeMethods.OpenDevice(DiskList.PathOf(index));
                if (handle == null || DiskList.Describe(index, handle) is not { Type: not "Virtual disk" } facts) continue;
                if (DiskList.Temperature(handle, facts.IsNvme) is { } sensor)
                    result.Add(new TemperatureReading { Name = NameWithDrives(facts.Name, drives.GetValueOrDefault(index) ?? []), Celsius = sensor.Celsius, IsDisk = true });
            }
            return result;
        }

        private static string NameWithDrives(string name, string[] drives) => drives.Length == 0 ? name : $"{name} ({string.Join(", ", drives)})";

        private static void Try(Action read, List<string>? missing, string? what)
        {
            try
            {
                read();
            }
            catch (Exception ex)
            {
                missing?.Add($"{what}: {(ex is UnauthorizedAccessException or System.Security.SecurityException ? "Windows allows this only to an administrator." : $"Windows did not answer ({ex.GetType().Name}).")}");
            }
        }

        private static string OsName()
        {
            using var version = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return OsName(version?.GetValue("ProductName") as string, version?.GetValue("CurrentBuild") as string);
        }

        /// <summary>Windows 11 still calls itself Windows 10 in the registry; only its build number tells.</summary>
        internal static string OsName(string? product, string? build)
        {
            string name = string.IsNullOrWhiteSpace(product) ? "Windows" : product.Trim();
            if (int.TryParse(build, out int number) && number >= 22000) name = name.Replace("Windows 10", "Windows 11");
            return string.IsNullOrWhiteSpace(build) ? name : $"{name} {build}";
        }

        private static string ProcessorName()
        {
            using var first = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            return string.Join(' ', ((string?)first?.GetValue("ProcessorNameString") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }

        private static int Cores()
        {
            int length = 0;
            NativeMethods.GetLogicalProcessorInformation([], ref length);
            var buffer = new byte[Math.Max(length, 1)];
            if (!NativeMethods.GetLogicalProcessorInformation(buffer, ref length)) return 0;
            const int entrySize = 32, isCore = 0;
            int cores = 0;
            for (int at = 0; at + entrySize <= length; at += entrySize)
                if (Raw.I32(buffer, at + 8) == isCore) cores++;
            return cores;
        }

        private static double UsableMemoryMB()
        {
            var memory = new MemoryNow();
            MemoryCounters.Read(memory);
            return memory.TotalMB;
        }

        private static long BootedMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Environment.TickCount64;

        private static List<MemoryModule> MemoryModules()
        {
            var result = new List<MemoryModule>();
            foreach (var row in Wmi.Query(@"root\cimv2", "SELECT DeviceLocator, Capacity, Speed, ConfiguredClockSpeed, Manufacturer FROM Win32_PhysicalMemory"))
                using (row) result.Add(Module(name => row[name]));
            return result;
        }

        /// <summary>Windows lists a module only where there is one, so without a size it is one of unknown size.</summary>
        internal static MemoryModule Module(Func<string, object?> field)
        {
            double? Number(string name) => field(name) is { } value && Convert.ToDouble(value) > 0 ? Convert.ToDouble(value) : null;
            return new MemoryModule
            {
                Slot = (field("DeviceLocator") as string)?.Trim() ?? "",
                SizeGB = Number("Capacity") / GB ?? double.NaN,
                SpeedMHz = Number("ConfiguredClockSpeed") ?? Number("Speed"),
                Maker = Named(field("Manufacturer") as string),
            };
        }

        /// <summary>Null for the fillers makers leave in ("To be filled by O.E.M.") and for bare numbers.</summary>
        internal static string? Named(string? text)
        {
            text = text?.Trim();
            if (string.IsNullOrEmpty(text) || text.All(c => Uri.IsHexDigit(c) || c is 'x' or 'X')) return null;
            string[] fillers = ["System Product Name", "System manufacturer", "To be filled", "Default string", "Not Specified", "Unknown", "Undefined", "O.E.M", "None"];
            return fillers.Any(filler => text.Contains(filler, StringComparison.OrdinalIgnoreCase)) ? null : text;
        }

        private static readonly Regex CompanyForm = new(@",?\s+(Computer Inc|Inc|Incorporated|Corp|Corporation|Co|Ltd|International|Technology)\b.*$", RegexOptions.IgnoreCase);

        private static (string? Model, string? Bios) ModelAndBios()
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            if (key == null) return (null, null);
            string? Text(string name) => Named(key.GetValue(name) as string) is { } text ? CompanyForm.Replace(text, "") : null;
            // A PC built from parts has no model, only a mainboard.
            string? model = Text("SystemProductName") is { } product ? Join(Text("SystemManufacturer"), product) : Join(Text("BaseBoardManufacturer"), Text("BaseBoardProduct"));
            string? version = (key.GetValue("BIOSVersion") as string)?.Trim(), date = key.GetValue("BIOSReleaseDate") as string;
            string? bios = string.IsNullOrEmpty(version) ? null : Join(Text("BIOSVendor"), version);
            // The date is always written the American way.
            if (bios != null && DateTime.TryParseExact(date, "MM/dd/yyyy", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var released))
                bios += string.Create(System.Globalization.CultureInfo.InvariantCulture, $", {released:d MMMM yyyy}");
            return (model, bios);

            static string? Join(string? maker, string? name) =>
                name == null ? maker : maker == null || name.StartsWith(maker.Split(' ')[0], StringComparison.OrdinalIgnoreCase) ? name : $"{maker} {name}";
        }

        private static string? PowerPlan()
        {
            if (NativeMethods.PowerGetActiveScheme(IntPtr.Zero, out IntPtr scheme) != 0) return null;
            try
            {
                var buffer = new byte[1024];
                int length = buffer.Length;
                return NativeMethods.PowerReadFriendlyName(IntPtr.Zero, scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref length) == 0
                    ? Encoding.Unicode.GetString(buffer, 0, length).TrimEnd('\0') : null;
            }
            finally
            {
                NativeMethods.LocalFree(scheme);
            }
        }

        private static bool? OnBattery()
        {
            var status = new byte[12];
            if (!NativeMethods.GetSystemPowerStatus(status)) throw new InvalidOperationException($"Error {Marshal.GetLastWin32Error()}");
            return status[0] switch { 0 => true, 1 => false, _ => null };
        }

        public void Dispose() => zones.Dispose();
    }
}
