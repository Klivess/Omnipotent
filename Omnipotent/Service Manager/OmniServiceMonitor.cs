using ByteSizeLib;
using System.Runtime.InteropServices;
using System.Net.Http;
using System.Net;
using Newtonsoft.Json;
using Omnipotent.Profiles;
using Omnipotent.Services.KliveAPI;
using Omnipotent.Data_Handling;
using System.Diagnostics;
using System.Text;
using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Service_Manager
{
    public class OmniServiceMonitor : OmniService
    {
        public OmniServiceMonitor()
        {
            name = "Omnipotent Service Monitoring";
            threadAnteriority = ThreadAnteriority.Standard;
        }
        public int CPUUsagePercentage { get; private set; }
        List<OmniMonitoredThread> monitoredThreads = new();
        public ByteSize MemoryUsage { get; private set; }
        public ByteSize TotalSystemRAM { get; private set; }

        private UptimeStatistics uptimeStatistics = new UptimeStatistics();
        private string UptimeLogsFilePath;

        public class UptimePeriod
        {
            public DateTime StartTime { get; set; }
            public DateTime LastKnownUpTime { get; set; }
            /// <summary>
            /// The commit the process ran (short hash). A start on a different commit from the one before
            /// was a deploy; the same commit means a crash or a manual restart. Absent on periods recorded
            /// before this was kept.
            /// </summary>
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public string? Commit { get; set; }
            [JsonIgnore]
            public TimeSpan Duration => LastKnownUpTime - StartTime;
        }

        public class UptimeStatistics
        {
            public List<UptimePeriod> Periods { get; set; } = new List<UptimePeriod>();
            [JsonIgnore]
            public TimeSpan TotalUptime => TimeSpan.FromSeconds(Periods.Sum(x => x.Duration.TotalSeconds));
            [JsonIgnore]
            public double AverageUptimeHours => Periods.Count > 0 ? TotalUptime.TotalHours / Periods.Count : 0;
            [JsonIgnore]
            public TimeSpan CurrentUptime => Periods.Count > 0 ? Periods.Last().Duration : TimeSpan.Zero;
        }

        internal sealed class CommandRecord
        {
            public string CommandId { get; set; } = Guid.NewGuid().ToString().Substring(0, 8);
            public string SessionId { get; set; } = string.Empty;
            public string Command { get; set; } = string.Empty;
            public DateTime ExecutedAtUtc { get; set; }
            public DateTime? CompletedAtUtc { get; set; }
            public string Output { get; set; } = string.Empty;
            public string Error { get; set; } = string.Empty;
            public int? ExitCode { get; set; }
            public string Status { get; set; } = "pending"; // pending, running, completed, error
            public string ExecutedByUser { get; set; } = string.Empty;
            public string WorkingDirectory { get; set; } = string.Empty;
        }

        internal sealed class TerminalSession : IDisposable
        {
            public string SessionId { get; init; } = Guid.NewGuid().ToString("N");
            public string ExecutedByUser { get; init; } = string.Empty;
            public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
            public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
            public string CurrentPath { get; set; } = string.Empty;
            public Runspace Runspace { get; init; } = null!;
            // Not disposed with the session: a command still running when the session is closed or
            // reaped releases it in its finally.
            public SemaphoreSlim ExecutionLock { get; } = new(1, 1);
            public List<CommandRecord> History { get; } = new();
            public volatile PowerShell? RunningCommand;
            public volatile bool Closed;

            // In the background: Stop and Runspace.Dispose wait for the pipeline, and one blocked in a
            // .NET call never ends.
            public void Dispose()
            {
                Closed = true;
                var running = RunningCommand;
                _ = Task.Run(() =>
                {
                    try { running?.Stop(); } catch { }
                    try { Runspace.Dispose(); } catch { }
                });
            }
        }

        private sealed class TerminalSessionRequest
        {
            public string? SessionId { get; set; }
            public string? Command { get; set; }
        }

        private UptimePeriod currentUptimePeriod;

        private readonly List<CommandRecord> commandHistory = new();
        private readonly ConcurrentDictionary<string, TerminalSession> terminalSessions = new();
        private readonly object historyLock = new();
        private const int MaxHistorySize = 1000;
        private const int MaxSessionHistorySize = 250;
        private const int CommandTimeout = 60000; // 60 seconds
        private static readonly TimeSpan CommandOutputDrain = TimeSpan.FromSeconds(3);
        internal TimeSpan TerminalSessionCommandTimeout = TimeSpan.FromMinutes(10);
        internal TimeSpan TerminalSessionStopTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan TerminalSessionIdleTimeout = TimeSpan.FromHours(12);
        private const int MaxTerminalSessionsPerUser = 8;

        public struct OmniMonitoredThread
        {
            public string name;
            public int ManagedThreadID;
            public int cpuUsage;
            public int totalFileOperations;
            public ByteSize memoryUsageInBytes;
        }
        private OmniMonitoredThread ConvertOmniServiceToOmniMonitoredThread(OmniService service)
        {
            OmniMonitoredThread omniMonitoredThread = new OmniMonitoredThread();
            omniMonitoredThread.name = service.GetName();
            omniMonitoredThread.ManagedThreadID = service.GetThread().ManagedThreadId;
            omniMonitoredThread.cpuUsage = -1;
            omniMonitoredThread.totalFileOperations = 0;
            omniMonitoredThread.memoryUsageInBytes = ByteSize.FromBytes(0);
            return omniMonitoredThread;
        }
        public void SetServiceToMonitor(OmniService omniMonitored)
        {
            try
            {
                var monitored = ConvertOmniServiceToOmniMonitoredThread(omniMonitored);
                monitoredThreads.Add(monitored);
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, "Error setting service to monitor.");
                TerminateService();
            }
        }
        public List<OmniMonitoredThread> GetCurrentServicesBeingMonitored { get { return monitoredThreads; } }
        protected override async void ServiceMain()
        {
            try
            {
                UptimeLogsFilePath = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.ProcessMonitorLogsUptimes), "OmniServiceMonitor_UptimeLogs.json");


                Thread ramAndCpuCounters = new(UpdateCPUandRAMCounters);
                ramAndCpuCounters.Start();
                await SetupUptimeTrackingAsync();
                _ = ReapIdleTerminalSessionsLoopAsync();
                await ServiceLog("OmniServiceMonitor uptime and terminal routes registered.");
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error in ServiceMain.");
            }
        }

        private async Task SetupUptimeTrackingAsync()
        {
            await InitializeUptimeDataAsync();
            _ = StartUptimeSaveLoopAsync();
            await SetupUptimeApiRoutesAsync();
        }

        private async Task InitializeUptimeDataAsync()
        {
            try
            {
                uptimeStatistics = await GetDataHandler().ReadAndDeserialiseDataFromFile<UptimeStatistics>(UptimeLogsFilePath);
            }
            catch
            {
                uptimeStatistics = new UptimeStatistics();
            }

            if (uptimeStatistics == null) uptimeStatistics = new UptimeStatistics();
            if (uptimeStatistics.Periods == null) uptimeStatistics.Periods = new List<UptimePeriod>();

            currentUptimePeriod = new UptimePeriod
            {
                StartTime = DateTime.UtcNow,
                LastKnownUpTime = DateTime.UtcNow,
                Commit = string.IsNullOrEmpty(BuildIdentity.Current.CommitShort) ? null : BuildIdentity.Current.CommitShort
            };
            uptimeStatistics.Periods.Add(currentUptimePeriod);
        }

        private async Task StartUptimeSaveLoopAsync()
        {
            while (true)
            {
                await Task.Delay(60000); // Wait 1 minute
                if (currentUptimePeriod != null)
                {
                    currentUptimePeriod.LastKnownUpTime = DateTime.UtcNow;
                    try
                    {
                        await GetDataHandler().SerialiseObjectToFile(UptimeLogsFilePath, uptimeStatistics);
                    }
                    catch (Exception ex)
                    {
                        await ServiceLogError(ex, "Failed to save uptime logs.", false);
                    }
                }
            }
        }

        private async Task SetupUptimeApiRoutesAsync()
        {
            await CreateAPIRoute("/System/UptimeStatistics", HandleUptimeStatisticsRequest, HttpMethod.Get, SystemPerms.UptimeView);
            await SetupTerminalApiRoutesAsync();
        }

        // ?days=N returns only the periods overlapping the last N days; ?periods=0 leaves the list out
        // for callers that only show the totals. Both exist because the full history grows with every
        // restart and this route is polled.
        private async Task HandleUptimeStatisticsRequest(UserRequest req)
        {
            Omnipotent.Services.KliveAPI.Caching.CacheDeps.MarkUncacheable("uptime");
            int? days = int.TryParse(req.userParameters["days"], out int parsedDays) && parsedDays > 0 ? Math.Min(parsedDays, 3650) : null;
            bool includePeriods = req.userParameters["periods"] != "0";
            var report = BuildUptimeReport(uptimeStatistics.Periods, DateTime.UtcNow, days, includePeriods);
            await req.ReturnResponse(JsonConvert.SerializeObject(report), code: HttpStatusCode.OK);
        }

        public sealed class UptimeReport
        {
            public double TotalUptimeSeconds;
            public double AverageUptimeHours;
            public double CurrentUptimeSeconds;
            public double TotalOutageSeconds;
            public int TotalPeriods;
            public DateTime AsOfUtc;
            /// <summary>The window Periods was limited to, or null for the whole history.</summary>
            public int? WindowDays;
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public List<UptimePeriod>? Periods;
        }

        /// <summary>
        /// Totals over the whole recorded history, plus the periods asked for. The last period belongs to
        /// the process answering, so it runs to <paramref name="nowUtc"/>: its stored end is only refreshed
        /// once a minute, which would otherwise read as up to a minute of outage that never happened.
        /// </summary>
        public static UptimeReport BuildUptimeReport(IReadOnlyList<UptimePeriod> recorded, DateTime nowUtc, int? days, bool includePeriods)
        {
            var periods = new List<UptimePeriod>(recorded.Count);
            for (int i = 0; i < recorded.Count; i++)
            {
                UptimePeriod period = recorded[i];
                bool current = i == recorded.Count - 1;
                periods.Add(new UptimePeriod
                {
                    StartTime = period.StartTime,
                    LastKnownUpTime = current && nowUtc > period.StartTime ? nowUtc : period.LastKnownUpTime,
                    Commit = period.Commit,
                });
            }

            double totalUptime = periods.Sum(period => Math.Max(0, period.Duration.TotalSeconds));
            double totalOutage = 0;
            if (periods.Count > 0)
            {
                // Everything since the first recorded start that was not uptime.
                totalOutage = Math.Max(0, (nowUtc - periods[0].StartTime).TotalSeconds - totalUptime);
            }

            var report = new UptimeReport
            {
                TotalUptimeSeconds = totalUptime,
                AverageUptimeHours = periods.Count > 0 ? totalUptime / 3600 / periods.Count : 0,
                CurrentUptimeSeconds = periods.Count > 0 ? Math.Max(0, periods[^1].Duration.TotalSeconds) : 0,
                TotalOutageSeconds = totalOutage,
                TotalPeriods = periods.Count,
                AsOfUtc = nowUtc,
                WindowDays = days,
            };

            if (includePeriods)
            {
                if (days is int windowDays)
                {
                    DateTime windowStart = nowUtc.AddDays(-windowDays);
                    report.Periods = periods.Where(period => period.LastKnownUpTime >= windowStart).ToList();
                }
                else
                {
                    report.Periods = periods;
                }
            }
            return report;
        }

        private async void UpdateCPUandRAMCounters()
        {
            // Cache total RAM once – it never changes at runtime
            long totalRamMiB = PerformanceInfo.GetTotalMemoryInMiB();
            if (totalRamMiB > 0)
            {
                TotalSystemRAM = ByteSize.FromMegaBytes(totalRamMiB);
            }

            // Take an initial CPU snapshot so the first delta is valid
            GetSystemTimes(out var prevIdle, out var prevKernel, out var prevUser);
            await Task.Delay(1000);

            while (true)
            {
                try
                {
                    // CPU usage via GetSystemTimes delta
                    if (GetSystemTimes(out var idleTime, out var kernelTime, out var userTime))
                    {
                        long idleDelta = FileTimeToLong(idleTime) - FileTimeToLong(prevIdle);
                        long kernelDelta = FileTimeToLong(kernelTime) - FileTimeToLong(prevKernel);
                        long userDelta = FileTimeToLong(userTime) - FileTimeToLong(prevUser);
                        long totalDelta = kernelDelta + userDelta; // kernel includes idle
                        CPUUsagePercentage = totalDelta > 0
                            ? (int)(((totalDelta - idleDelta) * 100) / totalDelta)
                            : 0;
                        prevIdle = idleTime;
                        prevKernel = kernelTime;
                        prevUser = userTime;
                    }

                    // RAM usage via P/Invoke (fast, no WMI)
                    long availableMiB = PerformanceInfo.GetPhysicalAvailableMemoryInMiB();
                    if (availableMiB >= 0 && totalRamMiB > 0)
                    {
                        long usedMiB = totalRamMiB - availableMiB;
                        MemoryUsage = ByteSize.FromMegaBytes(usedMiB);
                    }
                }
                catch (Exception ex)
                {
                    ServiceLogError(ex, "Error reading CPU/RAM counters, retrying...");
                }

                await Task.Delay(2000);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetSystemTimes(
            out System.Runtime.InteropServices.ComTypes.FILETIME lpIdleTime,
            out System.Runtime.InteropServices.ComTypes.FILETIME lpKernelTime,
            out System.Runtime.InteropServices.ComTypes.FILETIME lpUserTime);

        private static long FileTimeToLong(System.Runtime.InteropServices.ComTypes.FILETIME ft)
        {
            return ((long)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;
        }

        public static class PerformanceInfo
        {
            [DllImport("psapi.dll", SetLastError = true)]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GetPerformanceInfo([Out] out PerformanceInformation PerformanceInformation, [In] int Size);

            [StructLayout(LayoutKind.Sequential)]
            public struct PerformanceInformation
            {
                public int Size;
                public IntPtr CommitTotal;
                public IntPtr CommitLimit;
                public IntPtr CommitPeak;
                public IntPtr PhysicalTotal;
                public IntPtr PhysicalAvailable;
                public IntPtr SystemCache;
                public IntPtr KernelTotal;
                public IntPtr KernelPaged;
                public IntPtr KernelNonPaged;
                public IntPtr PageSize;
                public int HandlesCount;
                public int ProcessCount;
                public int ThreadCount;
            }

            public static long GetPhysicalAvailableMemoryInMiB()
            {
                PerformanceInformation pi = new PerformanceInformation();
                if (GetPerformanceInfo(out pi, Marshal.SizeOf(pi)))
                {
                    return pi.PhysicalAvailable.ToInt64() * pi.PageSize.ToInt64() / 1048576;
                }
                return -1;
            }

            public static long GetTotalMemoryInMiB()
            {
                PerformanceInformation pi = new PerformanceInformation();
                if (GetPerformanceInfo(out pi, Marshal.SizeOf(pi)))
                {
                    return pi.PhysicalTotal.ToInt64() * pi.PageSize.ToInt64() / 1048576;
                }
                return -1;
            }
        }

        private async Task SetupTerminalApiRoutesAsync()
        {
            await CreateAPIRoute("/admin/terminal/session/open", HandleTerminalSessionOpen, HttpMethod.Post, SystemPerms.TerminalUse);
            await CreateAPIRoute("/admin/terminal/session/execute", HandleTerminalSessionExecute, HttpMethod.Post, SystemPerms.TerminalUse);
            await CreateAPIRoute("/admin/terminal/session/reset", HandleTerminalSessionReset, HttpMethod.Post, SystemPerms.TerminalUse);
            await CreateAPIRoute("/admin/terminal/session/close", HandleTerminalSessionClose, HttpMethod.Post, SystemPerms.TerminalUse);
            await CreateAPIRoute("/admin/terminal/execute", HandleTerminalExecute, HttpMethod.Post, SystemPerms.TerminalUse);
            await CreateAPIRoute("/admin/terminal/status", HandleTerminalStatus, HttpMethod.Get, SystemPerms.TerminalUse);
            await CreateAPIRoute("/admin/terminal/history", HandleTerminalHistory, HttpMethod.Get, SystemPerms.TerminalUse);
            await CreateAPIRoute("/admin/terminal/clear", HandleTerminalClear, HttpMethod.Post, SystemPerms.TerminalUse);
        }

        private static TerminalSessionRequest ParseTerminalSessionRequest(string requestBody)
        {
            if (string.IsNullOrWhiteSpace(requestBody))
            {
                return new TerminalSessionRequest();
            }

            try
            {
                return JsonConvert.DeserializeObject<TerminalSessionRequest>(requestBody) ?? new TerminalSessionRequest();
            }
            catch
            {
                return new TerminalSessionRequest();
            }
        }

        private static string GetDefaultTerminalDirectory()
        {
            return Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".."));
        }

        internal async Task<TerminalSession> CreateTerminalSessionAsync(string userName)
        {
            var runspace = RunspaceFactory.CreateRunspace(InitialSessionState.CreateDefault());
            runspace.Open();

            var session = new TerminalSession
            {
                SessionId = Guid.NewGuid().ToString("N"),
                ExecutedByUser = userName,
                Runspace = runspace,
                CurrentPath = GetDefaultTerminalDirectory(),
                CreatedAtUtc = DateTime.UtcNow,
                LastActivityUtc = DateTime.UtcNow,
            };

            await SetRunspaceLocationAsync(session, session.CurrentPath);
            terminalSessions[session.SessionId] = session;

            // Each runspace holds tens of MB; a new browser or cleared storage opens a fresh one, so
            // keep only the user's most recently used sessions.
            var surplus = terminalSessions.Values
                .Where(s => s.SessionId != session.SessionId && string.Equals(s.ExecutedByUser, userName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(s => s.LastActivityUtc)
                .Skip(MaxTerminalSessionsPerUser - 1)
                .ToList();
            foreach (var old in surplus) TryReapTerminalSession(old);
            return session;
        }

        /// <summary>Removes and disposes a session unless a command is running in it.</summary>
        private bool TryReapTerminalSession(TerminalSession session)
        {
            if (!session.ExecutionLock.Wait(0)) return false;
            try
            {
                if (!terminalSessions.TryRemove(new KeyValuePair<string, TerminalSession>(session.SessionId, session))) return false;
                session.Dispose();
                return true;
            }
            finally
            {
                session.ExecutionLock.Release();
            }
        }

        private async Task ReapIdleTerminalSessionsLoopAsync()
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMinutes(5));
                try
                {
                    var cutoff = DateTime.UtcNow - TerminalSessionIdleTimeout;
                    int reaped = 0;
                    foreach (var session in terminalSessions.Values.Where(s => s.LastActivityUtc < cutoff).ToList())
                    {
                        if (TryReapTerminalSession(session)) reaped++;
                    }
                    if (reaped > 0) await ServiceLog($"Closed {reaped} terminal session(s) idle for over {TerminalSessionIdleTimeout.TotalHours:0} hours.");
                }
                catch (Exception ex)
                {
                    await ServiceLogError(ex, "Error closing idle terminal sessions");
                }
            }
        }

        private async Task SetRunspaceLocationAsync(TerminalSession session, string path)
        {
            using var ps = PowerShell.Create();
            ps.Runspace = session.Runspace;
            ps.AddCommand("Set-Location").AddParameter("LiteralPath", path);
            await Task.Run(() => ps.Invoke());
            session.CurrentPath = await GetRunspaceLocationAsync(session);
        }

        private async Task<string> GetRunspaceLocationAsync(TerminalSession session)
        {
            using var ps = PowerShell.Create();
            ps.Runspace = session.Runspace;
            ps.AddScript("(Get-Location).Path");
            var result = await Task.Run(() => ps.Invoke());
            return result.FirstOrDefault()?.ToString()?.Trim() ?? session.CurrentPath ?? GetDefaultTerminalDirectory();
        }

        private static void AppendPrefixedStream<TRecord>(StringBuilder builder, string prefix, IEnumerable<TRecord> records)
        {
            foreach (var record in records)
            {
                string text = record?.ToString()?.TrimEnd() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                if (builder.Length > 0 && builder[^1] != '\n')
                {
                    builder.AppendLine();
                }

                builder.AppendLine($"[{prefix}] {text}");
            }
        }

        private static string BuildTerminalOutput(
            ICollection<PSObject> results,
            PSDataCollection<WarningRecord> warnings,
            PSDataCollection<VerboseRecord> verbose,
            PSDataCollection<DebugRecord> debug,
            PSDataCollection<InformationRecord> information)
        {
            var builder = new StringBuilder();

            foreach (var result in results)
            {
                string text = result?.ToString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                builder.Append(text);
                if (!text.EndsWith(Environment.NewLine, StringComparison.Ordinal))
                {
                    builder.AppendLine();
                }
            }

            AppendPrefixedStream(builder, "warning", warnings);
            AppendPrefixedStream(builder, "verbose", verbose);
            AppendPrefixedStream(builder, "debug", debug);

            foreach (var info in information)
            {
                string text = info?.MessageData?.ToString()?.TrimEnd()
                    ?? info?.ToString()?.TrimEnd()
                    ?? string.Empty;

                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                if (builder.Length > 0 && builder[^1] != '\n')
                {
                    builder.AppendLine();
                }

                builder.AppendLine(text);
            }

            return builder.ToString().TrimEnd();
        }

        private static string BuildTerminalError(PSDataCollection<ErrorRecord> errors)
        {
            return string.Join(Environment.NewLine, errors
                .Select(error => error?.ToString()?.TrimEnd())
                .Where(text => string.IsNullOrWhiteSpace(text) == false));
        }

        private void AddCommandToGlobalHistory(CommandRecord record)
        {
            lock (historyLock)
            {
                commandHistory.Add(record);
                if (commandHistory.Count > MaxHistorySize)
                {
                    commandHistory.RemoveAt(0);
                }
            }
        }

        private static void AddCommandToSessionHistory(TerminalSession session, CommandRecord record)
        {
            lock (session.History)
            {
                session.History.Add(record);
                if (session.History.Count > MaxSessionHistorySize)
                {
                    session.History.RemoveAt(0);
                }
            }
        }

        internal async Task<CommandRecord> ExecuteTerminalSessionCommandAsync(TerminalSession session, string userName, string command)
        {
            var record = new CommandRecord
            {
                SessionId = session.SessionId,
                Command = command,
                ExecutedAtUtc = DateTime.UtcNow,
                Status = "running",
                ExecutedByUser = userName,
                WorkingDirectory = session.CurrentPath
            };

            await session.ExecutionLock.WaitAsync();
            PowerShell? ps = null;
            try
            {
                if (session.Closed) throw new InvalidOperationException("The terminal session was closed.");
                session.LastActivityUtc = DateTime.UtcNow;

                ps = PowerShell.Create();
                ps.Runspace = session.Runspace;
                ps.AddScript(command);
                ps.AddCommand("Out-String").AddParameter("Width", 4096);

                session.RunningCommand = ps;
                var invoke = Task.Run(() => ps.Invoke());
                bool timedOut = await Task.WhenAny(invoke, Task.Delay(TerminalSessionCommandTimeout)) != invoke;
                if (timedOut)
                {
                    // Stop the pipeline so the session (and its lock) is usable again. Stop() itself waits
                    // for the pipeline, so it runs aside.
                    var stopping = ps;
                    _ = Task.Run(() => { try { stopping.Stop(); } catch { } });
                    bool stopped = await Task.WhenAny(invoke, Task.Delay(TerminalSessionStopTimeout)) == invoke;
                    _ = invoke.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    record.Error = $"Command stopped after {TerminalSessionCommandTimeout.TotalMinutes:0} minutes.";
                    record.ExitCode = -1;
                    record.Status = "error";
                    record.CompletedAtUtc = DateTime.UtcNow;
                    if (!stopped)
                    {
                        // Blocked in a call that ignores Stop: its runspace stays busy, so give the session up
                        // and clean up if the call ever returns.
                        record.Error = $"Command timed out after {TerminalSessionCommandTimeout.TotalMinutes:0} minutes and did not respond to being stopped, so this terminal session was closed. Open a new one to continue.";
                        ps = null;
                        session.Closed = true;
                        terminalSessions.TryRemove(new KeyValuePair<string, TerminalSession>(session.SessionId, session));
                        _ = invoke.ContinueWith(_ => { try { stopping.Dispose(); } catch { } session.Dispose(); }, TaskScheduler.Default);
                        _ = ServiceLog($"Terminal session {session.SessionId} of {userName} closed: command {record.CommandId} did not respond to being stopped.");
                    }
                }
                else
                {
                    var results = await invoke;
                    record.Output = BuildTerminalOutput(results, ps.Streams.Warning, ps.Streams.Verbose, ps.Streams.Debug, ps.Streams.Information);
                    record.Error = BuildTerminalError(ps.Streams.Error);
                    record.ExitCode = ps.HadErrors ? 1 : 0;
                    record.Status = ps.HadErrors ? "error" : "completed";
                    record.CompletedAtUtc = DateTime.UtcNow;
                }

                if (!session.Closed) session.CurrentPath = await GetRunspaceLocationAsync(session);
                record.WorkingDirectory = session.CurrentPath;
                session.LastActivityUtc = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                record.Error = $"Execution error: {ex.Message}";
                record.ExitCode = -1;
                record.Status = "error";
                record.CompletedAtUtc = DateTime.UtcNow;
                // Not the exception: a parse error's message quotes the command, and logs are readable with logs.read alone.
                _ = ServiceLogError($"Terminal session command {record.CommandId} by {userName} failed ({command.Length} characters): {ex.GetType().Name}");
            }
            finally
            {
                try { ps?.Dispose(); } catch { }
                session.RunningCommand = null;
                session.ExecutionLock.Release();
            }

            AddCommandToSessionHistory(session, record);
            AddCommandToGlobalHistory(record);
            return record;
        }

        private object BuildTerminalSessionResponse(TerminalSession session)
        {
            List<object> history;
            lock (session.History)
            {
                history = session.History
                    .OrderBy(record => record.ExecutedAtUtc)
                    .Select(record => new
                    {
                        commandId = record.CommandId,
                        sessionId = record.SessionId,
                        command = record.Command,
                        output = record.Output,
                        error = record.Error,
                        exitCode = record.ExitCode,
                        status = record.Status,
                        executedAt = record.ExecutedAtUtc,
                        completedAt = record.CompletedAtUtc,
                        workingDirectory = record.WorkingDirectory
                    })
                    .Cast<object>()
                    .ToList();
            }

            return new
            {
                sessionId = session.SessionId,
                createdAt = session.CreatedAtUtc,
                lastActivityAt = session.LastActivityUtc,
                currentPath = session.CurrentPath,
                history,
                welcomeMessage = $"Connected to Omnipotent PowerShell. Session state is preserved in {session.CurrentPath}."
            };
        }

        private bool TryGetTerminalSessionForUser(string? sessionId, string userName, out TerminalSession? session)
        {
            session = null;
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return false;
            }

            if (!terminalSessions.TryGetValue(sessionId, out var existingSession))
            {
                return false;
            }

            if (!string.Equals(existingSession.ExecutedByUser, userName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            session = existingSession;
            return true;
        }

        private async Task HandleTerminalSessionOpen(UserRequest req)
        {
            try
            {
                string userName = req.user?.Name ?? "Unknown";
                var payload = ParseTerminalSessionRequest(req.userMessageContent);
                bool createdNewSession = false;

                if (!TryGetTerminalSessionForUser(payload.SessionId, userName, out var session) || session == null)
                {
                    session = await CreateTerminalSessionAsync(userName);
                    createdNewSession = true;
                    await ServiceLog($"Terminal session created for {userName}: {session.SessionId}");
                }
                else
                {
                    session.LastActivityUtc = DateTime.UtcNow;
                }

                await req.ReturnResponse(JsonConvert.SerializeObject(new
                {
                    success = true,
                    isNewSession = createdNewSession,
                    session = BuildTerminalSessionResponse(session)
                }));
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error opening terminal session");
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new { success = false, error = "Failed to open terminal session", details = ex.Message }),
                    code: HttpStatusCode.InternalServerError);
            }
        }

        private async Task HandleTerminalSessionExecute(UserRequest req)
        {
            try
            {
                string userName = req.user?.Name ?? "Unknown";
                var payload = ParseTerminalSessionRequest(req.userMessageContent);
                if (string.IsNullOrWhiteSpace(payload.Command))
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { success = false, error = "Command cannot be empty." }),
                        code: HttpStatusCode.BadRequest);
                    return;
                }

                if (!TryGetTerminalSessionForUser(payload.SessionId, userName, out var session) || session == null)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { success = false, error = "Terminal session not found." }),
                        code: HttpStatusCode.NotFound);
                    return;
                }

                var record = await ExecuteTerminalSessionCommandAsync(session, userName, payload.Command.Trim());
                await req.ReturnResponse(JsonConvert.SerializeObject(new
                {
                    success = true,
                    sessionId = session.SessionId,
                    commandId = record.CommandId,
                    command = record.Command,
                    output = record.Output,
                    error = record.Error,
                    exitCode = record.ExitCode,
                    status = record.Status,
                    executedAt = record.ExecutedAtUtc,
                    completedAt = record.CompletedAtUtc,
                    currentPath = session.CurrentPath,
                }));
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error executing terminal session command");
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new { success = false, error = "Failed to execute terminal command", details = ex.Message }),
                    code: HttpStatusCode.InternalServerError);
            }
        }

        private async Task HandleTerminalSessionReset(UserRequest req)
        {
            try
            {
                string userName = req.user?.Name ?? "Unknown";
                var payload = ParseTerminalSessionRequest(req.userMessageContent);

                if (TryGetTerminalSessionForUser(payload.SessionId, userName, out var existingSession) && existingSession != null)
                {
                    terminalSessions.TryRemove(existingSession.SessionId, out _);
                    existingSession.Dispose();
                }

                var newSession = await CreateTerminalSessionAsync(userName);
                await req.ReturnResponse(JsonConvert.SerializeObject(new
                {
                    success = true,
                    session = BuildTerminalSessionResponse(newSession)
                }));
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error resetting terminal session");
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new { success = false, error = "Failed to reset terminal session", details = ex.Message }),
                    code: HttpStatusCode.InternalServerError);
            }
        }

        private async Task HandleTerminalSessionClose(UserRequest req)
        {
            try
            {
                string userName = req.user?.Name ?? "Unknown";
                var payload = ParseTerminalSessionRequest(req.userMessageContent);

                if (TryGetTerminalSessionForUser(payload.SessionId, userName, out var session) && session != null)
                {
                    terminalSessions.TryRemove(session.SessionId, out _);
                    session.Dispose();
                }

                await req.ReturnResponse(JsonConvert.SerializeObject(new { success = true }));
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error closing terminal session");
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new { success = false, error = "Failed to close terminal session", details = ex.Message }),
                    code: HttpStatusCode.InternalServerError);
            }
        }

        private async Task HandleTerminalExecute(UserRequest req)
        {
            try
            {
                // Extract command from request body
                var command = req.userMessageContent?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(command))
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { error = "Command cannot be empty" }),
                        "application/json",
                        code: HttpStatusCode.BadRequest);
                    return;
                }

                // Create command record
                var record = new CommandRecord
                {
                    Command = command,
                    ExecutedAtUtc = DateTime.UtcNow,
                    Status = "running",
                    ExecutedByUser = req.user?.Name ?? "Unknown"
                };

                lock (historyLock)
                {
                    commandHistory.Add(record);
                    if (commandHistory.Count > MaxHistorySize)
                    {
                        commandHistory.RemoveAt(0); // Remove oldest
                    }
                }

                // Execute command asynchronously (Task.Run: ExecuteCommandAsync blocks until the command ends)
                _ = Task.Run(() => ExecuteCommandAsync(record));

                // Return immediate response with command ID
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new
                    {
                        commandId = record.CommandId,
                        status = "queued",
                        message = "Command queued for execution"
                    }),
                    "application/json",
                    code: HttpStatusCode.Accepted);

                // Never the command text: it can carry credentials, and logs are readable with logs.read alone.
                await ServiceLog($"Terminal command {record.CommandId} queued by {req.user?.Name} ({command.Length} characters).");
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error in terminal execute endpoint");
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new { error = "Failed to execute command", details = ex.Message }),
                    "application/json",
                    code: HttpStatusCode.InternalServerError);
            }
        }

        private async Task HandleTerminalStatus(UserRequest req)
        {
            try
            {
                var commandId = req.userParameters["commandId"];
                if (string.IsNullOrWhiteSpace(commandId))
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { error = "Command ID required" }),
                        "application/json",
                        code: HttpStatusCode.BadRequest);
                    return;
                }

                CommandRecord? record = null;
                lock (historyLock)
                {
                    record = commandHistory.FirstOrDefault(c => c.CommandId == commandId);
                }

                if (record == null)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { error = "Command not found" }),
                        "application/json",
                        code: HttpStatusCode.NotFound);
                    return;
                }

                var response = new
                {
                    commandId = record.CommandId,
                    command = record.Command,
                    status = record.Status,
                    output = record.Output,
                    error = record.Error,
                    exitCode = record.ExitCode,
                    executedAt = record.ExecutedAtUtc,
                    completedAt = record.CompletedAtUtc,
                    isComplete = record.Status == "completed" || record.Status == "error"
                };

                await req.ReturnResponse(JsonConvert.SerializeObject(response), "application/json");
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error in terminal status endpoint");
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new { error = "Failed to retrieve status", details = ex.Message }),
                    "application/json",
                    code: HttpStatusCode.InternalServerError);
            }
        }

        private async Task HandleTerminalHistory(UserRequest req)
        {
            try
            {
                var limit = int.TryParse(req.userParameters["limit"], out var l) ? Math.Min(l, 100) : 50;
                string sessionId = req.userParameters["sessionId"] ?? string.Empty;
                string userName = req.user?.Name ?? "Unknown";

                if (!string.IsNullOrWhiteSpace(sessionId)
                    && TryGetTerminalSessionForUser(sessionId, userName, out var session)
                    && session != null)
                {
                    List<object> sessionHistory;
                    lock (session.History)
                    {
                        sessionHistory = session.History
                            .OrderByDescending(c => c.ExecutedAtUtc)
                            .Take(limit)
                            .Select(c => new
                            {
                                commandId = c.CommandId,
                                sessionId = c.SessionId,
                                command = c.Command,
                                status = c.Status,
                                executedAt = c.ExecutedAtUtc,
                                completedAt = c.CompletedAtUtc,
                                executedBy = c.ExecutedByUser,
                                workingDirectory = c.WorkingDirectory,
                                outputPreview = c.Output.Length > 200 ? c.Output.Substring(0, 200) + "..." : c.Output
                            })
                            .Cast<object>()
                            .ToList();
                    }

                    await req.ReturnResponse(JsonConvert.SerializeObject(sessionHistory), "application/json");
                    return;
                }

                List<object> history = new();
                lock (historyLock)
                {
                    history = commandHistory
                        .OrderByDescending(c => c.ExecutedAtUtc)
                        .Take(limit)
                        .Select(c => new
                        {
                            commandId = c.CommandId,
                            sessionId = c.SessionId,
                            command = c.Command,
                            status = c.Status,
                            executedAt = c.ExecutedAtUtc,
                            completedAt = c.CompletedAtUtc,
                            executedBy = c.ExecutedByUser,
                            workingDirectory = c.WorkingDirectory,
                            outputPreview = c.Output.Length > 200 ? c.Output.Substring(0, 200) + "..." : c.Output
                        })
                        .Cast<object>()
                        .ToList();
                }

                await req.ReturnResponse(JsonConvert.SerializeObject(history), "application/json");
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error in terminal history endpoint");
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new { error = "Failed to retrieve history", details = ex.Message }),
                    "application/json",
                    code: HttpStatusCode.InternalServerError);
            }
        }

        private async Task HandleTerminalClear(UserRequest req)
        {
            try
            {
                var payload = ParseTerminalSessionRequest(req.userMessageContent);
                string userName = req.user?.Name ?? "Unknown";

                if (TryGetTerminalSessionForUser(payload.SessionId, userName, out var session) && session != null)
                {
                    lock (session.History)
                    {
                        session.History.Clear();
                    }
                }

                lock (historyLock)
                {
                    if (string.IsNullOrWhiteSpace(payload.SessionId))
                    {
                        commandHistory.Clear();
                    }
                    else
                    {
                        commandHistory.RemoveAll(record => string.Equals(record.SessionId, payload.SessionId, StringComparison.OrdinalIgnoreCase));
                    }
                }

                await ServiceLog($"Terminal history cleared by {req.user?.Name}");
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new { message = "History cleared" }),
                    "application/json");
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Error in terminal clear endpoint");
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new { error = "Failed to clear history", details = ex.Message }),
                    "application/json",
                    code: HttpStatusCode.InternalServerError);
            }
        }

        internal static void RunCommand(CommandRecord record, int timeoutMs = CommandTimeout)
        {
            using (var process = new Process())
            {
                // Configure process to run command
                process.StartInfo.FileName = "cmd.exe";
                process.StartInfo.Arguments = $"/c {record.Command}";
                process.StartInfo.UseShellExecute = false;
                process.StartInfo.RedirectStandardOutput = true;
                process.StartInfo.RedirectStandardError = true;
                process.StartInfo.CreateNoWindow = true;
                process.StartInfo.StandardOutputEncoding = Encoding.UTF8;
                process.StartInfo.StandardErrorEncoding = Encoding.UTF8;

                var outputBuilder = new StringBuilder();
                var errorBuilder = new StringBuilder();
                // Not disposed: a child holding the pipes can signal them after we have moved on.
                var outputClosed = new ManualResetEventSlim(false);
                var errorClosed = new ManualResetEventSlim(false);

                // Capture output
                process.OutputDataReceived += (sender, e) =>
                {
                    if (e.Data != null)
                    {
                        lock (outputBuilder) outputBuilder.AppendLine(e.Data);
                    }
                    else outputClosed.Set();
                };

                process.ErrorDataReceived += (sender, e) =>
                {
                    if (e.Data != null)
                    {
                        lock (errorBuilder) errorBuilder.AppendLine(e.Data);
                    }
                    else errorClosed.Set();
                };

                // Start process
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                // Wait for cmd.exe itself, not for its pipes to close: something it leaves running
                // (`start app.exe`) holds them open. Only the timed overload does that.
                bool exited = process.WaitForExit(timeoutMs);
                if (exited)
                {
                    var drain = Stopwatch.StartNew();
                    outputClosed.Wait(CommandOutputDrain);
                    var drainLeft = CommandOutputDrain - drain.Elapsed;
                    errorClosed.Wait(drainLeft > TimeSpan.Zero ? drainLeft : TimeSpan.Zero);
                    lock (outputBuilder) record.Output = outputBuilder.ToString();
                    lock (errorBuilder) record.Error = errorBuilder.ToString();
                    record.ExitCode = process.ExitCode;
                    record.Status = process.ExitCode == 0 ? "completed" : "error";
                }
                else
                {
                    // cmd.exe alone would leave its children (e.g. `ping -t`) running.
                    try { process.Kill(entireProcessTree: true); } catch { }
                    process.WaitForExit(5000);
                    lock (outputBuilder) record.Output = outputBuilder.ToString();
                    lock (errorBuilder) record.Error = (errorBuilder.ToString() + Environment.NewLine + "Command execution timeout").Trim();
                    record.Status = "error";
                    record.ExitCode = -1;
                }
            }
        }

        private async Task ExecuteCommandAsync(CommandRecord record)
        {
            try
            {
                RunCommand(record);
                record.CompletedAtUtc = DateTime.UtcNow;
                await ServiceLog($"Terminal command {record.CommandId} finished: {record.Status}");
            }
            catch (Exception ex)
            {
                record.Error = $"Execution error: {ex.Message}";
                record.Status = "error";
                record.CompletedAtUtc = DateTime.UtcNow;
                await ServiceLogError(ex, $"Error executing terminal command {record.CommandId}");
            }
        }
    }
}
