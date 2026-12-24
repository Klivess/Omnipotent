using Omnipotent.Service_Manager;
using Omnipotent.Services.ServerHealth;

namespace Omnipotent.Tests.ServerHealth
{
    public sealed class UsageAccountingTests
    {
        private static readonly WorkTag Api = new("KliveAPI", null);
        private static readonly WorkTag People = new("Omniscience", "GET /omniscience/people");
        private static readonly WorkTag Enrich = new("Omniscience", "enrich job: embeddings");
        private static readonly WorkTag OmniscienceBackground = new("Omniscience", null);

        private readonly Dictionary<WorkTag, (long Cycles, long Bytes, long Exceptions)> totals = new();

        /// <summary>What the meter would say: totals that have grown by this much.</summary>
        private List<WorkMeter.Reading> Work(params (WorkTag Tag, long Cycles, double MB, long Exceptions)[] added)
        {
            foreach (var (tag, cycles, mb, exceptions) in added)
            {
                var before = totals.GetValueOrDefault(tag);
                totals[tag] = (before.Cycles + cycles, before.Bytes + (long)(mb * 1048576), before.Exceptions + exceptions);
            }
            return totals.Select(t => new WorkMeter.Reading(t.Key, t.Value.Cycles, t.Value.Bytes, t.Value.Exceptions)).ToList();
        }

        private static FastReading Machine(double omnipotentPct, ulong omnipotentCycles = 1000, double gcPct = 0, double seconds = 5, params ProgramUsage[] programs)
        {
            var reading = new FastReading { Seconds = seconds, OmnipotentCycles = omnipotentCycles, GcCpuPct = gcPct, Programs = programs.ToList() };
            reading.Values[(int)HealthMetric.CpuOmnipotent] = omnipotentPct;
            reading.Runtime.AllocMBPerSec = double.NaN;
            return reading;
        }

        /// <summary>A reading that knows how much Omnipotent allocated in it.</summary>
        private static FastReading Allocating(double mbPerSec)
        {
            var reading = Machine(0);
            reading.Runtime.AllocMBPerSec = mbPerSec;
            return reading;
        }

        private static FastReading Running(params ProgramUsage[] programs) => Machine(0, 0, programs: programs);

        private static Consumer Find(List<Consumer> consumers, string key) => consumers.Single(c => c.Key == key);

        [Fact]
        public void ServicesShareOmnipotentsProcessorTime_AndThePartsAddUp()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            // Omnipotent used 1,000 cycles, which was 50% of the machine; 100 of that was garbage collection.
            var consumers = usage.Build(Machine(50, 1000, gcPct: 5), Work((Api, 200, 0, 0), (People, 300, 0, 0), (Enrich, 100, 0, 0)));

            Assert.Equal(10, Find(consumers, "service:KliveAPI").CpuPct, 6);
            Assert.Equal(20, Find(consumers, "service:Omniscience").CpuPct, 6);
            Assert.Equal(5, Find(consumers, "runtime:gc").CpuPct, 6);
            Assert.Equal(15, Find(consumers, "runtime:unassigned").CpuPct, 6);
            Assert.Equal(50, consumers.Sum(c => c.CpuPct), 6);
            Assert.Equal(70, usage.AccountedPct, 6);
        }

