using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Xml.Linq;
using Omnipotent.Services.ServerHealth;
using Omnipotent.Services.ServerHealth.Probes;

namespace Omnipotent.Tests.ServerHealth
{
    /// <summary>The parts that turn what Windows says into figures and words, and a few looks at the PC running the tests.</summary>
    public class ProbeTests
    {
        // ───────────────────────── fast ─────────────────────────

        [Fact]
        public void TheFirstReadHasNothingToCompareWith_AndTheSecondAddsUp()
        {
            using var probes = new FastProbes();
            Assert.Null(probes.Read());

            // This process has to show up in its own reading, and so does what it allocates.
            var busy = Stopwatch.StartNew();
            long made = 0;
            while (busy.ElapsedMilliseconds < 700) made += new byte[10_000].Length;

            var reading = probes.Read();
            Assert.NotNull(reading);
            Assert.Null(probes.Fault);
            Assert.InRange(reading.Seconds, 0.6, 30);
            Assert.True(made > 0);

            Assert.InRange(reading.Cpu.Pct, 0.01, 100);
            Assert.InRange(reading.Cpu.KernelPct, 0, reading.Cpu.Pct + 0.001);
            Assert.Equal(Environment.ProcessorCount, reading.Cpu.CorePct.Length);
            Assert.InRange(reading.Cpu.CorePct.Average(), reading.Cpu.Pct - 1, reading.Cpu.Pct + 1);
            Assert.InRange(reading.Cpu.OmnipotentPct, 0.2 * 100 / Environment.ProcessorCount * 0.7 / reading.Seconds, 100);
            Assert.True(reading.Cpu.WaitingThreads >= 0);

            Assert.InRange(reading.Memory.AvailableMB, 1, reading.Memory.TotalMB);
            Assert.InRange(reading.Memory.CommitMB, 1, reading.Memory.CommitLimitMB);
            Assert.InRange(reading.Memory.OmnipotentMB, 1, reading.Memory.TotalMB);

            Assert.True(reading.Runtime.AllocMBPerSec > 1);
            Assert.True(reading.Runtime.Threads > 3 && reading.Runtime.Handles > 10 && reading.Runtime.PrivateMB > 1);
            Assert.True(reading.OmnipotentCycles > 0);

            Assert.Contains(reading.Programs, p => p.Key == ProgramNames.ServiceHostKey && p.IsSystem && p.Processes > 1);
            Assert.All(reading.Programs, p => Assert.True(p.CpuPct >= 0 && p.MemoryMB >= 0 && p.Processes > 0 && p.Name.Length > 0));
            Assert.Equal(reading.Programs.Count, reading.Programs.Select(p => p.Key).Distinct().Count());

            // Memory a program was promised is there whether it is in use or not.
            Assert.True(reading.Programs.Sum(p => p.ClaimedMB) > 100);
            Assert.All(reading.Programs, p => Assert.InRange(p.ClaimedMB, 0, reading.Memory.CommitMB * 1.1));

            Assert.Equal(reading.Cpu.Pct, reading.Values[(int)HealthMetric.Cpu]);
            if (reading.Disks.Count > 0) Assert.Equal(reading.Disks.Max(d => d.BusyPct), reading.Values[(int)HealthMetric.DiskBusyPct]);
            Assert.True(double.IsNaN(reading.Values[(int)HealthMetric.TemperatureC]));
        }

        [Fact]
        public void AProgramMovedOutToThePageFileIsNotASmallOne()
        {
            Assert.True(FastProbes.HasOwnRow(new ProgramUsage { MemoryMB = 12, ClaimedMB = 5000 }));
            Assert.False(FastProbes.HasOwnRow(new ProgramUsage { MemoryMB = 12, ClaimedMB = 40, CpuPct = 0.01 }));
        }

