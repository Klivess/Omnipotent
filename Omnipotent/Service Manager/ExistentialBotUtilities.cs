using Omnipotent.Logging;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Omnipotent.Service_Manager
{
    public class ExistentialBotUtilities
    {
        // Set by Program so a quit can stop the services before the process exits.
        internal static OmniServiceManager? ServiceManager;

        public static void RestartBot()
        {
            // Before the new process starts: it opens the same files and ports. Game servers are left running
            // for it to adopt, as a deploy does.
            StopServices(ServiceManager?.activeServices, TimeSpan.FromSeconds(20), stopGameServers: false);
            try { Process.Start("Omnipotent.exe"); }
            catch (Exception ex) { OmniLogging.LogErrorStatic("Main Thread", ex, "Couldn't start Omnipotent again; the process monitor will."); }
            Environment.Exit(-1);
        }

        private static readonly List<PosixSignalRegistration> closeSignals = new();

        /// <summary>
        /// Lets the services save their state when the console window is closed, on Ctrl+C and when Windows
        /// shuts down or restarts. Windows ends the process about five seconds after asking.
        /// </summary>
        internal static void StopServicesWhenConsoleCloses()
        {
            foreach (var signal in new[] { PosixSignal.SIGHUP, PosixSignal.SIGINT, PosixSignal.SIGTERM })
            {
                try
                {
                    closeSignals.Add(PosixSignalRegistration.Create(signal,
                        _ => StopServices(ServiceManager?.activeServices, TimeSpan.FromSeconds(4), stopGameServers: false, inOrder: false)));
                }
                catch (Exception ex) { OmniLogging.LogErrorStatic("Main Thread", ex, $"Couldn't listen for {signal}."); }
            }
        }

        public static string GetUpdateBotScriptPath()
        {
            string currentPath = AppDomain.CurrentDomain.BaseDirectory;
            while (true)
            {
                string updateFilePath = Path.Combine(currentPath, "SyncAndStartOmnipotent.bat");
                if (File.Exists(updateFilePath))
                {
                    return updateFilePath;
                }

                var parentDirectory = Directory.GetParent(currentPath);
                if (parentDirectory != null)
                {
                    currentPath = parentDirectory.FullName;
                    continue;
                }

                throw new FileNotFoundException("SyncAndStartOmnipotent.bat not found in any parent directories.");
            }
        }

        public static Process? LaunchUpdateBotProcess(string? scriptPath = null)
        {
            scriptPath ??= GetUpdateBotScriptPath();
            string repoRoot = Path.GetDirectoryName(scriptPath)
                ?? throw new DirectoryNotFoundException($"Could not determine working directory for update script: {scriptPath}");

            return Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{scriptPath}\"",
                WorkingDirectory = repoRoot,
                UseShellExecute = true,
                CreateNoWindow = false
            });
        }

        public static void UpdateBot()
        {
            LaunchUpdateBotProcess();
        }

        public static void QuitBot()
        {
            // The process monitor relaunches Omnipotent whenever it is not running, so a quit has to stop it first.
            foreach (var monitorProcess in Process.GetProcessesByName("OmnipotentProcessMonitor"))
            {
                try { monitorProcess.Kill(); }
                catch (Exception ex) { OmniLogging.LogErrorStatic("Main Thread", ex, "Couldn't stop the process monitor, so it will start Omnipotent again."); }
                finally { monitorProcess.Dispose(); }
            }
            StopServices(ServiceManager?.activeServices, TimeSpan.FromSeconds(20), stopGameServers: true);
            Environment.Exit(0);
        }

        // Runs every service's quit handlers (where they flush their state), bounded so a stuck service cannot block the exit.
        internal static void StopServices(IEnumerable<OmniService>? services, TimeSpan deadline, bool stopGameServers, bool inOrder = true)
        {
            if (services == null)
            {
                return;
            }
            try
            {
                // Off the caller's context, which may be a service's own. The model ledger and the request log
                // also record what the other services do while stopping, so they go last when there is time for that.
                // The wait is bounded as well, in case no thread is free to notice the deadline.
                Task.Factory.StartNew(() => GracefulShutdown.StopAllAsync(
                    services.Where(s => stopGameServers || s is not Services.KliveGames.KliveGames), deadline,
                    last: s => inOrder && s is (Services.KliveLLM.KliveLLM or Services.OmniDefence.OmniDefence)),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap().Wait(deadline + TimeSpan.FromMilliseconds(500));
            }
            catch { }
        }

        public static string SendTerminalCommand(string filename, string script)
        {
            // Set up the process start info
            ProcessStartInfo processInfo = new ProcessStartInfo
            {
                FileName = filename,
                Arguments = script,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            // Start the process
            Process process = new Process();
            process.StartInfo = processInfo;
            process.Start();

            // Read the output and errors
            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit(TimeSpan.FromSeconds(15));
            return output + error;
        }


        public static List<string> GetPathsRecursively(int depth, bool reverse = false, string rootPath = null)
        {
            if (string.IsNullOrEmpty(rootPath))
            {
                rootPath = AppDomain.CurrentDomain.BaseDirectory;
            }

            List<string> paths = new List<string>();

            if (depth < 0 || !Directory.Exists(rootPath))
                return paths;

            try
            {
                // Get directories and files in the current rootPath  
                var directories = Directory.GetDirectories(rootPath);
                var files = Directory.GetFiles(rootPath);

                if (reverse)
                {
                    directories = directories.Reverse().ToArray();
                    files = files.Reverse().ToArray();
                }

                // Add files and directories to the paths list  
                paths.AddRange(files);
                paths.AddRange(directories);

                // Recursively traverse parent directories  
                if (depth > 0)
                {
                    string parentPath = Directory.GetParent(rootPath)?.FullName;
                    if (!string.IsNullOrEmpty(parentPath))
                    {
                        paths.AddRange(GetPathsRecursively(depth - 1, reverse, parentPath));
                    }
                }

                // Recursively traverse child directories  
                foreach (var dir in directories)
                {
                    paths.AddRange(GetPathsRecursively(depth - 1, reverse, dir));
                }
            }
            catch (Exception)
            {
                // Handle exceptions silently  
            }

            return paths;
        }

        public static string SearchFullPathOfNearbyFile(string filename, int depth = 4, string rootPath = null)
        {
            if (string.IsNullOrEmpty(rootPath))
            {
                rootPath = AppDomain.CurrentDomain.BaseDirectory;
            }

            var paths = GetPathsRecursively(depth, false, rootPath);
            //paths.Concat(GetPathsRecursively(depth, true, rootPath));
            foreach (var path in paths)
            {
                if (Path.GetFileName(path).Equals(filename, StringComparison.OrdinalIgnoreCase))
                {
                    return path;
                }
            }
            return null;
        }
    }
}
