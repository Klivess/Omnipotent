using System.Diagnostics.Eventing.Reader;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>Whether Windows wants a restart, and the last update that went in.</summary>
    internal static class WindowsUpdates
    {
        private const string Servicing = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing";

        public static List<string> RestartReasons()
        {
            var reasons = new List<string>();
            if (Exists(@"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"))
                reasons.Add("Windows Update needs a restart to finish.");
            if (Exists(Servicing + @"\RebootPending"))
                reasons.Add("Windows itself was changed (an update or a feature) and needs a restart to finish.");
            using var session = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager");
            if (session?.GetValue("PendingFileRenameOperations") is string[] renames && ReplacesPrograms(renames))
                reasons.Add("An installer is waiting for a restart to replace files that are in use.");
            return reasons;
        }

        /// <summary>
        /// Pairs of "from" and "to". Nearly every PC has some all the time: browsers and installers leave their old files
        /// to be deleted (an empty "to") or logs to be renamed, and none of that needs anyone to restart anything.
        /// </summary>
        internal static bool ReplacesPrograms(string[] renames)
        {
            for (int i = 0; i + 1 < renames.Length; i += 2)
                if (Regex.IsMatch(renames[i + 1], @"\\(Windows|Program Files( \(x86\))?)\\.*\.(dll|exe|sys)$", RegexOptions.IgnoreCase)) return true;
            return false;
        }

        private static bool Exists(string key)
        {
            using var found = Registry.LocalMachine.OpenSubKey(key);
            return found != null;
        }

        /// <summary>From the event log, which has the title, or else from the list of installed parts, which goes back further.</summary>
        public static (long AtMs, string Title)? Last()
        {
            var logged = FromLog();
            var installed = FromServicing();
            if (logged == null || installed == null) return logged ?? installed;
            // The same update is in both, a restart apart.
            return installed.Value.AtMs - logged.Value.AtMs > TimeSpan.FromDays(2).TotalMilliseconds ? installed : logged;
        }

        private static (long AtMs, string Title)? FromLog()
        {
            const string filter = "*[System[Provider[@Name='Microsoft-Windows-WindowsUpdateClient'] and EventID=19]]";
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, filter) { ReverseDirection = true });
            for (int i = 0; i < 200; i++)
            {
                using var record = reader.ReadEvent();
                if (record == null) return null;
                if (record.TimeCreated is { } at && record.Properties.Count > 0 && record.Properties[0].Value is string title && IsWindowsUpdate(title))
                    return (new DateTimeOffset(at).ToUnixTimeMilliseconds(), title);
            }
            return null;
        }

        /// <summary>The same log also names virus lists, several a day, and apps from the Microsoft Store ("9N0DX20HK701-Microsoft.WindowsTerminal").</summary>
        internal static bool IsWindowsUpdate(string title) =>
            !title.Contains("Security Intelligence Update", StringComparison.OrdinalIgnoreCase)
            && !title.Contains("Malicious Software Removal", StringComparison.OrdinalIgnoreCase)
            && !title.Contains("antimalware platform", StringComparison.OrdinalIgnoreCase)
            && !Regex.IsMatch(title, "^[0-9A-Z]{12}-");

        private static (long AtMs, string Title)? FromServicing()
        {
            const int installedState = 112;
            using var packages = Registry.LocalMachine.OpenSubKey(Servicing + @"\Packages");
            if (packages == null) return null;
            (long AtMs, string Title)? newest = null;
            foreach (string name in packages.GetSubKeyNames())
            {
                if (!name.StartsWith("Package_for_RollupFix~", StringComparison.OrdinalIgnoreCase)) continue;
                using var package = packages.OpenSubKey(name);
                if (package?.GetValue("CurrentState") is not installedState || package.GetValue("InstallTimeHigh") is not int high || package.GetValue("InstallTimeLow") is not int low) continue;
                long at = DateTimeOffset.FromFileTime(((long)high << 32) | (uint)low).ToUnixTimeMilliseconds();
                // "Package_for_RollupFix~31bf3856ad364e35~amd64~~26100.10251.1.1"
                string build = string.Join('.', name.Split('~')[^1].Split('.').Take(2));
                if (newest == null || at > newest.Value.AtMs) newest = (at, $"Monthly update for Windows (build {build})");
            }
            return newest;
        }
    }
}
