using System.Reflection;
using System.Runtime.CompilerServices;
using Omnipotent.Data_Handling;
using Omnipotent.Logging;
using Omnipotent.Service_Manager;

namespace Omnipotent.Tests.AuditFixes.P058_Core
{
    public class ServiceRegistryTests
    {
        private static void MarkActive(OmniService service)
        {
            typeof(OmniService)
                .GetField("ServiceActive", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(service, true);
        }

        /// <summary>A manager with only a registry and a queue-only logger: the real constructor starts the
        /// logger thread, file handler and monitor.</summary>
        private static OmniServiceManager RegistryOnly(params OmniService[] services)
        {
            var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            manager.activeServices = new List<OmniService>(services);
            var logger = new OmniLogging();
            MarkActive(logger);
            typeof(OmniServiceManager)
                .GetField("logger", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(manager, logger);
            var monitor = new OmniServiceMonitor();
            MarkActive(monitor);
            typeof(OmniServiceManager)
                .GetField("monitor", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(manager, monitor);
            typeof(OmniServiceManager)
                .GetField("registryLock", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(manager, new object());
            return manager;
        }

        [Fact]
        public async Task ClassTypeLookupMatchesTheExactType()
        {
            var first = new First.Probe();
            var second = new Second.Probe();
            MarkActive(first);
            var manager = RegistryOnly(first, second);

            // Second.Probe is inactive; a lookup by short name used to mix it into First.Probe's result.
            var found = await manager.GetServiceByClassType<First.Probe>();
            Assert.Single(found);
            Assert.Same(first, found[0]);
            Assert.Empty(await manager.GetServiceByClassType<Second.Probe>());
        }

        [Fact]
        public void NameLookupIsCaseInsensitiveAndNullSafe()
        {
            var probe = new First.Probe();
            var manager = RegistryOnly(probe);
            Assert.Same(probe, manager.GetServiceByName("FIRST PROBE"));
            Assert.Null(manager.GetServiceByName("missing"));
            Assert.Null(manager.GetServiceByName(null!));
        }

        [Fact]
        public void NamedConstructorCreatesTheCancellationToken()
        {
            var service = new NamedProbe();
            var field = typeof(OmniService).GetField("cancellationToken", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Assert.NotNull(field.GetValue(service));
        }

        [Fact]
        public async Task OldThreadCannotMarkARestartedServiceStopped()
        {
            var service = new SlowToStopProbe();
            // TerminateService only interrupts the thread once it has logged, which needs a manager.
            service.ReplaceDataManager(RegistryOnly(service));
            service.ServiceStart();
            Assert.True(service.IsServiceActive());

            await service.RestartService();
            Assert.True(service.IsServiceActive());

            // The first run's thread only now reaches a wait and takes the interrupt it was sent.
            service.ReleaseFirstRun.Set();
            await Task.Delay(500);
            Assert.True(service.IsServiceActive());

            await service.TerminateService();
        }

        [Fact]
        public async Task ACrashedRunStillReportingCannotStopTheRestartedOne()
        {
            var service = new CrashesOnceProbe();
            // No bot is registered, so the crashed run stays in its Discord notice until the restart interrupts it.
            service.ReplaceDataManager(RegistryOnly(service));
            service.ServiceStart();
            for (int i = 0; i < 100 && service.IsServiceActive(); i++) { await Task.Delay(20); }
            Assert.False(service.IsServiceActive());

            Assert.True(await service.RestartService());
            await Task.Delay(1200);
            Assert.True(service.IsServiceActive());
            Assert.True(service.GetThread().IsAlive);

            await service.TerminateService();
        }

        [Fact]
        public async Task OverlappingRestartsLeaveTheServiceRunning()
        {
            var service = new IdleProbe("Idle Probe");
            service.ReplaceDataManager(RegistryOnly(service));
            service.ServiceStart();

            var first = service.RestartService();
            await Task.Delay(250);
            var second = service.RestartService();
            Assert.True(await first);
            Assert.True(await second);

            // An interrupt sent to the wrong thread would have ended it by now.
            await Task.Delay(300);
            Assert.True(service.IsServiceActive());
            Assert.True(service.GetThread().IsAlive);

            await service.TerminateService();
        }

        [Fact]
        public async Task ServicesRegisteredFromSeveralThreadsAreAllKeptOnce()
        {
            var manager = RegistryOnly();
            const int count = 24;
            using var stop = new CancellationTokenSource();
            var reader = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    foreach (var service in manager.activeServices) { _ = service.GetName(); }
                    manager.GetServiceByName("not there");
                }
            });

            // Every name is offered twice, from different threads.
            var added = await Task.WhenAll(Enumerable.Range(0, count * 2)
                .Select(i => Task.Run(() => manager.CreateAndStartNewMonitoredOmniService(new IdleProbe("Probe " + i % count)))));
            stop.Cancel();
            await reader;

            Assert.Equal(count, added.Count(a => a));
            Assert.Equal(count, manager.activeServices.Select(s => s.GetName()).Distinct().Count());
            Assert.Equal(count, manager.activeServices.Count);
            Assert.Equal(count, manager.GetMonitor().GetCurrentServicesBeingMonitored.Count);

            await Task.WhenAll(manager.activeServices.Select(s => s.TerminateService()));
        }

        [Fact]
        public void MessagingKlivesWithoutARunningBotIsSkipped()
        {
            var bot = new Omnipotent.Services.KliveBot_Discord.KliveBotDiscord();
            Assert.False(Program.TryMessageKlives(RegistryOnly(), _ => throw new InvalidOperationException("not reached")));
            Assert.False(Program.TryMessageKlives(RegistryOnly(bot), _ => throw new InvalidOperationException("not reached")));

            // A send that fails or never finishes must not escape to Main either.
            MarkActive(bot);
            Assert.False(Program.TryMessageKlives(RegistryOnly(bot), _ => throw new InvalidOperationException("send failed")));
            Assert.False(Program.TryMessageKlives(RegistryOnly(bot), _ => new TaskCompletionSource<DSharpPlus.Entities.DiscordMessage>().Task, timeoutSeconds: 1));
        }

        [Fact]
        public void ACrashIsWrittenToAFileThatWaitsUntilKlivesCanBeTold()
        {
            string directory = OmniPaths.GetPath(OmniPaths.GlobalPaths.ProcessMonitorLogs);
            string marker = "crash " + Guid.NewGuid().ToString("N");
            string? report = null;
            try
            {
                Program.OnUnhandledException(this, new UnhandledExceptionEventArgs(new InvalidOperationException(marker), true));
                report = Directory.GetFiles(directory, Program.CrashReportPrefix + "*.txt").Single(f => File.ReadAllText(f).Contains(marker));

                Program.ReportPreviousCrashes(RegistryOnly());
                Assert.True(File.Exists(report));
            }
            finally
            {
                if (report != null) { File.Delete(report); }
            }
        }

        private sealed class IdleProbe : OmniService
        {
            public IdleProbe(string name) : base(name, ThreadAnteriority.Low) { }
        }

        private sealed class NamedProbe : OmniService
        {
            public NamedProbe() : base("Named Probe", ThreadAnteriority.Low) { }
        }

        private sealed class CrashesOnceProbe : OmniService
        {
            private int runs;

            public CrashesOnceProbe() : base("Crashes Once Probe", ThreadAnteriority.Low) { }

            protected override void ServiceMain()
            {
                if (Interlocked.Increment(ref runs) == 1) { throw new InvalidOperationException("first run fails"); }
            }
        }

        private sealed class SlowToStopProbe : OmniService
        {
            public readonly ManualResetEventSlim ReleaseFirstRun = new(false);
            private int runs;

            public SlowToStopProbe()
            {
                name = "Slow To Stop Probe";
                threadAnteriority = ThreadAnteriority.Low;
            }

            protected override void ServiceMain()
            {
                if (Interlocked.Increment(ref runs) == 1)
                {
                    // Busy rather than blocked, so the interrupt stays pending until this run waits.
                    while (!ReleaseFirstRun.IsSet) { Thread.SpinWait(1000); }
                }
            }
        }
    }
}

namespace Omnipotent.Tests.AuditFixes.P058_Core.First
{
    public sealed class Probe : OmniService
    {
        public Probe() { name = "First Probe"; }
    }
}

namespace Omnipotent.Tests.AuditFixes.P058_Core.Second
{
    public sealed class Probe : OmniService
    {
        public Probe() { name = "Second Probe"; }
    }
}
