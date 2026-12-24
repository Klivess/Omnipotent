using System.Diagnostics;
using System.Runtime.InteropServices;
using DSharpPlus.Entities;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveBot_Discord;
using Omnipotent.Services.ServerHealth.Probes;

namespace Omnipotent.Services.ServerHealth
{
    /// <summary>
    /// Watches the machine Omnipotent runs on: what uses its processor, memory and disks (by service, route, job
    /// and program), whether its hardware is well, what went wrong and who was behind it.
    /// <para>
    /// It has to work best when the server is at its worst, so nothing here waits for the thread pool: one thread
    /// takes a reading every <see cref="StepSeconds"/> seconds and touches no disk, a second applies the rules and
    /// saves, a third asks Windows the slow questions.
    /// </para>
    /// <para>
    /// ⚠ None of them may run below normal priority. Every garbage collection waits until each thread has stopped, and
    /// on a full processor a thread that others outrank gets no turn to do so: measured here, one low-priority thread
    /// held the whole program still for 2.5 seconds.
    /// </para>
    /// </summary>
    public sealed class ServerHealth : OmniService
    {
        internal const int StepSeconds = 5;
        private const int RulesEverySeconds = 15;
        private const int SaveEverySeconds = 60;
        private static readonly TimeSpan HardwareEvery = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan TemperatureEvery = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan FoldersEvery = TimeSpan.FromHours(24);
        /// <summary>Start-up reads the disks hard enough on its own.</summary>
        private static readonly TimeSpan FoldersAfterStart = TimeSpan.FromMinutes(10);

        /// <summary>Lets Klives switch the Discord messages off.</summary>
        private const string DiscordSetting = "ServerHealth_DiscordAlerts";

        private readonly KliveAPI.KliveAPI? api;
        private readonly SlowProbes slow = new();

        private volatile HealthStore? store;
        private volatile HealthHistory? history;
        private volatile IncidentTracker? incidents;
        private volatile HealthTelling? telling;
        private readonly HealthRules rules = new();

        // Written by one thread, replaced whole, read by the others.
        private volatile HealthNow? now;
        private volatile HardwareReport? hardware;
        private volatile List<VolumeNow> volumes = new();
        private volatile List<Incident> open = new(), lately = new();
        private volatile MachineInfo? machine;
        /// <summary>The hottest sensor of all, and the hottest that is not a disk's.</summary>
        private double temperature = double.NaN, machineTemperature = double.NaN;
        /// <summary>What Windows can hand out once the page file has grown as far as it may, MB.</summary>
        private double commitCeiling = double.NaN;
        private volatile bool scanningFolders;
        private readonly List<Thread> threads = new();

        public ServerHealth(KliveAPI.KliveAPI? api = null)
        {
            name = "Server Health";
            threadAnteriority = ThreadAnteriority.Standard;
            this.api = api;
        }

        /// <summary>The last look at the machine. Never null, so a caller need not know whether one has been taken yet.</summary>
        internal HealthNow Now => now ?? new HealthNow
        {
            AtMs = NowMs(),
            StepSeconds = StepSeconds,
            Machine = machine ?? new MachineInfo { Name = Environment.MachineName, LogicalProcessors = Environment.ProcessorCount },
            Verdict = new HealthVerdict { Tone = HealthTone.Unknown, Title = "Taking the first reading" },
        };
        internal HardwareReport? Hardware => hardware;
        internal HealthHistory? History => history;
        internal IncidentTracker? Incidents => incidents;

        protected override void ServiceMain()
        {
            CancellationToken stopping = cancellationToken.Token;
            ServiceQuitRequest += Finish;
            WorkMeter.CountExceptions();
            StartThread("ServerHealth_Rules", ThreadPriority.Normal, () =>
            {
                // Something else may hold the file for a while, so this can take a minute. Everything else builds on it.
                OpenHistory(stopping);
                if (stopping.IsCancellationRequested) return;
                StartThread("ServerHealth_Readings", ThreadPriority.AboveNormal, () => TakeReadings(stopping), stopping);
                StartThread("ServerHealth_Slow", ThreadPriority.Normal, () => AskSlowQuestions(stopping), stopping);
                ApplyRulesAndSave(stopping);
            }, stopping);
            _ = RegisterRoutesAsync();
            _ = OfferSettingAsync();
        }