        [Fact]
        public void WhatHappenedBeforeTheFirstLook_IsNotCountedAsJustNow()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work((Api, 1_000_000, 5000, 400)));
            var api = Find(usage.Build(Machine(10), Work((Api, 500, 10, 1))), "service:KliveAPI");
            Assert.Equal(5, api.CpuPct, 6);
            Assert.Equal(2, api.AllocMBPerSec!.Value, 6);
            Assert.Equal(12, api.ExceptionsPerMin!.Value, 6);
        }

        [Fact]
        public void TwoClocksThatDisagree_NeverMakeThePartsLargerThanTheWhole()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            // More cycles credited than the process is said to have used.
            var consumers = usage.Build(Machine(40, 1000, gcPct: 10), Work((Api, 900, 0, 0), (People, 300, 0, 0)));
            Assert.Equal(40, consumers.Sum(c => c.CpuPct), 6);
            Assert.Equal(22.5, Find(consumers, "service:KliveAPI").CpuPct, 6);
        }

        [Fact]
        public void ATotalThatDipsOnce_IsNeitherNegativeNorCountedTwice()
        {
            var usage = new UsageAccounting();
            usage.StartFrom([new(Api, 1000, 0, 0)]);
            Assert.DoesNotContain(usage.Build(Machine(10), [new(Api, 990, 0, 0)]), c => c.Key == "service:KliveAPI");
            Assert.Equal(1, Find(usage.Build(Machine(10), [new(Api, 1100, 0, 0)]), "service:KliveAPI").CpuPct, 6);
        }

        [Fact]
        public void AServiceThatGoesQuiet_StaysListedForFiveMinutesAndThenLeaves()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            usage.Build(Machine(50), Work((Api, 1000, 30, 0)));
            List<Consumer> consumers = new();
            for (int beat = 0; beat < 59; beat++) consumers = usage.Build(Machine(0), Work());
            var api = Find(consumers, "service:KliveAPI");
            Assert.Equal(0, api.CpuPct);
            Assert.Equal(50.0 / 60, api.Cpu5mPct, 6);
            Assert.Equal(30.0 / 300, api.Alloc5mMBPerSec!.Value, 6);
            Assert.DoesNotContain(usage.Build(Machine(0), Work()), c => c.Key == "service:KliveAPI");
        }

        [Fact]
        public void AProgramThatHasEnded_StaysListedWithWhatItUsed_UntilThatIsFiveMinutesAgo()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            var windows = new ProgramUsage { Key = "services", Name = "Windows services", IsSystem = true, CpuPct = 1, MemoryMB = 300, Processes = 1 };
            var compiler = new ProgramUsage
            {
                Key = "dotnet", Name = ".NET build", About = "Compiling a program.", StartedByOmnipotent = true,
                CpuPct = 80, MemoryMB = 900, ClaimedMB = 1200, IoMBPerSec = 5, Processes = 3, Threads = 40,
            };
            for (int beat = 0; beat < 54; beat++) usage.Build(Running(windows, compiler), Work());

            var consumers = usage.Build(Running(windows), Work());
            var ended = Find(consumers, "program:dotnet");
            Assert.True(ended.Gone);
            Assert.Equal((".NET build", "Compiling a program.", ConsumerKind.Program, true), (ended.Name, ended.About, ended.Kind, ended.StartedByOmnipotent));
            Assert.Equal((0.0, 0, 0), (ended.CpuPct, ended.Processes, ended.Threads));
            Assert.Equal((null, null, null), (ended.MemoryMB, ended.ClaimedMB, ended.IoMBPerSec));
            Assert.Equal(80 * 54.0 / 55, ended.Cpu5mPct, 6);
            Assert.False(Find(consumers, "system:services").Gone);
            // 81% for 54 readings and 1% for one: the list still comes to what the machine really did.
            Assert.Equal((81 * 54.0 + 1) / 55, consumers.Sum(c => c.Cpu5mPct), 6);

            for (int beat = 0; beat < 58; beat++) consumers = usage.Build(Running(windows), Work());
            Assert.Equal((".NET build", true), (Find(consumers, "program:dotnet").Name, Find(consumers, "program:dotnet").Gone));
            Assert.DoesNotContain(usage.Build(Running(windows), Work()), c => c.Key == "program:dotnet");
        }

        [Fact]
        public void AProgramThatIsStartedAgain_IsNoLongerGone()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            var encoder = new ProgramUsage { Key = "ffmpeg", Name = "ffmpeg", CpuPct = 60, MemoryMB = 200, Processes = 1 };
            usage.Build(Running(encoder), Work());
            Assert.True(Find(usage.Build(Running(), Work()), "program:ffmpeg").Gone);
            var again = Find(usage.Build(Running(encoder), Work()), "program:ffmpeg");
            Assert.Equal((false, 60.0, 200.0), (again.Gone, again.CpuPct, again.MemoryMB));
            Assert.Equal(40, again.Cpu5mPct, 6);
        }

        [Fact]
        public void APartOfWindowsNowCountedAsSmall_KeepsItsOwnRowForWhatItUsed()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            usage.Build(Running(new ProgramUsage { Key = "tiworker", Name = "Windows Update installer", IsSystem = true, CpuPct = 50, Processes = 1 }), Work());
            var consumers = usage.Build(Running(new ProgramUsage { Key = "small", Name = "Small programs", CpuPct = 2, MemoryMB = 40, Processes = 30 }), Work());
            var installer = Find(consumers, "system:tiworker");
            Assert.Equal(("Windows Update installer", ConsumerKind.System, true, 25.0), (installer.Name, installer.Kind, installer.Gone, installer.Cpu5mPct));
            Assert.Equal(1, Find(consumers, "program:small").Cpu5mPct, 6);
        }

        [Fact]
        public void HoursOfAllocationsArrivingAtOnce_NeverComeToMoreThanOmnipotentAllocated()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            // KliveAPI's own thread ends, and everything it allocated since it started shows only now.
            var consumers = usage.Build(Allocating(20), Work((Api, 0, 9000, 0), (People, 0, 600, 0), (Enrich, 0, 400, 0)));
            Assert.Equal(18, Find(consumers, "service:KliveAPI").AllocMBPerSec!.Value, 6);
            Assert.Equal(2, Find(consumers, "service:Omniscience").AllocMBPerSec!.Value, 6);
            Assert.Equal(20, consumers.Sum(c => c.Alloc5mMBPerSec ?? 0), 6);
            Assert.Equal([1.2, 0.8], Find(consumers, "service:Omniscience").Activities.Select(a => Math.Round(a.Alloc5mMBPerSec, 6)));
            Assert.Equal(0, Find(usage.Build(Allocating(0), Work((Api, 0, 9000, 0))), "service:KliveAPI").AllocMBPerSec);
        }

        [Theory]
        [InlineData(1, 99)]
        [InlineData(2, 98)]
        [InlineData(12, 80)]
        [InlineData(24, 60)]
        [InlineData(40, 33)]
        public void AJobThatKeepsItsThreadForMinutes_IsStillTheOneThatAllocatedTheMost(int readings, double atLeast)
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            // 100 MB a second, seen only when the job lets go of its thread, beside 5 MB a second seen at once. What is not
            // seen yet is missing, so the figure sags before the next time it is.
            for (int beat = 1; beat <= 120; beat++)
            {
                var reading = Allocating(105);
                var consumers = usage.Build(reading, Work((Enrich, 0, beat % readings == 0 ? 500 * readings : 0, 0), (Api, 0, 25, 0)));
                Assert.True(consumers.Sum(c => c.AllocMBPerSec ?? 0) <= 105 + 1e-6);
                Assert.True(consumers.Sum(c => c.Alloc5mMBPerSec ?? 0) <= reading.Runtime.Alloc5mMBPerSec + 1e-6);
                if (beat < 60 + readings) continue;
                Assert.InRange(Find(consumers, "service:Omniscience").Alloc5mMBPerSec!.Value, atLeast, 100.5);
                Assert.InRange(Find(consumers, "service:KliveAPI").Alloc5mMBPerSec!.Value, 4.5, 5 + 1e-6);
            }
        }

        [Theory]
        [InlineData(20)]
        [InlineData(4)]
        [InlineData(double.NaN)]
        public void AllocationsWithinTheTotal_OrWithNoTotalKnown_AreLeftAsTheyAre(double omnipotentMBPerSec)
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            Assert.Equal(4, Find(usage.Build(Allocating(omnipotentMBPerSec), Work((Api, 0, 20, 0))), "service:KliveAPI").AllocMBPerSec!.Value, 6);
        }

        [Fact]
        public void WhatOmnipotentAllocatedInFiveMinutes_CountsWhoeverDidIt_AndIsNullWhileNotKnown()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            double? Next(double mbPerSec, params (WorkTag, long, double, long)[] added)
            {
                var reading = Allocating(mbPerSec);
                usage.Build(reading, Work(added));
                return reading.Runtime.Alloc5mMBPerSec;
            }

            Assert.Null(Next(double.NaN, (Api, 0, 50, 0)));
            Assert.Equal(30, Next(30, (Api, 0, 10, 0))!.Value, 6);
            Assert.Equal(20, Next(10)!.Value, 6);
            // The services allocated 3,060 MB of it in these 20 seconds, so all together cannot be less.
            Assert.Equal(153, Next(double.NaN, (Api, 0, 3000, 0))!.Value, 6);

            for (int beat = 0; beat < 59; beat++) Next(6);
            Assert.Equal(6, Next(6)!.Value, 6);
            for (int beat = 0; beat < 59; beat++) Assert.NotNull(Next(double.NaN));
            Assert.Null(Next(double.NaN));
        }

        [Fact]
        public void TheRoutesAndJobsBehindAService_AreNamedLargestFirst()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            var omniscience = Find(usage.Build(Machine(100), Work((People, 100, 0, 0), (Enrich, 600, 0, 0), (OmniscienceBackground, 300, 0, 0))), "service:Omniscience");
            Assert.Equal(["enrich job: embeddings", "Background work", "GET /omniscience/people"], omniscience.Activities.Select(a => a.Name));
            Assert.Equal([60.0, 30, 10], omniscience.Activities.Select(a => Math.Round(a.Cpu5mPct, 6)));
        }

        [Fact]
        public void OnlyTheEightLargestActivities_AreListed()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            var tags = Enumerable.Range(1, 12).Select(i => (new WorkTag("KliveAPI", $"GET /{i}"), (long)i * 10, 0.0, 0L)).ToArray();
            var api = Find(usage.Build(Machine(100), Work(tags)), "service:KliveAPI");
            Assert.Equal(8, api.Activities.Count);
            Assert.Equal("GET /12", api.Activities[0].Name);
        }

        [Fact]
        public void Programs_KeepTheirMemoryAndWhoStartedThem()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            var consumers = usage.Build(Machine(0, 0, 0, 5,
                new ProgramUsage { Key = "chrome", Name = "Chrome", CpuPct = 12, MemoryMB = 900, ClaimedMB = 1500, Processes = 14, StartedByOmnipotent = true },
                new ProgramUsage { Key = "msmpeng", Name = "Windows Defender", CpuPct = 4, MemoryMB = 200, Processes = 1, IsSystem = true }), Work());
            var chrome = Find(consumers, "program:chrome");
            Assert.Equal((12.0, 900.0, 1500.0, 14, true), (chrome.CpuPct, chrome.MemoryMB, chrome.ClaimedMB, chrome.Processes, chrome.StartedByOmnipotent));
            Assert.Equal(ConsumerKind.System, Find(consumers, "system:msmpeng").Kind);
            Assert.Null(chrome.AllocMBPerSec);
            // Nothing was said about what Defender claimed, which is not the same as nothing.
            Assert.Null(Find(consumers, "system:msmpeng").ClaimedMB);
        }

        [Fact]
        public void FiguresTheMachineWouldNotGive_DoNotSpoilTheRest()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            var reading = Machine(double.NaN, 0);
            reading.GcCpuPct = double.NaN;
            reading.ShortLivedCpuPct = double.NaN;
            var consumers = usage.Build(reading, Work((Api, 100, 5, 0)));
            Assert.All(consumers, c => Assert.True(double.IsFinite(c.CpuPct) && double.IsFinite(c.Cpu5mPct)));
            Assert.Equal(1, Find(consumers, "service:KliveAPI").AllocMBPerSec!.Value, 6);
        }

        [Fact]
        public void HoursOfReadings_LeaveNoDrift()
        {
            var usage = new UsageAccounting();
            usage.StartFrom(Work());
            var random = new Random(5);
            for (int beat = 0; beat < 5000; beat++) usage.Build(Machine(random.NextDouble() * 100), Work((Api, random.Next(1, 900), random.NextDouble() * 90, 0)));
            List<Consumer> consumers = new();
            for (int beat = 0; beat < 60; beat++) consumers = usage.Build(Machine(20), Work((Api, 500, 10, 0)));
            var api = Find(consumers, "service:KliveAPI");
            Assert.Equal(10, api.Cpu5mPct, 6);
            Assert.Equal(2, api.Alloc5mMBPerSec!.Value, 6);
        }

        [Fact]
        public void TheAnswerForThePage_IsCamelCase_WithNullForWhatIsNotKnown()
        {
            string json = HealthRoutes.ToJson(new HealthNow
            {
                AtMs = 1_766_000_000_123,
                TemperatureC = null,
                Cpu = new CpuNow { Pct = 12.34567, KernelPct = double.NaN, CorePct = [1, double.PositiveInfinity] },
            });
            Assert.Contains("\"atMs\":1766000000123", json);
            Assert.Contains("\"pct\":12.346", json);
            Assert.Contains("\"kernelPct\":null", json);
            Assert.Contains("\"corePct\":[1,null]", json);
            Assert.Contains("\"temperatureC\":null", json);
            Assert.DoesNotContain("NaN", json);
        }
    }
}
