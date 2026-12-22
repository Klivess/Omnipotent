using Omnipotent.Logging;
using System.Diagnostics;

namespace Omnipotent.Service_Manager
{
    public class ExistentialBotUtilities
    {
        // Set by Program so a quit can stop the services before the process exits.
        internal static OmniServiceManager? ServiceManager;

        public static void RestartBot()
        {
            Process.Start("Omnipotent.exe");
            Environment.Exit(-1);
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
            StopAllServices(TimeSpan.FromSeconds(20));
            Environment.Exit(0);
        }

        // Runs every service's quit handlers (where they flush their state), bounded so a stuck service cannot block the exit.
        private static void StopAllServices(TimeSpan deadline)
        {
            var manager = ServiceManager;
            if (manager == null)
            {
                return;
            }
            try
            {
                var stops = manager.activeServices.Select(service => Task.Run(() => service.TerminateService())).ToArray();
                Task.WaitAll(stops, deadline);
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