        private void OpenHistory(CancellationToken stopping)
        {
            HealthStore? opened = null;
            try
            {
                opened = new HealthStore(OmniPaths.GetPath(OmniPaths.GlobalPaths.ServerHealthDbFile), stopping);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                if (stopping.IsCancellationRequested) return;
                _ = ServiceLogError(ex, "Server Health cannot open its database, so it keeps history only while Omnipotent runs.");
            }
            // Opening waits for up to a minute, longer than stopping does. Nobody else would let go of it then.
            if (stopping.IsCancellationRequested) { opened?.Dispose(); return; }
            store = opened;
            var tracker = new IncidentTracker(opened, NowMs);
            telling = new HealthTelling(tracker, SendToKlives, NowMs);
            incidents = tracker;
            var kept = new HealthHistory(opened, StepSeconds, NowMs) { IncidentsBetween = tracker.Between };
            kept.NoteStart(StartedMs());
            history = kept;
        }

        /// <summary>A setting exists from its first use on. Used only for the first message, it would be too late to switch that one off.</summary>
        private async Task OfferSettingAsync()
        {
            try { await GetBoolOmniSetting(DiscordSetting, defaultValue: true); }
            catch (Exception ex) { await ServiceLogError(ex, "Server Health could not read its Discord setting."); }
        }

        /// <summary>The rules thread saves once more on its way out, so wait for that before letting go of the file.</summary>
        private void Finish()
        {
            Thread[] stoppingThreads;
            telling?.Stop();
            lock (threads) { stoppingThreads = threads.ToArray(); threads.Clear(); }
            foreach (var thread in stoppingThreads) thread.Join(TimeSpan.FromSeconds(3));
            // A message Discord already has must be noted as told, or it is sent again after the start.
            try { telling?.Sending.Wait(TimeSpan.FromSeconds(3)); } catch { }
            try { store?.Dispose(); } catch { }
        }

        private async Task RegisterRoutesAsync()
        {
            try
            {
                await new HealthRoutes(this, api).RegisterAsync();
                await ServiceLog("Server Health is watching the machine.");
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "Server Health could not register its routes.");
            }
        }