        [Fact]
        public void AProgramThisProcessStarted_IsKnownAsIts()
        {
            using var child = Process.Start(new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            try
            {
                var table = new ProcessTable();
                table.Read();
                var entry = table.Entries.Single(p => p.Pid == child.Id);
                Assert.Equal("ping", entry.Key);
                Assert.True(entry.OwnedByUs);
                Assert.Contains(table.Entries, p => !p.OwnedByUs && p.Key == ProgramNames.ServiceHostKey);
                Assert.Equal(Environment.ProcessId, table.Own!.Pid);
                Assert.Equal(0, table.Seconds);

                child.Kill();
                child.WaitForExit();
                table.Read();
                Assert.True(table.Seconds > 0);
                Assert.DoesNotContain(table.Entries, p => p.Pid == child.Id && p.Threads > 0);
            }
            finally
            {
                if (!child.HasExited) child.Kill();
            }
        }

        [Theory]
        [InlineData("chrome.exe", "chrome", "Chrome", false)]
        [InlineData("vmmemWSL", "vmmemwsl", "WSL virtual machine", false)]
        [InlineData("MsMpEng.exe", "msmpeng", "Windows Defender", true)]
        [InlineData("Memory Compression", "memory compression", "Compressed memory", true)]
        [InlineData("ScpToolkit Tray.EXE", "scptoolkit tray", "ScpToolkit Tray", false)]
        public void ProgramsAreCalledWhatAPersonWouldCallThem(string image, string key, string name, bool isSystem)
        {
            var program = ProgramNames.For(image);
            Assert.Equal((key, name, isSystem), (program.Key, program.Name, program.IsSystem));
            Assert.Same(program, ProgramNames.For(image));
        }

        [Fact]
        public void ADiskIsComparedWithItsOwnLastLook()
        {
            // Five seconds, of which one idle; 100 reads of 2 ms and 300 writes of 10 ms.
            var before = new DiskCounters.Counters(1000, 2000, 0, 0, 0, uint.MaxValue - 49, 0, 0, 0);
            var now = new DiskCounters.Counters(1000 + 50 * 1048576, 2000 + 5 * 1048576, 100 * 20_000, 300 * 100_000, 10_000_000, 50, 300, 7, 50_000_000);
            var disk = DiskCounters.Compare(before, now, out double? wait)!;
            Assert.Equal(80, disk.BusyPct, 3);
            Assert.Equal(10, disk.ReadMBPerSec, 3);
            Assert.Equal(1, disk.WriteMBPerSec, 3);
            Assert.Equal(2, disk.ReadLatencyMs!.Value, 3);
            Assert.Equal(10, disk.WriteLatencyMs!.Value, 3);
            Assert.Equal(8, wait!.Value, 3);
            Assert.Equal(80, disk.RequestsPerSec, 3);
            Assert.Equal(7, disk.Queue);

            var idle = DiskCounters.Compare(now, now with { At = 100_000_000, IdleTime = 60_000_000 }, out wait)!;
            Assert.Equal(0, idle.BusyPct);
            Assert.Null(idle.ReadLatencyMs);
            Assert.Null(wait);
            Assert.Null(DiskCounters.Compare(now, now, out _));

            // One file read in five seconds is no measure of how fast a quiet disk is...
            var quiet = DiskCounters.Compare(now, now with { At = 100_000_000, IdleTime = 58_000_000, Reads = now.Reads + 1, ReadTime = now.ReadTime + 2_000_000 }, out wait)!;
            Assert.Equal((4, null, null), (Math.Round(quiet.BusyPct, 3), quiet.ReadLatencyMs, wait));
            // ...but a disk that was busy all along with that one is a very slow one, and worse if it did not finish it.
            var stuck = DiskCounters.Compare(now, now with { At = 100_000_000, Reads = now.Reads + 1, ReadTime = now.ReadTime + 48_000_000 }, out wait)!;
            Assert.Equal((100, 4800, 4800), (stuck.BusyPct, stuck.ReadLatencyMs, wait));
            DiskCounters.Compare(now, now with { At = 100_000_000 }, out wait);
            Assert.Equal(5000, wait);
        }

        /// <summary>A disk that does what it is told, looked at every five seconds.</summary>
        private sealed class MadeUpDisk(bool isStick = false)
        {
            private readonly DiskCounters.Disk disk = new() { Facts = new DiskFacts(1, "Big Disk", "Hard disk", false, false, isStick, isStick, 0), Last = new DiskCounters.Counters() };

            /// <param name="waiting">Requests that are not finished at the end of the look.</param>
            public DiskNow Look(double busyPct, int requests, double eachMs, int waiting = 0, double mbPerSec = 0, double seconds = 5, int looks = 1)
            {
                DiskNow? reading = null;
                for (int i = 0; i < looks; i++)
                {
                    var last = disk.Last!.Value;
                    reading = disk.Look(last with
                    {
                        At = last.At + (long)(seconds * 1e7), IdleTime = last.IdleTime + (long)(seconds * 1e5 * (100 - busyPct)), Queue = waiting,
                        Reads = last.Reads + (uint)requests, ReadTime = last.ReadTime + (long)(requests * eachMs * 1e4), BytesRead = last.BytesRead + (long)(mbPerSec * seconds * 1048576),
                    }, out _);
                }
                return reading!;
            }
        }

        [Fact]
        public void ADiskThatHangsOverAndOver_IsSilentMostOfTheTime()
        {
            var disk = new MadeUpDisk();
            DiskNow reading = new();
            for (int minute = 0; minute < 6; minute++)
            {
                disk.Look(100, 0, 0, waiting: 32, looks: 11);
                reading = disk.Look(100, 782, 2255, mbPerSec: 0.6);
            }
            Assert.Equal(100 * 11 / 12.0, reading.Silent5mPct!.Value, 6);
            Assert.True(reading.Requests5mPerSec > 10 && reading.Wait5mMs > 1000);
            // One request every five seconds is no answer either.
            Assert.Equal(100, new MadeUpDisk().Look(100, 1, 5000, waiting: 4, looks: 60).Silent5mPct!.Value, 6);
            // Nothing to do is not silence, and neither is a line of requests that is being worked off.
            Assert.Equal(0, new MadeUpDisk().Look(0, 0, 0, looks: 60).Silent5mPct!.Value);
            Assert.Equal(0, new MadeUpDisk().Look(100, 500, 1200, waiting: 120, looks: 60).Silent5mPct!.Value);
        }

        [Fact]
        public void FiveMinutesOfADisk_AreKnownOnceFourOfThemAreThere()
        {
            var disk = new MadeUpDisk();
            var early = disk.Look(100, 50, 200, mbPerSec: 30, looks: 47);
            Assert.Equal((null, null, null), (early.Busy5mPct, early.Wait5mMs, early.Moved5mMBPerSec));
            var known = disk.Look(100, 50, 200, mbPerSec: 30);
            Assert.Equal((100, 200, 30), (known.Busy5mPct!.Value, known.Wait5mMs!.Value, known.Moved5mMBPerSec!.Value));
            Assert.Equal(known.RequestsPerSec, known.Requests5mPerSec!.Value, 6);
            // After five other minutes nothing is left of these.
            var later = disk.Look(20, 500, 4, mbPerSec: 10, looks: 60);
            Assert.Equal((20, 4, 10), (Math.Round(later.Busy5mPct!.Value, 6), later.Wait5mMs!.Value, Math.Round(later.Moved5mMBPerSec!.Value, 6)));
        }

        [Fact]
        public void OneLookWithoutAnAnswer_SaysLittleAboutADiskThatAnsweredThousands()
        {
            var disk = new MadeUpDisk();
            disk.Look(95, 4000, 1, waiting: 8, looks: 59);
            var hiccup = disk.Look(100, 0, 0, waiting: 8);
            // Eight that waited five seconds, among 236,000 that took a millisecond.
            Assert.Equal(1.17, hiccup.Wait5mMs!.Value, 2);
        }

        [Fact]
        public void ADiskThatHadToWakeUpForOneFile_IsNotASlowOne()
        {
            var disk = new MadeUpDisk();
            disk.Look(0, 0, 0, looks: 58);
            disk.Look(100, 0, 0, waiting: 1);
            var awake = disk.Look(80, 1, 9000);
            Assert.Equal(3, awake.Busy5mPct!.Value, 6);
            Assert.Null(awake.Wait5mMs);
        }

        [Fact]
        public void ADiskThatHangs_IsAsSlowAsItsRequestsHaveWaited()
        {
            // Not one finished in five minutes: both have waited all that time.
            var hangs = new MadeUpDisk();
            Assert.Equal(295, hangs.Look(100, 0, 0, waiting: 2, looks: 60).Wait5mMs!.Value / 1000, 6);

            // One every thirty seconds, with another one waiting behind it.
            var crawls = new MadeUpDisk();
            for (int i = 0; i < 10; i++)
            {
                crawls.Look(100, 0, 0, waiting: 1, looks: 5);
                crawls.Look(100, 1, 30_000, waiting: 1);
            }
            Assert.Equal(30, crawls.Look(100, 1, 30_000, waiting: 1).Wait5mMs!.Value / 1000, 6);
        }

        [Fact]
        public void ATimeTheMachineSlept_DoesNotCountAsWaiting()
        {
            var disk = new MadeUpDisk();
            disk.Look(10, 20, 5, looks: 60);
            Assert.Null(disk.Look(100, 1, 7_200_000, seconds: 7200).Busy5mPct);
            Assert.Equal(5, disk.Look(100, 20, 5, looks: 48).Wait5mMs!.Value, 6);
        }

        [Fact]
        public void AStickIsSlowByNature_AndNotJudged()
        {
            // A megabyte at a time, eight of them waiting, five a second.
            var written = new MadeUpDisk(isStick: true).Look(100, 25, 1600, waiting: 8, mbPerSec: 5, looks: 60);
            Assert.Equal((100, null, null, null), (written.BusyPct, written.Busy5mPct, written.Wait5mMs, written.Moved5mMBPerSec));
        }

        [Fact]
        public void TheReadingsDoNotAskADiskItsSize()
        {
            // Windows passes that question on to a stick or card, and one that hangs would hold up all readings.
            var listed = new List<DiskFacts>();
            using var counters = new DiskCounters(facts => { listed.Add(facts); return facts.CanBePulledOut; });
            counters.Read();
            Assert.All(listed, facts => Assert.Equal(0, facts.Bytes));
            foreach (var facts in listed.Where(facts => !facts.IsStick))
            {
                using var handle = NativeMethods.OpenDevice(DiskList.PathOf(facts.Index));
                if (handle != null) Assert.True(DiskList.Describe(facts.Index, handle, askSize: true)!.Bytes > 0);
            }
        }

        [Fact]
        public void TheWaitIsThatOfTheBusiestDisk()
        {
            (DiskNow, double?) quick = (new DiskNow { Name = "SSD", BusyPct = 95, Queue = 3 }, 1), slow = (new DiskNow { Name = "Old hard disk", BusyPct = 6 }, 33);
            var reading = new FastReading { Disks = [slow.Item1, quick.Item1] };
            FastProbes.FillValues(reading, DiskCounters.BusiestOf([slow, quick]));
            Assert.Equal((95, 1), (reading.Values[(int)HealthMetric.DiskBusyPct], reading.Values[(int)HealthMetric.DiskLatencyMs]));

            // Too few requests on that disk is "not known", and no reason to take another disk's.
            FastProbes.FillValues(reading, DiskCounters.BusiestOf([slow, (quick.Item1, null)]));
            Assert.Equal((95, double.NaN), (reading.Values[(int)HealthMetric.DiskBusyPct], reading.Values[(int)HealthMetric.DiskLatencyMs]));
            Assert.Null(DiskCounters.BusiestOf([]));
        }

        [Fact]
        public void ADiskThatCanBePulledOutIsNotHeldOpen()
        {
            // As if every disk of this PC were on USB.
            using DiskCounters usb = new(_ => true), held = new(_ => false);
            usb.Read();
            held.Read();
            Thread.Sleep(50);
            var let = usb.Read();
            Assert.Equal(0, usb.HeldOpen);
            Assert.True(held.HeldOpen >= let.Count);
            Assert.Equal(held.Read().Select(d => (d.Index, d.Name)), let.Select(d => (d.Index, d.Name)));
        }

        [Fact]
        public void AFewSegmentsAreNotEnoughToCallANetworkBad()
        {
            Assert.Null(NetworkCounters.ResentPct(20, 5));
            Assert.Equal(1, NetworkCounters.ResentPct(1000, 10));
            Assert.Equal(100, NetworkCounters.ResentPct(100, 400));
        }

        [Theory]
        [InlineData("Ethernet-QoS Packet Scheduler-0000", "Realtek PCIe GbE Family Controller", 6, true, false)]
        [InlineData("vEthernet (WSL (Hyper-V firewall))", "Hyper-V Virtual Ethernet Adapter", 6, false, true)]
        [InlineData("Ethernet", "Realtek PCIe GbE Family Controller", 6, false, false)]
        [InlineData("WiFi", "Ugreen WiFi6 Wireless USB NIC", 71, false, false)]
        // What a VPN carries also goes through the card.
        [InlineData("Home", "Home", 23, false, true)]
        [InlineData("Office", "Office", 131, false, true)]
        [InlineData("NordLynx", "NordLynx Tunnel", 53, false, true)]
        [InlineData("Radmin", "Famatech Radmin VPN Ethernet Adapter", 6, false, true)]
        // Two cards joined into one.
        [InlineData("Team", "Microsoft Network Adapter Multiplexor Driver", 6, false, true)]
        public void OnlyRealNetworkCardsCount(string name, string description, int type, bool layer, bool isVirtual)
        {
            Assert.Equal(layer, NetworkCounters.IsFilterLayer(name));
            Assert.Equal(isVirtual, NetworkCounters.IsVirtualAdapter(name, description, (NetworkInterfaceType)type));
        }

        [Fact]
        public void GarbageCollectionReasonsAreCountedOverFiveMinutes()
        {
            var events = new GcEvents();
            // It no longer listens, so this process's own collections stay out of the count.
            events.Dispose();
            long start = 10_000_000_000;
            events.Count(GcEvents.IndexOf(1), true, start);
            for (int i = 0; i < 3; i++) events.Count(GcEvents.IndexOf(0), false, start + 200_000);

            var both = events.Recent(start + 200_000);
            Assert.Equal(["Something allocated quickly", "Code called GC.Collect"], both.Select(r => r.Reason));
            Assert.Equal([(3, 0), (1, 1)], both.Select(r => (r.Count, r.Full)));
            Assert.Equal("Something allocated quickly", Assert.Single(events.Recent(start + 320_000)).Reason);
            Assert.Empty(events.Recent(start + 600_000));
        }

        [Fact]
        public void ACollectionIsHeardOf()
        {
            using var events = new GcEvents();
            var waited = Stopwatch.StartNew();
            while (waited.Elapsed.TotalSeconds < 20)
            {
                GC.Collect();
                if (events.Recent(Environment.TickCount64).Any(r => r.Reason == "Code called GC.Collect" && r.Full > 0) && events.TakeLongestMs() > 0) return;
                Thread.Sleep(50);
            }
            Assert.Fail("No event about a collection arrived.");
        }

        [Theory]
        [InlineData(".NET Server GC", true, false)]
        [InlineData(".NET BGC", true, false)]
        [InlineData(".NET Tiered Compilation Worker", false, true)]
        [InlineData(".NET TP Worker", false, false)]
        [InlineData("GCHQ poller", false, false)]
        public void RuntimeThreadsAreToldApartByName(string name, bool gc, bool jit)
        {
            Assert.Equal((gc, jit), (ProcessTable.IsGc(name), ProcessTable.IsJit(name)));
        }

        // ───────────────────────── disks ─────────────────────────

        private static readonly DiskHealth.Verdict Healthy = new(0, [2]);

        [Fact]
        public void ADisksOwnAlarmCountsForMoreThanWindowsSayingItIsHealthy()
        {
            // As read from a real disk that Windows called healthy: "no longer reliable", 115% used, 41 °C, 29,242 hours.
            var log = new byte[512];
            (log[0], log[1], log[2], log[3], log[5]) = (4, 314 & 255, 314 >> 8, 100, 115);
            BitConverter.TryWriteBytes(log.AsSpan(128), 29242L);
            var health = DiskList.ParseNvmeLog(log);
            Assert.Equal((4, 41, 115, 29242, 0), (health.Warnings, health.TemperatureC!.Value, health.WearPct, health.PowerOnHours, health.Errors));

            var (tone, detail) = DiskHealth.Judge(Healthy, health.Warnings, new PhysicalDisk { WearPct = health.WearPct, ReadErrors = 0 });
            Assert.Equal(HealthTone.Crit, tone);
            Assert.Equal("The disk says it can no longer be relied on. It has used 115% of the writing it was made for.", detail);
        }

        [Fact]
        public void ADiskThatCallsItselfTooHot_IsNotCalledUnhealthyForIt()
        {
            var disk = new PhysicalDisk { TemperatureC = 86 };
            Assert.Equal((HealthTone.Ok, null), DiskHealth.Judge(Healthy, 2, disk));
            Assert.True(disk.SaysTooHot);
            // Both at once: each is said on its own.
            Assert.Equal((HealthTone.Warn, "It could not read back data once."), DiskHealth.Judge(Healthy, 2, disk = new PhysicalDisk { ReadErrors = 1 }));
            Assert.True(disk.SaysTooHot);
            DiskHealth.Judge(Healthy, 4, disk);
            Assert.False(disk.SaysTooHot);
        }

        [Fact]
        public void ErrorsAreAddedUp_WithoutACounterTheDiskDoesNotSupport()
        {
            Assert.Equal(7, DiskHealth.Errors(new PhysicalDisk { ReadErrors = 5, WriteErrors = 2 }));
            Assert.Equal(2, DiskHealth.Errors(new PhysicalDisk { ReadErrors = 2.8e14, WriteErrors = 2 }));
            Assert.Equal(0, DiskHealth.Errors(new PhysicalDisk()));
        }

        [Fact]
        public void EachDiskOfThisPcKeepsTheLimitItGaveItself()
        {
            foreach (var disk in DiskHealth.Read([]).Where(d => d.Type != "Virtual disk"))
            {
                using var handle = NativeMethods.OpenDevice(DiskList.PathOf(disk.Index));
                if (handle != null) Assert.Equal(DiskList.Temperature(handle, disk.Type == "NVMe SSD")?.WarnAt, disk.WarnAtC);
            }
        }

        [Fact]
        public void ADiskIsOnlyWellWhenSomethingSaysSo()
        {
            Assert.Equal((HealthTone.Ok, null), DiskHealth.Judge(Healthy, 0, new PhysicalDisk { WearPct = 46 }));
            Assert.Equal(HealthTone.Unknown, DiskHealth.Judge(null, 0, new PhysicalDisk()).Tone);
            Assert.Equal(HealthTone.Unknown, DiskHealth.Judge(new(5, []), 0, new PhysicalDisk()).Tone);
            Assert.Equal(HealthTone.Warn, DiskHealth.Judge(new(1, [53285]), 0, new PhysicalDisk()).Tone);
            Assert.Equal((HealthTone.Crit, "Windows expects this disk to fail soon."), DiskHealth.Judge(new(2, [5]), 0, new PhysicalDisk()));
            Assert.Equal((HealthTone.Warn, "It could not read back data 3 times."), DiskHealth.Judge(Healthy, 0, new PhysicalDisk { ReadErrors = 3 }));
            // A counter the disk does not support.
            Assert.Equal(HealthTone.Ok, DiskHealth.Judge(Healthy, 0, new PhysicalDisk { ReadErrors = 2.8e14 }).Tone);
        }

        [Fact]
        public void AStockTemperatureIsBelievedOnlyOnceItMoves()
        {
            using var zones = new ThermalZones(@"\No Such Counter(*)\Nothing");
            // Omnipotent creates this while everything else waits to start.
            Assert.False(zones.Opened);
            Assert.Empty(zones.Read());
            Assert.True(zones.Opened);
            Assert.False(zones.IsReal("TZ00", 27.85));
            Assert.False(zones.IsReal("TZ00", 27.85));
            Assert.True(zones.IsReal("TZ01", 41.05));
            Assert.True(zones.IsReal("TZ00", 31.05));
            Assert.True(zones.IsReal("TZ00", 27.85));
        }

        // ───────────────────────── what Windows wrote down ─────────────────────────

        private const long Boot = 1_797_000_000_000;

        private static WindowsEvents.LogEntry Entry(string provider, int id, int level, long at, params (string Name, string Value)[] data)
        {
            var root = new XElement("Event",
                new XElement("System", new XElement("Provider", new XAttribute("Name", provider)), new XElement("EventID", id), new XElement("Level", level),
                    new XElement("TimeCreated", new XAttribute("SystemTime", DateTimeOffset.FromUnixTimeMilliseconds(at).ToString("yyyy-MM-ddTHH:mm:ss.fffffff") + "Z"))),
                new XElement("EventData", data.Where(d => d.Name != "Binary").Select(d => new XElement("Data", d.Name.Length > 0 ? new XAttribute("Name", d.Name) : null, d.Value)),
                    data.Where(d => d.Name == "Binary").Select(d => new XElement("Binary", d.Value))));
            return WindowsEvents.Parse(root.ToString());
        }

        private static List<MachineEvent> Describe(params WindowsEvents.LogEntry[] entries) =>
            WindowsEvents.Describe(entries, "Omnipotent.exe", Boot, index => index == 1 ? "Big Disk (D:)" : null);

        /// <summary>23 June 2011, 17:34:45 on the clock and 16:34:45 in universal time, as Windows writes it.</summary>
        private const string StoppedBinary = "DB07060004001700110022002D00D602DB07060004001700100022002D00D602600900003C00000001000000600900000000000001000000";

        [Fact]
        public void APowerCutIsOneEntry_AtTheTimeTheServerStopped()
        {
            long stopped = DateTimeOffset.Parse("2011-06-23T16:34:45Z").ToUnixTimeMilliseconds(), back = stopped + 25 * 60_000;
            var cut = Assert.Single(Describe(
                Entry("EventLog", 6008, 2, back + 9_000, ("", "17:34:45"), ("", "23/06/2011"), ("Binary", StoppedBinary)),
                Entry("Microsoft-Windows-Kernel-Power", 41, 1, back, ("BugcheckCode", "0"), ("PowerButtonTimestamp", "0"))));
            Assert.Equal(("shutdown", HealthTone.Crit, 1, stopped, back), (cut.Kind, cut.Severity, cut.Count, cut.AtMs, cut.BackMs));
            Assert.Equal("The server stopped without shutting down (power cut, freeze or reset)", cut.Title);
            Assert.Equal("It was back after 25 minutes.", cut.Detail);
        }

        [Fact]
        public void ABlueScreenIsNotAlsoAPowerCut()
        {
            var crash = Assert.Single(Describe(
                Entry("Microsoft-Windows-Kernel-Power", 41, 1, Boot, ("BugcheckCode", "307"), ("PowerButtonTimestamp", "0")),
                Entry("Microsoft-Windows-WER-SystemErrorReporting", 1001, 2, Boot + 90_000, ("param1", "0x00000133 (0x0000000000000001, 0x0000000000001e00)"), ("param2", @"C:\WINDOWS\MEMORY.DMP"))));
            Assert.Equal(("bluescreen", Boot), (crash.Kind, crash.BackMs));
            Assert.Equal("The reason it gave: a driver or a processor core kept Windows waiting too long (code 0x133).", crash.Detail);
            Assert.DoesNotContain("C:", crash.Title + crash.Detail);

            var held = Assert.Single(Describe(Entry("Microsoft-Windows-Kernel-Power", 41, 1, Boot, ("BugcheckCode", "0"), ("PowerButtonTimestamp", "133000000000000000"))));
            Assert.Equal(("shutdown", "Someone held the power button down."), (held.Kind, held.Detail));
        }

        [Fact]
        public void TheSameTroubleWithinADayIsCounted()
        {
            var events = Describe(
                Entry("disk", 153, 3, Boot + 60_000, ("", @"\Device\Harddisk1\DR1")),
                Entry("disk", 153, 3, Boot + 120_000, ("", @"\Device\Harddisk1\DR1")),
                Entry("disk", 7, 2, Boot + 180_000, ("", @"\Device\Harddisk1\DR1")),
                Entry("disk", 153, 3, Boot - 3 * 86_400_000L, ("", @"\Device\Harddisk1\DR1")),
                Entry("Microsoft-Windows-WHEA-Logger", 17, 3, Boot, ("ErrorSource", "4")),
                Entry("volmgr", 46, 2, Boot));
            Assert.Equal(["A disk has a part that can no longer be read", "A disk was too slow to answer and had to be asked again", "The hardware made an error and corrected it", "A disk was too slow to answer and had to be asked again"], events.Select(e => e.Title));
            Assert.Equal([1, 2, 1, 1], events.Select(e => e.Count));
            Assert.Equal(("It was Big Disk (D:).", "Big Disk (D:)"), (events[1].Detail, events[1].About));
            Assert.Equal("Card or slot", events[2].About);
            Assert.All(events, e => Assert.Null(e.BackMs));
            // Before this start of Windows another disk may have had that number.
            Assert.Equal((null, null), (events[3].Detail, events[3].About));
        }

        [Theory]
        // What the hardware put right by itself, and what it could not.
        [InlineData("Microsoft-Windows-WHEA-Logger", 17, 3, HealthTone.Warn, "The hardware made an error and corrected it")]
        [InlineData("Microsoft-Windows-WHEA-Logger", 47, 3, HealthTone.Warn, "The hardware made an error and corrected it")]
        [InlineData("Microsoft-Windows-WHEA-Logger", 18, 2, HealthTone.Crit, "The hardware made an error it could not correct")]
        [InlineData("Microsoft-Windows-WHEA-Logger", 1, 1, HealthTone.Crit, "The hardware made an error it could not correct")]
        [InlineData("Microsoft-Windows-WHEA-Logger", 29, 3, HealthTone.Crit, "The hardware made an error it could not correct")]
        [InlineData("disk", 7, 2, HealthTone.Crit, "A disk has a part that can no longer be read")]
        [InlineData("disk", 52, 3, HealthTone.Crit, "A disk expects to fail soon")]
        [InlineData("disk", 153, 3, HealthTone.Warn, "A disk was too slow to answer and had to be asked again")]
        [InlineData("storahci", 129, 3, HealthTone.Warn, "A disk stopped answering and was reset")]
        [InlineData("Ntfs", 55, 2, HealthTone.Crit, "The files on a drive are damaged and it needs checking")]
        [InlineData("Ntfs", 131, 2, HealthTone.Crit, "The files on a drive are damaged and it needs checking")]
        [InlineData("Microsoft-Windows-Ntfs", 98, 4, HealthTone.Crit, "The files on a drive are damaged and it needs checking")]
        [InlineData("Microsoft-Windows-Ntfs", 150, 3, HealthTone.Crit, "A disk has a part that can no longer be read")]
        [InlineData("Microsoft-Windows-Ntfs", 162, 2, HealthTone.Crit, "A drive gave back something else than was written to it")]
        [InlineData("Ntfs", 130, 3, HealthTone.Warn, "Damaged files on a drive were repaired")]
        [InlineData("Microsoft-Windows-Ntfs", 140, 3, HealthTone.Warn, "Windows could not save everything to a drive")]
        [InlineData("Microsoft-Windows-Resource-Exhaustion-Detector", 2004, 3, HealthTone.Crit, "Windows ran out of memory to give to programs")]
        public void OnlyWhatLosesDataOrStopsTheServerIsCritical(string provider, int id, int level, string severity, string title)
        {
            var one = Assert.Single(Describe(Entry(provider, id, level, Boot)));
            Assert.Equal((severity, title), (one.Severity, one.Title));
        }

        [Fact]
        public void ADriveIsNamedWhicheverWayWindowsWroteItDown()
        {
            var damaged = Assert.Single(Describe(Entry("Ntfs", 55, 2, Boot, ("DriveName", "D:"), ("DeviceName", @"\Device\HarddiskVolume4"))));
            Assert.Equal(("It was drive D.", "D:"), (damaged.Detail, damaged.About));
            Assert.Equal("It was drive E.", Assert.Single(Describe(Entry("Ntfs", 131, 2, Boot, ("VolumeIdLength", "2"), ("VolumeId", "E:")))).Detail);
            Assert.Null(Assert.Single(Describe(Entry("Ntfs", 55, 2, Boot, ("DriveName", "??")))).Detail);
        }

        /// <summary>Windows' logs as they would be, found by the names of the writers in the question.</summary>
        private sealed class MadeUpLog(DateTime systemFrom, DateTime applicationFrom, IEnumerable<WindowsEvents.LogEntry> entries) : WindowsEvents.ILog
        {
            public bool ApplicationIsClosed;

            public IEnumerable<WindowsEvents.LogEntry> Entries(string log, string filter) =>
                entries.Where(e => log == (e.Provider.StartsWith("Application") || e.Provider == ".NET Runtime" ? "Application" : "System") && filter.Contains($"'{e.Provider}'")
                    && (!filter.Contains("Level=") || filter.Contains($"Level={e.Level}")) && (!filter.Contains("EventData[Data=") || filter.Contains($"'{e.Data["0"]}'"))).OrderByDescending(e => e.AtMs);

            public DateTime Oldest(string log) => log == "System" ? systemFrom
                : ApplicationIsClosed ? throw new UnauthorizedAccessException() : applicationFrom;
        }

        private static (List<MachineEvent> Events, long? FromMs) ReadLog(List<string> notKnown, WindowsEvents.ILog log) =>
            WindowsEvents.Read(notKnown, Boot, _ => null, CancellationToken.None, source: log);

        [Fact]
        public void AFloodOfDiskErrorsDoesNotHideACrash()
        {
            var now = DateTime.UtcNow;
            long At(double hoursAgo) => new DateTimeOffset(now.AddHours(-hoursAgo)).ToUnixTimeMilliseconds();
            var entries = new List<WindowsEvents.LogEntry>
            {
                Entry("Microsoft-Windows-Kernel-Power", 41, 1, At(50), ("BugcheckCode", "0")),
                Entry("Microsoft-Windows-Resource-Exhaustion-Detector", 2004, 3, At(51)),
                Entry("Application Error", 1000, 2, At(52), ("", "Omnipotent.exe")),
                Entry("disk", 7, 2, At(53)),
            };
            // One every ten seconds, and another program that crashes over and over.
            for (int i = 0; i < 5000; i++)
            {
                entries.Add(Entry("disk", 153, 3, At(i / 360.0)));
                entries.Add(Entry("Application Error", 1000, 2, At(i / 360.0), ("", "other.exe")));
            }
            var notKnown = new List<string>();
            var (events, _) = ReadLog(notKnown, new MadeUpLog(now.AddDays(-40), now.AddDays(-40), entries));
            Assert.Equal(["disk", "shutdown", "memory", "omnipotent-crash", "disk"], events.Select(e => e.Kind));
            Assert.Equal(["Warnings about hardware and disks from more than 3 hours ago: so many were written down since then that only the newest 1,000 were read."], notKnown);
        }

        [Fact]
        public void WindowsUnderstandsEveryQuestion()
        {
            // One it does not understand it refuses, like a log it will not open.
            var notKnown = new List<string>();
            Assert.NotNull(WindowsEvents.Read(notKnown, Boot, _ => null, CancellationToken.None).FromMs);
            Assert.DoesNotContain(notKnown, text => text.Contains("would not open"));
        }

        [Fact]
        public void HowFarBackTheLogsGoIsTheShorterOfTheTwo()
        {
            var now = DateTime.UtcNow;
            static long Ms(DateTime at) => new DateTimeOffset(at).ToUnixTimeMilliseconds();
            var notKnown = new List<string>();
            Assert.Equal(Ms(now.AddDays(-2)), ReadLog(notKnown, new MadeUpLog(now.AddDays(-2), now.AddDays(-9), [])).FromMs);
            Assert.Equal(["Earlier power cuts, blue screens and hardware errors: Windows' system log only goes back 2 days.", "Earlier crashes of Omnipotent: Windows' application log only goes back 9 days."], notKnown);

            // Nothing older than thirty days is asked for.
            Assert.InRange(ReadLog([], new MadeUpLog(now.AddDays(-90), now.AddDays(-60), [])).FromMs!.Value, Ms(now.AddDays(-WindowsEvents.Days)), Ms(DateTime.UtcNow.AddDays(-WindowsEvents.Days)));

            notKnown.Clear();
            Assert.Null(ReadLog(notKnown, new MadeUpLog(now.AddDays(-40), now, []) { ApplicationIsClosed = true }).FromMs);
            Assert.Equal(["Crashes of Omnipotent: Windows would not open its application log."], notKnown);
        }

        [Fact]
        public void WhenTheListIsFull_DiskErrorsMakeRoom()
        {
            var now = DateTime.UtcNow;
            long At(double daysAgo) => new DateTimeOffset(now.AddDays(-daysAgo)).ToUnixTimeMilliseconds();
            var entries = new List<WindowsEvents.LogEntry> { Entry("Microsoft-Windows-Kernel-Power", 41, 1, At(29), ("BugcheckCode", "0")) };
            foreach (int id in new[] { 11, 51, 129, 153 })
                for (int day = 0; day < 20; day++) entries.Add(Entry("disk", id, 3, At(day + id / 1000.0)));
            entries.Add(Entry("disk", 7, 2, At(28)));
            var notKnown = new List<string>();
            var (events, _) = ReadLog(notKnown, new MadeUpLog(now.AddDays(-40), now.AddDays(-40), entries));
            Assert.Equal(WindowsEvents.AtMost, events.Count);
            Assert.Equal(["A disk has a part that can no longer be read", "The server stopped without shutting down (power cut, freeze or reset)"], events.TakeLast(2).Select(e => e.Title));
            Assert.Equal(events.OrderByDescending(e => e.AtMs), events);
            Assert.Equal(["Another 22 of the errors Windows wrote down: only the 60 that matter most are listed."], notKnown);
        }

        [Fact]
        public void ACrashOfOmnipotentSaysWhatAndWhere_Once()
        {
            const string report = """
                Application: Omnipotent.exe
                CoreCLR Version: 10.0.1326.50504
                Description: The process was terminated due to an unhandled exception.
                Exception Info: Microsoft.Data.Sqlite.SqliteException (0x80004005): SQLite Error 13: 'database or disk is full'.
                   at Microsoft.Data.Sqlite.SqliteException.ThrowExceptionForRC(Int32 rc, sqlite3 db)
                   at Omnipotent.Services.OmniDefence.OmniDefenceStore.<>c.<<SaveAsync>b__12_0>d.MoveNext()
                """;
            var crash = Assert.Single(Describe(
                Entry("Application Error", 1000, 2, Boot + 2_000, ("", "Omnipotent.exe"), ("", "1.0.0.0"), ("", "0"), ("", "KERNELBASE.dll"), ("", "1"), ("", "2"), ("", "e0434352")),
                Entry(".NET Runtime", 1026, 2, Boot, ("", report)),
                Entry("Application Error", 1000, 2, Boot, ("", "ck3.exe"), ("", "1.0.0.0"), ("", "0"), ("", "ck3.exe"), ("", "1"), ("", "2"), ("", "c0000005"))));
            Assert.Equal(("omnipotent-crash", "Omnipotent crashed"), (crash.Kind, crash.Title));
            Assert.Equal("SqliteException in OmniDefenceStore.SaveAsync: SQLite Error 13: 'database or disk is full'.", crash.Detail);

            var native = Assert.Single(Describe(Entry("Application Error", 1000, 2, Boot, ("", "Omnipotent.exe"), ("", "1.0.0.0"), ("", "0"), ("", "onnxruntime.dll"), ("", "1"), ("", "2"), ("", "c0000005"))));
            Assert.Equal("It used memory that was not its own, in onnxruntime.dll.", native.Detail);

            var endless = Assert.Single(Describe(Entry("Application Error", 1000, 2, Boot, ("", "Omnipotent.exe"), ("", "1.0.0.0"), ("", "0"), ("", "unknown"), ("", "1"), ("", "2"), ("", "c00000fd"))));
            Assert.Equal("A method kept calling itself until there was no room left.", endless.Detail);
        }

        [Theory]
        [InlineData("Omnipotent.Services.OmniDefence.OmniDefence.ServiceMain", "OmniDefence.ServiceMain")]
        [InlineData("Omnipotent.Services.X.Store.<SaveAsync>d__5.MoveNext", "Store.SaveAsync")]
        [InlineData("Omnipotent.Services.X.Store.<>c__DisplayClass3_0.<Load>b__1", "Store.Load")]
        public void MethodsKeepTheNameTheyWereWrittenWith(string frame, string expected) => Assert.Equal(expected, WindowsEvents.MethodIn(frame));

        [Fact]
        public void RunningOutOfMemoryNamesTheHolders()
        {
            var user = XElement.Parse("""
                <UserData><MemoryExhaustionInfo xmlns="http://www.microsoft.com/Windows/Resource/Exhaustion/Detector/Events"><ProcessInfo>
                <Process_1><Name>java.exe</Name><ID>1</ID><CommitCharge>6442450944</CommitCharge></Process_1>
                <Process_2><Name>Omnipotent.exe</Name><ID>2</ID><CommitCharge>3221225472</CommitCharge></Process_2>
                </ProcessInfo></MemoryExhaustionInfo></UserData>
                """);
            Assert.Equal($"Most was held by Java ({6.0:0.0} GB), Omnipotent ({3.0:0.0} GB).", WindowsEvents.LargestHolders(user));
        }

        [Theory]
        [InlineData("2026-12 Cumulative Update for Windows 11 Version 25H2 for x64-based Systems (KB5143579)", true)]
        [InlineData("Security Intelligence Update for Microsoft Defender Antivirus - KB2267602 (Version 1.467.135.0)", false)]
        [InlineData("9N0DX20HK701-Microsoft.WindowsTerminal", false)]
        public void OnlyRealUpdatesCount(string title, bool expected) => Assert.Equal(expected, WindowsUpdates.IsWindowsUpdate(title));

        [Fact]
        public void LeftoversOfInstallersDoNotAskForARestart()
        {
            Assert.False(WindowsUpdates.ReplacesPrograms([@"*1\??\C:\Windows\System32\gamingservicesproxy_19.dll.0", "",
                @"*1\??\C:\ProgramData\Microsoft\EdgeUpdate\Log\MicrosoftEdgeUpdate.log", @"*1!\??\C:\ProgramData\Microsoft\EdgeUpdate\Log\MicrosoftEdgeUpdate.log.bak"]));
            Assert.True(WindowsUpdates.ReplacesPrograms([@"\??\C:\Windows\Temp\new.tmp", @"!\??\C:\Windows\System32\drivers\disk.sys"]));
        }

        // ───────────────────────── the page file ─────────────────────────

        [Fact]
        public void APageFileGrowsAsFarAsItMayAndItsDriveHasRoomFor()
        {
            static double Grow(double freeMB, params PageFiles.PageFile[] files) => PageFiles.CanGrowMB(files, drive => drive == "C:" ? freeMB : drive == "D:" ? 500 : 0);
            Assert.Equal(16_000, Grow(100_000, new PageFiles.PageFile(@"\??\C:\pagefile.sys", 8_000, 24_000)));
            Assert.Equal(3_000, Grow(3_000, new PageFiles.PageFile(@"\??\C:\pagefile.sys", 8_000, 24_000)));
            // One of a fixed size.
            Assert.Equal(0, Grow(100_000, new PageFiles.PageFile(@"\??\C:\pagefile.sys", 8_000, 8_000)));
            // Two that share a drive share its room, and another drive has its own.
            Assert.Equal(3_500, Grow(3_000, new(@"\??\C:\pagefile.sys", 8_000, 10_000), new(@"\??\C:\more\pagefile.sys", 1_000, 10_000), new(@"\??\D:\pagefile.sys", 1_000, 9_000)));
            Assert.Equal(0, Grow(100_000));
        }

        [Fact]
        public void WhatThisPcCanHandOut_CountsAPageFileThatMayStillGrow()
        {
            var files = PageFiles.Read();
            Assert.All(files, file => Assert.True(file.SizeMB > 0 && file.MostMB >= file.SizeMB && file.Drive != null));
            using var slow = new SlowProbes();
            double ceiling = slow.ReadCommitCeilingMB();
            var now = new MemoryNow();
            MemoryCounters.Read(now);
            Assert.Equal(now.CommitLimitMB, now.TotalMB + files.Sum(file => file.SizeMB), now.CommitLimitMB / 50);
            Assert.InRange(ceiling, now.CommitLimitMB - 1, now.CommitLimitMB + files.Sum(file => file.MostMB - file.SizeMB) + 1);

            using var fast = new FastProbes();
            fast.Read();
            Thread.Sleep(20);
            var unknown = fast.Read()!;
            Assert.Equal(unknown.Memory.CommitLimitMB, unknown.Memory.CommitCeilingMB);
            fast.CommitCeilingMB = now.CommitLimitMB * 2;
            Thread.Sleep(20);
            var known = fast.Read()!;
            Assert.Equal(now.CommitLimitMB * 2, known.Memory.CommitCeilingMB);
            Assert.Equal(100 * known.Memory.CommitMB / known.Memory.CommitCeilingMB, known.Values[(int)HealthMetric.CommitPct]);
            // It has grown since that was found out.
            fast.CommitCeilingMB = 1;
            Thread.Sleep(20);
            var grown = fast.Read()!;
            Assert.Equal(grown.Memory.CommitLimitMB, grown.Memory.CommitCeilingMB);
        }

        // ───────────────────────── the machine ─────────────────────────

        [Theory]
        [InlineData("Windows 10 Pro", "26300", "Windows 11 Pro 26300")]
        [InlineData("Windows 10 Pro", "19045", "Windows 10 Pro 19045")]
        [InlineData("Windows Server 2022 Standard", "20348", "Windows Server 2022 Standard 20348")]
        [InlineData(null, null, "Windows")]
        public void WindowsElevenIsNotCalledTen(string? product, string? build, string expected) => Assert.Equal(expected, SlowProbes.OsName(product, build));

        [Theory]
        [InlineData("KLEVV ", "KLEVV")]
        [InlineData("System Product Name", null)]
        [InlineData("To Be Filled By O.E.M.", null)]
        [InlineData("0x80CE", null)]
        [InlineData("", null)]
        public void FillersAreNotNames(string text, string? expected) => Assert.Equal(expected, SlowProbes.Named(text));

        [Fact]
        public void AMemoryModuleThatSaysNothingIsNotAnEmptyOne()
        {
            var module = SlowProbes.Module(name => name == "DeviceLocator" ? "DIMM_A1 " : null);
            Assert.Equal(("DIMM_A1", double.NaN, null, null), (module.Slot, module.SizeGB, module.SpeedMHz, module.Maker));

            module = SlowProbes.Module(name => name switch { "Capacity" => 8589934592UL, "Speed" => 3200u, "ConfiguredClockSpeed" => 0u, "Manufacturer" => "KLEVV", _ => null });
            Assert.Equal(("", 8, 3200, "KLEVV"), (module.Slot, module.SizeGB, module.SpeedMHz, module.Maker));
        }

        [Fact]
        public void ADisksSensorIsMarkedAsOne()
        {
            using var probes = new SlowProbes();
            Assert.All(probes.ReadTemperatures(), t => Assert.Equal(!t.Name.StartsWith("Processor") && !t.Name.StartsWith("Mainboard"), t.IsDisk));
        }

        [Fact]
        public void ThisMachineDescribesItself()
        {
            using var probes = new SlowProbes();
            var machine = probes.ReadMachine();
            Assert.Equal(Environment.MachineName, machine.Name);
            Assert.StartsWith("Windows", machine.Os);
            Assert.InRange(machine.Cores, 1, machine.LogicalProcessors);
            Assert.True(machine.MemoryTotalMB > 500);
            Assert.True(machine.BootedMs < machine.OmnipotentStartedMs + 1000);
            Assert.Contains(probes.ReadVolumes(), v => v.Drive == Path.GetPathRoot(Environment.SystemDirectory)!.TrimEnd('\\') && v.TotalGB > v.FreeGB && v.UsedPct is > 0 and <= 100);
        }

        // ───────────────────────── folders ─────────────────────────

        [Fact]
        public void FoldersAreAddedUp_LinksAreNotFollowed()
        {
            string root = Path.Combine(Path.GetTempPath(), "omni-folders-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "big", "deep"));
                Directory.CreateDirectory(Path.Combine(root, "small"));
                File.WriteAllBytes(Path.Combine(root, "big", "one"), new byte[300_000]);
                File.WriteAllBytes(Path.Combine(root, "big", "deep", "two"), new byte[200_000]);
                File.SetAttributes(Path.Combine(root, "big", "deep", "two"), FileAttributes.Hidden);
                File.WriteAllBytes(Path.Combine(root, "small", "three"), new byte[1000]);
                File.WriteAllBytes(Path.Combine(root, "loose"), new byte[5000]);
                using (var link = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{Path.Combine(root, "small", "link")}\" \"{Path.Combine(root, "big")}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
                    link.WaitForExit();

                // Held open while it grows, as a database is: the folder's own list still says it is empty.
                using var database = new FileStream(Path.Combine(root, "small", "live.db"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                database.Write(new byte[400_000]);
                database.Flush();

                var (folders, seconds, skipped) = FolderScanner.Scan(root, CancellationToken.None);
                Assert.Equal(["big", "small", FolderScanner.LooseFiles], folders.Select(f => f.Name));
                Assert.Equal([2L, 2L, 1L], folders.Select(f => f.Files));
                Assert.Equal(500_000, folders[0].SizeGB * 1073741824, 1);
                Assert.Equal(401_000, folders[1].SizeGB * 1073741824, 1);
                Assert.Equal(0, skipped);
                Assert.True(seconds >= 0);

                using var stop = new CancellationTokenSource();
                stop.Cancel();
                Assert.ThrowsAny<OperationCanceledException>(() => FolderScanner.Scan(root, stop.Token));
            }
            finally
            {
                string link = Path.Combine(root, "small", "link");
                if (Directory.Exists(link)) Directory.Delete(link);
                Directory.Delete(root, true);
            }
        }
    }
}
