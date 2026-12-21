using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace OmnipotentProcessMonitor
{
    static class Program
    {
        private const int MaxCapturedStderrChars = 1_000_000;
        private const int StderrTrimChunkChars = 250_000;
        private static readonly TimeSpan StderrDrainAfterExit = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MaxFailureBackoff = TimeSpan.FromMinutes(5);
        private const int FailuresBeforeReport = 3;

        private static readonly string LogDirectory = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SavedData", "ProcessMonitorLogs");
        private static readonly string MonitorLogPath = Path.Combine(LogDirectory, "ProcessMonitor.log");

        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        public static void Main()
        {
            string processExecutablePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Omnipotent.exe");

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // Crash log the next launch reports to Discord through errorOccurred=<path>.
            string? pendingCrashLog = null;
            int consecutiveFailures = 0;

            while (true)
            {
                TimeSpan delay = CheckInterval;
                try
                {
                    var running = Process.GetProcessesByName("Omnipotent");
                    foreach (var p in running) p.Dispose();
                    if (running.Length == 0)
                    {
                        // Once Omnipotent has started, the log it was given is delivered, so it is not passed again
                        // even if writing the next crash log fails.
                        pendingCrashLog = RunUntilExit(processExecutablePath, pendingCrashLog, () => pendingCrashLog = null);
                    }
                    consecutiveFailures = 0;
                }
                catch (Exception ex)
                {
                    // Never stop supervising: a locked exe during a rebuild or a full disk is transient.
                    consecutiveFailures++;
                    WriteMonitorLog($"Error checking or starting Omnipotent (failure {consecutiveFailures} in a row): {ex}");
                    if (consecutiveFailures >= FailuresBeforeReport)
                        pendingCrashLog = AppendToCrashLog(pendingCrashLog, $"Process monitor could not check or start Omnipotent ({consecutiveFailures} failures in a row): {ex}");
                    double backoffMs = CheckInterval.TotalMilliseconds * Math.Pow(2, Math.Min(consecutiveFailures - 1, 10));
                    delay = TimeSpan.FromMilliseconds(Math.Min(backoffMs, MaxFailureBackoff.TotalMilliseconds));
                }
                Thread.Sleep(delay);
            }
        }

        /// <summary>
        /// Starts Omnipotent and blocks until it exits. Returns the path of a crash log to report on the
        /// next launch, or null when the process wrote nothing to stderr.
        /// </summary>
        private static string? RunUntilExit(string processExecutablePath, string? crashLogToReport, Action onStarted)
        {
            var processStartInfo = new ProcessStartInfo
            {
                FileName = processExecutablePath,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            if (crashLogToReport != null)
                processStartInfo.ArgumentList.Add("errorOccurred=" + crashLogToReport);

            var stderr = new StringBuilder();
            bool stderrTruncated = false;
            var stderrClosed = new ManualResetEventSlim(false);
            using var process = new Process { StartInfo = processStartInfo };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) { stderrClosed.Set(); return; }
                lock (stderr)
                {
                    stderr.AppendLine(e.Data);
                    // Keep the end: the crash trace is the last thing written. Trimmed in chunks, since
                    // each removal from the front is a copy.
                    if (stderr.Length > MaxCapturedStderrChars + StderrTrimChunkChars)
                    {
                        stderr.Remove(0, stderr.Length - MaxCapturedStderrChars);
                        stderrTruncated = true;
                    }
                }
            };

            process.Start();
            onStarted();
            process.BeginErrorReadLine();

            // Wait on the process itself, not on stderr EOF: children Omnipotent starts (game servers,
            // chromedriver, Chrome) inherit the pipe's write end and can hold it open after it dies.
            // The timed overload is used because WaitForExit() also waits for that EOF.
            while (!process.WaitForExit(60_000)) { }
            stderrClosed.Wait(StderrDrainAfterExit);

            string errorOutput;
            lock (stderr) errorOutput = (stderrTruncated ? "[earlier error output dropped]" + Environment.NewLine : "") + stderr;
            if (string.IsNullOrWhiteSpace(errorOutput))
            {
                WriteMonitorLog($"Omnipotent exited with code {process.ExitCode} and no error output.");
                return null;
            }

            Directory.CreateDirectory(LogDirectory);
            string logFilePath = Path.Combine(LogDirectory, $"OmnipotentErrorLog_{DateTime.Now:yyyy-MM-dd_HHmmss}.txt");
            File.WriteAllText(logFilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Omnipotent process error (exit code {process.ExitCode}): {errorOutput}\n");
            WriteMonitorLog($"Omnipotent exited with code {process.ExitCode}; error output saved to {logFilePath}.");
            return logFilePath;
        }

        private static string? AppendToCrashLog(string? crashLogPath, string message)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                string path = crashLogPath ?? Path.Combine(LogDirectory, $"OmnipotentErrorLog_{DateTime.Now:yyyy-MM-dd_HHmmss}.txt");
                File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\n");
                return path;
            }
            catch
            {
                return crashLogPath;
            }
        }

        private static void WriteMonitorLog(string message)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                File.AppendAllText(MonitorLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\n");
            }
            catch { }
        }
    }
}
