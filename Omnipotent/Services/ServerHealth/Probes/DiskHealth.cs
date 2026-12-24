using System.Management;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>
    /// What each physical disk says about its own health. NVMe disks are asked directly, which needs no rights;
    /// for the others Windows keeps the counters and shows them only to an administrator.
    /// </summary>
    internal static class DiskHealth
    {
        private const string StorageScope = @"root\Microsoft\Windows\Storage";
        /// <summary>Some disks fill a counter they do not support with a huge number.</summary>
        private const double AbsurdCount = 1e9;

        internal sealed record Verdict(int Health, int[] Status);
        internal sealed record Counters(double? TemperatureC, double? WearPct, double? PowerOnHours, double? ReadErrors, double? WriteErrors);

        public static List<PhysicalDisk> Read(List<string> notKnown)
        {
            Dictionary<int, Verdict>? verdicts = null;
            Dictionary<int, Counters>? counters = null;
            string? noCounters = null;
            try
            {
                verdicts = Verdicts();
            }
            catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                notKnown.Add("Windows' own verdict on the health of the disks: it did not answer.");
            }

            var disks = new List<PhysicalDisk>();
            var without = new List<string>();
            var drives = DiskList.DrivesByDisk();
            foreach (int index in DiskList.Indexes(drives.Keys))
            {
                using var handle = NativeMethods.OpenDevice(DiskList.PathOf(index));
                if (handle == null || DiskList.Describe(index, handle, askSize: true) is not { } facts) continue;
                var nvme = facts.IsNvme ? DiskList.NvmeLog(handle) : null;
                bool isVirtual = facts.Type == "Virtual disk";
                Counters? kept = null;
                if (nvme == null && !isVirtual)
                {
                    if (counters == null) (counters, noCounters) = ReadCounters();
                    kept = counters.GetValueOrDefault(index);
                    if (kept is not ({ PowerOnHours: not null } or { ReadErrors: not null })) without.Add(facts.Name);
                }

                var sensor = isVirtual ? null : DiskList.Temperature(handle, facts.IsNvme);
                var disk = new PhysicalDisk
                {
                    Index = index,
                    Name = facts.Name,
                    Type = facts.Type,
                    SizeGB = facts.Bytes > 0 ? facts.Bytes / (1024.0 * 1024 * 1024) : double.NaN,
                    Drives = drives.GetValueOrDefault(index) ?? [],
                    TemperatureC = sensor?.Celsius ?? kept?.TemperatureC,
                    WarnAtC = sensor?.WarnAt,
                    // A hard disk does not wear by being written to, but some report 0 here all the same.
                    WearPct = nvme?.WearPct ?? (facts.Type == "Hard disk" ? null : kept?.WearPct),
                    PowerOnHours = nvme?.PowerOnHours ?? kept?.PowerOnHours,
                    ReadErrors = nvme?.Errors ?? kept?.ReadErrors,
                    WriteErrors = kept?.WriteErrors,
                };
                (disk.Health, disk.HealthDetail) = Judge(verdicts?.GetValueOrDefault(index), nvme?.Warnings ?? 0, disk);
                disks.Add(disk);
            }
            if (without.Count > 0) notKnown.Add($"Wear, hours in use and errors of {string.Join(" and ", without)}: {noCounters ?? "the disk does not report them."}");
            return disks;
        }

        /// <summary>
        /// The worst of what Windows and the disk say. Heat is not part of it, since a hot disk can be a sound one: the
        /// disk's own alarm about that is only noted, for a rule of its own.
        /// </summary>
        internal static (string Tone, string? Detail) Judge(Verdict? windows, int alarms, PhysicalDisk disk)
        {
            disk.SaysTooHot = (alarms & 2) != 0;
            var bad = new List<string>();
            var worrying = new List<string>();
            if (windows != null)
            {
                string? status = windows.Status.Select(StatusInWords).FirstOrDefault(text => text != null);
                if (windows.Health == 2) bad.Add(status ?? "Windows says this disk is failing.");
                else if (windows.Health == 1) worrying.Add(status ?? "Windows says something is wrong with this disk.");
            }
            if ((alarms & 4) != 0) bad.Add("The disk says it can no longer be relied on.");
            if ((alarms & 8) != 0) bad.Add("The disk can only be read now, not written to.");
            if ((alarms & 1) != 0) bad.Add("The disk has used up its spare space for replacing worn parts.");
            if ((alarms & 16) != 0) worrying.Add("The disk could lose the last things written to it in a power cut.");
            if (disk.WearPct >= 90) worrying.Add($"It has used {disk.WearPct:0}% of the writing it was made for.");
            if (Believed(disk.ReadErrors) is > 0 and var reads) worrying.Add($"It could not read back data {Times(reads)}.");
            if (Believed(disk.WriteErrors) is > 0 and var writes) worrying.Add($"It could not write data {Times(writes)}.");

            string? detail = bad.Count + worrying.Count == 0 ? null : string.Join(' ', bad.Concat(worrying));
            if (bad.Count > 0) return (HealthTone.Crit, detail);
            if (worrying.Count > 0) return (HealthTone.Warn, detail);
            return windows is { Health: 0 } ? (HealthTone.Ok, null) : (HealthTone.Unknown, "Windows did not say how this disk is doing.");
        }

        /// <summary>How often it could not read or write.</summary>
        internal static double Errors(PhysicalDisk disk) => Believed(disk.ReadErrors) + Believed(disk.WriteErrors);
        private static double Believed(double? errors) => errors is > 0 and < AbsurdCount ? errors.Value : 0;

        private static string Times(double count) => count == 1 ? "once" : $"{count:0} times";

        private static string? StatusInWords(int status) => status switch
        {
            5 => "Windows expects this disk to fail soon.",
            6 or 7 or 53255 => "Windows gets errors from this disk.",
            12 or 13 => "Windows lost contact with this disk.",
            53252 => "Part of this disk no longer works.",
            _ => null,
        };

        private static Dictionary<int, Verdict> Verdicts()
        {
            var result = new Dictionary<int, Verdict>();
            foreach (var row in Wmi.Query(StorageScope, "SELECT DeviceId, HealthStatus, OperationalStatus FROM MSFT_PhysicalDisk"))
                using (row)
                {
                    if (!int.TryParse(row["DeviceId"] as string, out int index)) continue;
                    result[index] = new Verdict(row["HealthStatus"] is { } health ? Convert.ToInt32(health) : 5,
                        row["OperationalStatus"] is ushort[] status ? status.Select(s => (int)s).ToArray() : []);
                }
            return result;
        }

        private static (Dictionary<int, Counters>, string? WhyNot) ReadCounters()
        {
            const string adminOnly = "Windows tells these only to an administrator.";
            var result = new Dictionary<int, Counters>();
            try
            {
                foreach (var row in Wmi.Query(StorageScope, "SELECT DeviceId, Temperature, Wear, PowerOnHours, ReadErrorsUncorrected, WriteErrorsUncorrected FROM MSFT_StorageReliabilityCounter"))
                    using (row)
                    {
                        if (!int.TryParse(row["DeviceId"] as string, out int index)) continue;
                        double? Number(string name) => row[name] is { } value ? Convert.ToDouble(value) : null;
                        result[index] = new Counters(
                            Number("Temperature") is { } celsius && DiskList.Plausible(celsius) ? celsius : null,
                            Number("Wear") is >= 0 and <= 255 and var wear ? wear : null,
                            // A disk that Windows can read this from has been on for some time.
                            Number("PowerOnHours") is > 0 and var hours ? hours : null,
                            Number("ReadErrorsUncorrected"), Number("WriteErrorsUncorrected"));
                    }
            }
            catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
            {
                return (result, Environment.IsPrivilegedProcess ? "Windows did not answer." : adminOnly);
            }
            return (result, result.Count == 0 && !Environment.IsPrivilegedProcess ? adminOnly : null);
        }
    }

    /// <summary>Windows' management service. Each question costs it real work, so it is asked little and seldom.</summary>
    internal static class Wmi
    {
        public static IEnumerable<ManagementObject> Query(string scope, string query)
        {
            var options = new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(30), ReturnImmediately = true, Rewindable = false };
            using var searcher = new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(query), options);
            using var rows = searcher.Get();
            foreach (ManagementObject row in rows) yield return row;
        }
    }
}