        private void StartThread(string threadName, ThreadPriority priority, Action loop, CancellationToken stopping)
        {
            var thread = new Thread(() =>
            {
                try { loop(); }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    _ = ServiceLogError(ex, $"Server Health's {threadName} thread stopped.");
                }
                catch { /* stopping */ }
            })
            { IsBackground = true, Name = threadName, Priority = priority };
            lock (threads) threads.Add(thread);
            thread.Start();
        }

        // ───────────────────────── readings ─────────────────────────

        private void TakeReadings(CancellationToken stopping)
        {
            using var probes = new FastProbes();
            var usage = new UsageAccounting();
            double switchNs = WorkMeter.MeasureSwitchNanoseconds();
            var clock = Stopwatch.StartNew();
            double dueAt = 0;
            long lastSwitches = 0, lastExceptions = WorkMeter.ExceptionsTotal;
            var asleep = SleptSoFar();
            string? lastFailure = null, lastFault = null;

            while (!stopping.IsCancellationRequested)
            {
                double wait = dueAt - clock.Elapsed.TotalSeconds;
                if (wait > 0 && stopping.WaitHandle.WaitOne(TimeSpan.FromSeconds(wait))) return;
                // This thread outranks nearly everything here and asks for almost nothing. If it was kept waiting,
                // so was everything else.
                var slept = SleptSoFar();
                double lateMs = Math.Max(0, (clock.Elapsed.TotalSeconds - dueAt - (slept - asleep).TotalSeconds) * 1000);
                asleep = slept;
                dueAt = clock.Elapsed.TotalSeconds + StepSeconds;

                try
                {
                    var work = WorkMeter.Read(out long switches, out _);
                    probes.CommitCeilingMB = Volatile.Read(ref commitCeiling);
                    var reading = probes.Read();
                    // A probe that fails leaves its own figures unknown and the rest standing.
                    if (probes.Fault != lastFault && (lastFault = probes.Fault) != null)
                        _ = ServiceLogError($"Server Health could not read everything. {lastFault}");
                    if (reading == null)
                    {
                        // Rates need two looks; this was the first.
                        usage.StartFrom(work);
                        lastSwitches = switches;
                        lastExceptions = WorkMeter.ExceptionsTotal;
                        continue;
                    }

                    double switchesPerSec = Math.Max(0, switches - lastSwitches) / Math.Max(0.001, reading.Seconds);
                    lastSwitches = switches;
                    long exceptions = WorkMeter.ExceptionsTotal;
                    reading.Runtime.ExceptionsPerSec = Math.Max(0, exceptions - lastExceptions) / Math.Max(0.001, reading.Seconds);
                    lastExceptions = exceptions;
                    reading.Values[(int)HealthMetric.ExceptionsPerSec] = reading.Runtime.ExceptionsPerSec;
                    reading.Values[(int)HealthMetric.StallMs] = lateMs;
                    double celsius = Volatile.Read(ref temperature);
                    reading.Values[(int)HealthMetric.TemperatureC] = celsius;
                    reading.Values[(int)HealthMetric.MachineTemperatureC] = Volatile.Read(ref machineTemperature);

                    var consumers = usage.Build(reading, work);
                    history!.Add(reading, consumers);

                    double own = consumers.FirstOrDefault(c => c.Kind == ConsumerKind.Service && c.Name == GetName())?.Cpu5mPct ?? 0;
                    var look = new HealthNow
                    {
                        AtMs = reading.AtMs,
                        StepSeconds = StepSeconds,
                        Machine = machine ?? Now.Machine,
                        Cpu = reading.Cpu,
                        Memory = reading.Memory,
                        Disks = reading.Disks,
                        Volumes = volumes,
                        Network = reading.Network,
                        Runtime = reading.Runtime,
                        TemperatureC = double.IsFinite(celsius) ? celsius : null,
                        Consumers = consumers,
                        Open = open,
                        Lately = lately,
                        Monitor = new MonitorCost
                        {
                            CpuPct = own + switchesPerSec * switchNs / 1e9 / Environment.ProcessorCount * 100,
                            SwitchesPerSec = switchesPerSec,
                            AccountedPct = usage.AccountedPct,
                        },
                    };
                    // In the first minutes history does not reach that far back, and the users' own shares do.
                    look.Cpu.Avg5mPct = history.Window.Average(HealthMetric.Cpu, UsageAccounting.Window) ?? Math.Min(100, consumers.Sum(c => c.Cpu5mPct));
                    look.Verdict = HealthVerdicts.For(look, GetManagerUptime());
                    now = look;
                    lastFailure = null;
                }
                catch (Exception ex)
                {
                    // Once per kind of failure, not every five seconds.
                    if (lastFailure != ex.Message) _ = ServiceLogError(ex, "Server Health could not take a reading.");
                    lastFailure = ex.Message;
                }
            }
        }

        /// <summary>How long the machine has slept since it was switched on. A night asleep is not a night frozen.</summary>
        private static TimeSpan SleptSoFar() =>
            QueryUnbiasedInterruptTime(out ulong awake) ? TimeSpan.FromMilliseconds(Environment.TickCount64) - TimeSpan.FromTicks((long)awake) : TimeSpan.Zero;

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryUnbiasedInterruptTime(out ulong time);

        // ───────────────────────── rules and saving ─────────────────────────

        private void ApplyRulesAndSave(CancellationToken stopping)
        {
            var sinceSave = Stopwatch.StartNew();
            string? lastFailure = null, lastSaveError = null, lastReadError = null;
            while (!stopping.WaitHandle.WaitOne(TimeSpan.FromSeconds(RulesEverySeconds)))
            {
                try
                {
                    if (sinceSave.Elapsed.TotalSeconds >= SaveEverySeconds || volumes.Count == 0)
                    {
                        sinceSave.Restart();
                        var read = slow.ReadVolumes();
                        history!.AddVolumes(read);
                        history.FillForecast(read);
                        volumes = read;
                        history.Flush();
                        if (history.LastError != lastSaveError && (lastSaveError = history.LastError) != null)
                            _ = ServiceLogError($"Server Health could not save its history: {lastSaveError}");
                        if (history.LastReadError != lastReadError && (lastReadError = history.LastReadError) != null)
                            _ = ServiceLogError($"Server Health cannot show all of its history. {lastReadError}");
                    }

                    if (now is not { } look) continue;
                    var findings = rules.Evaluate(new RuleInput { Now = look, Window = history!.Window, Hardware = hardware, Up = GetManagerUptime() });
                    var (opened, closed) = incidents!.Update(findings);
                    open = incidents.Open;
                    lately = incidents.Lately;
                    foreach (var incident in opened) _ = ServiceLog($"{incident.Title}. {incident.Detail}");
                    foreach (var incident in closed.Where(c => !opened.Contains(c))) _ = ServiceLog($"Over: {incident.Title}");
                    telling!.Consider(findings);
                    // Killed within the next minute, it would otherwise tell the same again after the start.
                    if (telling.TakeSent()) history.Flush();
                    lastFailure = null;
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    if (lastFailure != ex.Message) _ = ServiceLogError(ex, "Server Health could not check its rules.");
                    lastFailure = ex.Message;
                }
            }
            try { history?.Flush(); } catch { }
        }

        /// <summary>True once the message has gone out. False while KliveBot is not up, or when Klives switched these messages off.</summary>
        private async Task<bool> SendToKlives(string title, string text, bool critical, CancellationToken cancel)
        {
            if (!await GetBoolOmniSetting(DiscordSetting, defaultValue: true)) return false;
            var bot = GetActiveServices().OfType<KliveBotDiscord>().FirstOrDefault(service => service.IsServiceActive());
            if (bot == null || cancel.IsCancellationRequested) return false;
            // Null when Discord did not take it, which KliveBot has logged. Thrown, so that it is tried less and less often.
            _ = await bot.SendMessageToKlives(KliveBotDiscord.MakeSimpleEmbed(title, text, critical ? DiscordColor.Red : DiscordColor.Orange))
                ?? throw new InvalidOperationException("Discord did not take the message.");
            return true;
        }

        // ───────────────────────── slow questions ─────────────────────────

        private void AskSlowQuestions(CancellationToken stopping)
        {
            var up = Stopwatch.StartNew();
            double hardwareAt = 0, temperatureAt = 0, foldersAt = FoldersAfterStart.TotalSeconds;
            machine = slow.ReadMachine();
            do
            {
                Volatile.Write(ref commitCeiling, slow.ReadCommitCeilingMB());
                double at = up.Elapsed.TotalSeconds;
                if (at >= hardwareAt)
                {
                    hardware = slow.ReadHardware(stopping);
                    hardwareAt = up.Elapsed.TotalSeconds + HardwareEvery.TotalSeconds;
                }
                if (at >= temperatureAt)
                {
                    var read = slow.ReadTemperatures();
                    Volatile.Write(ref temperature, Hottest(read));
                    Volatile.Write(ref machineTemperature, Hottest(read.Where(sensor => !sensor.IsDisk)));
                    temperatureAt = up.Elapsed.TotalSeconds + TemperatureEvery.TotalSeconds;
                }
                if (at >= foldersAt && !scanningFolders)
                {
                    foldersAt = up.Elapsed.TotalSeconds + TimeSpan.FromHours(1).TotalSeconds;
                    var report = new StorageReport();
                    history!.FillFolders(report);
                    if (report.FoldersAtMs is not { } last || NowMs() - last >= FoldersEvery.TotalMilliseconds) ScanFolders(stopping);
                }
            }
            while (!stopping.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
        }

        private static double Hottest(IEnumerable<TemperatureReading> sensors) => sensors.Select(sensor => sensor.Celsius).DefaultIfEmpty(double.NaN).Max();

        // On its own thread: on a busy hard disk this takes a long while. The scanner lets every other disk request go first.
        private void ScanFolders(CancellationToken stopping)
        {
            scanningFolders = true;
            StartThread("ServerHealth_Folders", ThreadPriority.Normal, () =>
            {
                try
                {
                    var (folders, seconds, skipped) = FolderScanner.Scan(OmniPaths.GetPath(OmniPaths.GlobalPaths.SavedDataDirectory), stopping);
                    if (!stopping.IsCancellationRequested) history!.SaveFolders(folders, NowMs(), seconds, skipped);
                }
                finally { scanningFolders = false; }
            }, stopping);
        }

        internal StorageReport ReadStorage()
        {
            var report = new StorageReport();
            if (history == null) return report;
            report.Volumes = history.VolumeHistory(90);
            history.FillFolders(report);
            return report;
        }

        private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        private static long StartedMs()
        {
            using var process = Process.GetCurrentProcess();
            return new DateTimeOffset(process.StartTime.ToUniversalTime()).ToUnixTimeMilliseconds();
        }
    }
}
