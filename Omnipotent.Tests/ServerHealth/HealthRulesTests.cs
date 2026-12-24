using Omnipotent.Services.ServerHealth;

namespace Omnipotent.Tests.ServerHealth;

/// <summary>What counts as wrong, where it stops being wrong, and whether the words name who did it.</summary>
public sealed class HealthRulesTests
{
    private const long Now = 1_798_045_200_000;
    private const double Total = 16_000;

    /// <summary>The same value over any span, unless one is given for that span.</summary>
    internal sealed class Window : IHealthWindow
    {
        private readonly Dictionary<(HealthMetric, int), double> values = new();
        private readonly Dictionary<HealthMetric, double[]> hours = new();
        public Window Set(HealthMetric metric, double value, int minutes = 0) { values[(metric, minutes)] = value; return this; }
        public Window SetHours(HealthMetric metric, params double[] hourly) { hours[metric] = hourly; return this; }
        private double? Value(HealthMetric metric, TimeSpan span) =>
            values.TryGetValue((metric, (int)span.TotalMinutes), out double exact) ? exact : values.TryGetValue((metric, 0), out double any) ? any : null;
        public double? Average(HealthMetric metric, TimeSpan span) => Value(metric, span);
        public double? Highest(HealthMetric metric, TimeSpan span) => Value(metric, span);
        public double? Lowest(HealthMetric metric, TimeSpan span) => Value(metric, span);
        public IReadOnlyList<double> Hourly(HealthMetric metric, int count) => hours.TryGetValue(metric, out var all) ? all.TakeLast(count).ToArray() : [];
    }

    internal static HealthNow Machine(params Consumer[] consumers) => new()
    {
        AtMs = Now,
        StepSeconds = 5,
        Memory = new MemoryNow { TotalMB = Total, AvailableMB = 6000, CommitLimitMB = 24_000, OmnipotentMB = 5000 },
        Consumers = consumers.ToList(),
    };

    internal static Consumer User(string kind, string key, string name, double cpu, double? memory = null, double? alloc = null, params (string Name, double Cpu, double Alloc)[] activities) => new()
    {
        Kind = kind, Key = key, Name = name, Cpu5mPct = cpu, CpuPct = cpu, MemoryMB = memory, Alloc5mMBPerSec = alloc,
        Activities = activities.Select(a => new ConsumerActivity { Name = a.Name, Cpu5mPct = a.Cpu, Alloc5mMBPerSec = a.Alloc }).ToList(),
    };

    internal static Consumer Service(string name, double cpu, double alloc = 0, params (string, double, double)[] activities) => User(ConsumerKind.Service, "service:" + name, name, cpu, null, alloc, activities);
    internal static Consumer Program(string name, double cpu, double memory = 0) => User(ConsumerKind.Program, "program:" + name.ToLowerInvariant(), name, cpu, memory);

    internal static List<Finding> Evaluate(Window window, HealthNow now, HardwareReport? hardware = null, double upMinutes = 600) =>
        new HealthRules().Evaluate(new RuleInput { Now = now, Window = window, Hardware = hardware, Up = TimeSpan.FromMinutes(upMinutes) });

    private static Finding? Of(List<Finding> findings, string kind, string subject = "") => findings.SingleOrDefault(f => f.Kind == kind && f.Subject == subject);

    // ───────────────────────── processor ─────────────────────────

    [Theory]
    [InlineData(89, 89, 89, null)]
    [InlineData(90, 85, 90, "warn")]
    [InlineData(99, 96, 99, "warn")]
    [InlineData(99, 97, 99, "crit")]
    [InlineData(80, 80, 76, null)]
    [InlineData(80, 80, 74, "ok")]
    public void Cpu_OpensAtOneLevelAndClosesAtAnother(double five, double fifteen, double three, string? tone)
    {
        var window = new Window().Set(HealthMetric.Cpu, five, 5).Set(HealthMetric.Cpu, fifteen, 15).Set(HealthMetric.Cpu, three, 3);
        Assert.Equal(tone, Of(Evaluate(window, Machine()), "cpu")?.Tone);
    }

    [Fact]
    public void Cpu_NamesTheServiceAndItsJob()
    {
        var finding = Of(Evaluate(new Window().Set(HealthMetric.Cpu, 98).Set(HealthMetric.Cpu, 91, 15), Machine(
            Service("OmniscienceV3", 61, 0, ("enrich job: embeddings", 48, 0), ("GET /omniscience/people", 3, 0)),
            User(ConsumerKind.Runtime, "runtime:gc", "Garbage collection", 14), Program("Chrome", 6), Program("Notepad", 1))), "cpu")!;
        Assert.Equal("The processor has been full for 5 minutes, mostly OmniscienceV3", finding.Title);
        Assert.Contains("OmniscienceV3 used 61% (mostly enrich job: embeddings), Omnipotent's garbage collection 14% and Chrome 6%", finding.Detail);
        Assert.Contains("enrich job: embeddings in OmniscienceV3", finding.Advice);
        Assert.Equal(new[] { "OmniscienceV3", "Garbage collection", "Chrome" }, finding.Causes.Select(cause => cause.Name));
        Assert.Equal("enrich job: embeddings", finding.Causes[0].Activity);
        Assert.False(finding.Urgent);
    }

    [Fact]
    public void Cpu_WhenNobodyStandsOut_SaysSo()
    {
        var window = new Window().Set(HealthMetric.Cpu, 93).Set(HealthMetric.Cpu, 93, 15);
        Assert.Equal("The processor has been full for 5 minutes, mostly many parts of Omnipotent at once, led by Demiurge",
            Of(Evaluate(window, Machine(Service("Demiurge", 16), Service("KliveAPI", 14), Service("OmniTumblr", 13), Service("OmniGram", 9))), "cpu")!.Title);
        Assert.Equal("The processor has been full for 5 minutes, shared by many programs at once, led by Chrome",
            Of(Evaluate(window, Machine(Program("Chrome", 20), Service("KliveAPI", 14), Program("Discord", 13), Program("Steam", 9))), "cpu")!.Title);
        Assert.Equal("The processor has been full for 5 minutes", Of(Evaluate(window, Machine(Program("Tiny", 1))), "cpu")!.Title);
    }

    [Fact]
    public void ASecondOne_IsOnlyNamedWhenItCountsItself()
    {
        var full = new Window().Set(HealthMetric.Cpu, 96).Set(HealthMetric.Cpu, 91, 15);
        Assert.Equal("The processor has been full for 5 minutes, shared by many programs at once, led by OmniscienceV3",
            Of(Evaluate(full, Machine(Service("OmniscienceV3", 45), Program("Chrome", 3.2), Program("Java", 3.1))), "cpu")!.Title);
        Assert.EndsWith(", mostly OmniscienceV3 and Chrome", Of(Evaluate(full, Machine(Service("OmniscienceV3", 36), Program("Chrome", 12.5))), "cpu")!.Title);

        var collecting = new Window().Set(HealthMetric.GcPausePct, 14).Set(HealthMetric.AllocMBPerSec, 100);
        Assert.EndsWith(", with OmniscienceV3 using up the most memory", Of(Evaluate(collecting, Machine(Service("OmniscienceV3", 5, 47), Service("KliveMail", 5, 3.5))), "gc")!.Title);
        Assert.EndsWith(", mostly because of OmniscienceV3 and KliveMail", Of(Evaluate(collecting, Machine(Service("OmniscienceV3", 5, 40), Service("KliveMail", 5, 14))), "gc")!.Title);
    }

    [Fact]
    public void Cpu_BackgroundWorkIsNotAnExplanation()
    {
        var finding = Of(Evaluate(new Window().Set(HealthMetric.Cpu, 95), Machine(Service("KliveAPI", 80, 0, ("Background work", 78, 0)))), "cpu")!;
        Assert.Null(finding.Causes[0].Activity);
        Assert.DoesNotContain("Background work", finding.Title + finding.Detail + finding.Advice);
    }

    [Theory]
    [InlineData("system:tiworker", "Windows Update installer", "installing updates")]
    [InlineData("system:svchost:wuauserv", "Windows Update", "installing updates")]
    [InlineData("system:msmpeng", "Windows Defender", "virus scanner")]
    [InlineData("program:vmmemwsl", "WSL virtual machine", "docker stats")]
    [InlineData("system:powershell", "PowerShell", "script")]
    [InlineData("program:blender", "Blender", "Close or restart Blender")]
    [InlineData("program:msedgewebview2", "Edge inside other apps", "Edge showing pages inside other programs")]
    [InlineData("system:svchost", "Windows services", "This is part of Windows.")]
    [InlineData("runtime:jit", "Compiling", "passes by itself")]
    [InlineData("runtime:gc", "Garbage collection", "OmniBlox uses the most: 120 MB a second")]
    public void Cpu_AdviceFitsTheCulprit(string key, string name, string says)
    {
        string kind = key.Split(':')[0];
        var finding = Of(Evaluate(new Window().Set(HealthMetric.Cpu, 95), Machine(User(kind, key, name, 70), Service("OmniBlox", 5, 120))), "cpu")!;
        Assert.Contains(says, finding.Advice);
    }

    [Fact]
    public void Cpu_AProgramThatHasFinished_IsTheCauseButNotToBeClosed()
    {
        var window = new Window().Set(HealthMetric.Cpu, 95);
        var ended = Program("ffmpeg", 60);
        ended.Gone = true;
        var most = Of(Evaluate(window, Machine(ended, Program("Chrome", 8))), "cpu")!;
        Assert.EndsWith("mostly ffmpeg", most.Title);
        Assert.StartsWith("It has finished since", most.Advice);
        // It was not most of it, so there is still someone to do something about.
        ended.Cpu5mPct = 30;
        Assert.Equal("Close or restart Chrome if nobody needs it.", Of(Evaluate(window, Machine(ended, Program("Chrome", 28))), "cpu")!.Advice);
    }

    [Theory]
    [InlineData("program:ffmpeg", "ffmpeg", "ffmpeg used 60%")]
    [InlineData("program:qbittorrent", "qBittorrent", "qBittorrent used 60%")]
    [InlineData("system:short-lived", "Programs that came and went", "Small programs that came and went used 60%")]
    [InlineData("system:interrupts", "Hardware interrupts", "Devices interrupting the processor used 60%")]
    public void ASentence_BeginsWithACapital_ButANameStaysAsItIsWritten(string key, string name, string says) =>
        Assert.Contains($". {says}", Of(Evaluate(new Window().Set(HealthMetric.Cpu, 95), Machine(User(key.Split(':')[0], key, name, 60))), "cpu")!.Detail);

    [Fact]
    public void WhileStartingUp_BusyIsNotAFault()
    {
        var window = new Window().Set(HealthMetric.Cpu, 99).Set(HealthMetric.GcPausePct, 40).Set(HealthMetric.FullGcPerMin, 90)
            .Set(HealthMetric.PoolWaiting, 900).Set(HealthMetric.MemoryAvailableMB, 100);
        Assert.Equal(new[] { "memory" }, Evaluate(window, TwoDisks(5), upMinutes: 9).Select(f => f.Kind));
    }

    [Fact]
    public void WhatIsNotKnown_IsNeitherWrongNorFine()
    {
        var now = Machine();
        now.Memory = new MemoryNow { TotalMB = double.NaN, AvailableMB = double.NaN, OmnipotentMB = double.NaN };
        Assert.Empty(Evaluate(new Window(), now));
    }

    // ───────────────────────── memory ─────────────────────────

    [Theory]
    [InlineData(2000, "ok")]
    [InlineData(1500, null)]
    [InlineData(1200, "warn")]
    [InlineData(600, "crit")]
    public void Memory_CountsOmnipotentAsOne(double free, string? tone)
    {
        var now = Machine(Program("Chrome", 1, 2000), Service("OmniscienceV3", 10), Program("Tiny", 0, 100));
        now.Memory.OmnipotentMB = 9000;
        var finding = Of(Evaluate(new Window().Set(HealthMetric.MemoryAvailableMB, free), now), "memory");
        Assert.Equal(tone, finding?.Tone);
        if (tone is not ("warn" or "crit")) return;
        Assert.Equal("Memory has been almost full for 3 minutes, mostly Omnipotent", finding!.Title);
        Assert.Equal(new[] { "omnipotent", "program:chrome" }, finding.Causes.Select(cause => cause.Key));
        Assert.Equal(56.2, finding.Causes[0].Pct, 1);
        Assert.Contains("8.8 GB", finding.Detail);
        Assert.Equal(tone == "crit", finding.Urgent);
    }

    [Fact]
    public void Memory_IsUrgentOnlyWhenItStaysThatLow()
    {
        var dip = Of(Evaluate(new Window().Set(HealthMetric.MemoryAvailableMB, 600).Set(HealthMetric.MemoryAvailableMB, 900, 15), Machine()), "memory")!;
        Assert.Equal((HealthTone.Crit, false), (dip.Tone, dip.Urgent));
        // For fifteen minutes there is nothing to go by yet.
        var early = Of(Evaluate(new Window().Set(HealthMetric.MemoryAvailableMB, 600, 3), Machine()), "memory")!;
        Assert.Equal((HealthTone.Crit, false), (early.Tone, early.Urgent));
        Assert.True(Of(Evaluate(new Window().Set(HealthMetric.MemoryAvailableMB, 600), Machine()), "memory")!.Urgent);
    }

    [Fact]
    public void Memory_WhenNobodyHoldsMuch_NobodyIsToBlame()
    {
        var now = Machine(Program("claude", 1, 1440), Program("Brave", 1, 1300));
        now.Memory.OmnipotentMB = 900;
        var finding = Of(Evaluate(new Window().Set(HealthMetric.MemoryAvailableMB, 600), now), "memory")!;
        Assert.Equal("Memory has been almost full for 3 minutes, shared by many programs", finding.Title);
        Assert.Contains("claude held 1.4 GB, Brave 1.3 GB and Omnipotent 900 MB.", finding.Detail);
        Assert.Equal("No single program is to blame. Close what is not needed, or give the server more memory.", finding.Advice);
    }

    [Fact]
    public void Commit_NamesWhoClaimedTheMost_NotWhoHoldsTheMost()
    {
        var node = Program("Node.js", 1, 5200);
        node.ClaimedMB = 5400;
        var claude = Program("claude", 1, 3000);
        claude.ClaimedMB = 9500;
        var now = Machine(node, claude);
        now.Runtime.PrivateMB = 6000;
        var finding = Of(Evaluate(new Window().Set(HealthMetric.CommitPct, 97), now), "commit")!;
        Assert.Equal("Memory and page file together have been 97% taken for 3 minutes, with claude claiming the most", finding.Title);
        Assert.Contains("claude had claimed 9.3 GB, Omnipotent 5.9 GB and Node.js 5.3 GB.", finding.Detail);
        Assert.Equal("Close or restart claude, or give Windows a larger page file.", finding.Advice);
        Assert.Equal(39.6, finding.Causes[0].Pct);
    }

    [Fact]
    public void Commit_IsAShareOfTheLargestPageFileThereCanBe()
    {
        var claude = Program("claude", 1, 3000);
        claude.ClaimedMB = 24_000;
        var now = Machine(claude);
        var window = new Window().Set(HealthMetric.CommitPct, 91);
        Assert.Contains("Programs had claimed 91% of the 23 GB Windows can hand out. At 100% they are refused memory and crash.", Of(Evaluate(window, now), "commit")!.Detail);
        now.Memory.CommitCeilingMB = 60_000;
        var canGrow = Of(Evaluate(window, now), "commit")!;
        Assert.Contains("Programs had claimed 91% of the 59 GB Windows can hand out, a larger page file included. At 100% they are refused memory and crash.", canGrow.Detail);
        Assert.Equal(40, canGrow.Causes[0].Pct);
        now.Memory.CommitCeilingMB = now.Memory.CommitLimitMB = double.NaN;
        Assert.StartsWith("Programs had claimed 91% of what Windows can hand out. At", Of(Evaluate(window, now), "commit")!.Detail);
    }

    [Theory]
    [InlineData("system:svchost", "Windows services")]
    [InlineData("system:system", "Windows kernel and drivers")]
    [InlineData("system:memory compression", "Compressed memory")]
    [InlineData("system:msmpeng", "Windows Defender")]
    [InlineData("system:tiworker", "Windows Update installer")]
    [InlineData("system:short-lived", "Programs that came and went")]
    public void NothingThatBelongsToWindows_IsToBeClosedPausedOrMoved(string key, string name)
    {
        var part = User(ConsumerKind.System, key, name, 70, 9000);
        part.ClaimedMB = 15_000;
        part.IoMBPerSec = 80;
        var now = TwoDisks(0);
        now.Consumers = [part];
        var found = Evaluate(new Window().Set(HealthMetric.Cpu, 95).Set(HealthMetric.MemoryAvailableMB, 600).Set(HealthMetric.CommitPct, 97), now).Where(f => f.Tone != HealthTone.Ok).ToList();
        Assert.Equal(new[] { "cpu", "disk-busy", "memory", "commit" }, found.Select(f => f.Kind));
        Assert.All(found, f =>
        {
            Assert.Equal(key, f.Causes[0].Key);
            Assert.DoesNotContain(name, f.Advice);
            Assert.DoesNotMatch("[Pp]ause|move its files", f.Advice);
        });
    }

    [Theory]
    [InlineData(84, "ok")]
    [InlineData(88, null)]
    [InlineData(91, "warn")]
    [InlineData(97, "crit")]
    public void Commit(double pct, string? tone)
    {
        var finding = Of(Evaluate(new Window().Set(HealthMetric.CommitPct, pct), Machine()), "commit");
        Assert.Equal(tone, finding?.Tone);
        Assert.Equal(tone == "crit", finding?.Urgent ?? false);
    }

    // ───────────────────────── garbage collection ─────────────────────────

    [Theory]
    [InlineData(4, 10, "ok")]
    [InlineData(4, 30, null)]
    [InlineData(7, 10, null)]
    [InlineData(11, 10, "warn")]
    [InlineData(3, 45, "warn")]
    [InlineData(26, 10, "crit")]
    public void Gc_OpensOnTimeLostOrOnFullCollections(double pause, double full, string? tone) =>
        Assert.Equal(tone, Of(Evaluate(new Window().Set(HealthMetric.GcPausePct, pause).Set(HealthMetric.FullGcPerMin, full), Machine()), "gc")?.Tone);

    [Fact]
    public void Gc_NobodyIsBlamedForWhatCouldNotBePlaced()
    {
        var window = new Window().Set(HealthMetric.GcPausePct, 6).Set(HealthMetric.FullGcPerMin, 40).Set(HealthMetric.AllocMBPerSec, 200);
        var hardlyAny = Of(Evaluate(window, Machine(new Consumer { Key = "service:KliveAPI", Kind = ConsumerKind.Service, Name = "KliveAPI", Alloc5mMBPerSec = 2 })), "gc")!;
        Assert.Empty(hardlyAny.Causes);
        Assert.DoesNotContain("KliveAPI", hardlyAny.Title);
        Assert.Contains("198 MB a second of new memory could not be put down to any service.", hardlyAny.Detail);

        var some = Of(Evaluate(window, Machine(new Consumer { Key = "service:OmniBlox", Kind = ConsumerKind.Service, Name = "OmniBlox", Alloc5mMBPerSec = 120 })), "gc")!;
        Assert.EndsWith(", mostly because of OmniBlox", some.Title);
        Assert.Equal(60, some.Causes.Single().Pct, 0);
        Assert.Contains("80 MB a second of it could not be put down to any service.", some.Detail);

        var all = Of(Evaluate(window, Machine(new Consumer { Key = "service:OmniBlox", Kind = ConsumerKind.Service, Name = "OmniBlox", Alloc5mMBPerSec = 190 })), "gc")!;
        Assert.DoesNotContain("could not be put down", all.Detail);
    }

    [Fact]
    public void Gc_SaysWhyAndForWhom()
    {
        var now = Machine(Service("KliveAPI", 9, 20), Service("OmniscienceV3", 30, 120, ("enrich job: embeddings", 5, 100)), Program("Chrome", 9));
        now.Runtime.GcReasons = [new() { Reason = "Something allocated quickly", Count = 120, Full = 45 }, new() { Reason = "Code called GC.Collect", Count = 2, Full = 2 }];
        var finding = Of(Evaluate(new Window().Set(HealthMetric.GcPausePct, 18).Set(HealthMetric.FullGcPerMin, 9), now), "gc")!;
        Assert.Equal("Garbage collection has been stopping Omnipotent 18% of the time for 5 minutes, mostly because of OmniscienceV3", finding.Title);
        Assert.Contains("something allocated quickly (120 times, 45 of them full) and code called GC.Collect (twice, all full)", finding.Detail);
        Assert.Contains("OmniscienceV3 used up 120 MB a second", finding.Detail);
        Assert.Equal(85.7, finding.Causes[0].Pct);
        Assert.Equal("enrich job: embeddings", finding.Causes[0].Activity);
        Assert.Equal(2, finding.Causes.Count);
        Assert.False(finding.Urgent);
    }

    private static HealthNow Collecting(params GcReason[] reasons)
    {
        var now = Machine(Service("OmniscienceV3", 30, 120, ("enrich job: embeddings", 5, 100)), Service("OmniBlox", 5, 10));
        now.Runtime.GcReasons = reasons.ToList();
        return now;
    }

    [Fact]
    public void Gc_FullCollections_AreExplainedByTheFullOnes()
    {
        GcReason quick = new() { Reason = "Something allocated quickly", Count = 400, Full = 60 };
        var window = new Window().Set(HealthMetric.GcPausePct, 4).Set(HealthMetric.FullGcPerMin, 43).Set(HealthMetric.MemoryAvailableMB, 5000);

        var shortage = Of(Evaluate(window, Collecting(quick, new() { Reason = "The machine was short of memory", Count = 150, Full = 150 })), "gc")!;
        Assert.Equal("Omnipotent has been running 43 full garbage collections a minute for 5 minutes, most likely for lack of memory", shortage.Title);
        Assert.Contains("The full ones ran because the machine was short of memory (150 times) and something allocated quickly (60 times).", shortage.Detail);
        Assert.StartsWith("The server itself is short of memory.", shortage.Advice);

        var asked = Of(Evaluate(window, Collecting(quick, new() { Reason = "Code called GC.Collect", Count = 210, Full = 210 })), "gc")!;
        Assert.EndsWith("for 5 minutes", asked.Title);
        Assert.Contains("calls GC.Collect", asked.Advice);

        Assert.EndsWith(", mostly because of OmniscienceV3", Of(Evaluate(window, Collecting(quick)), "gc")!.Title);
    }

    [Fact]
    public void Gc_WithHardlyAnyMemoryFree_TheShortageIsTheLikelyReason()
    {
        // What .NET really says when the machine is out of memory: that something allocated quickly.
        var now = Collecting(new GcReason { Reason = "Something allocated quickly", Count = 400, Full = 210 });
        var window = new Window().Set(HealthMetric.GcPausePct, 4).Set(HealthMetric.FullGcPerMin, 43).Set(HealthMetric.MemoryAvailableMB, 1500);
        var finding = Of(Evaluate(window, now), "gc")!;
        Assert.EndsWith(", most likely for lack of memory", finding.Title);
        Assert.Contains("Only 1.5 GB of the server's 16 GB of memory was free", finding.Detail);
        Assert.DoesNotContain("allocated quickly", finding.Detail);
        Assert.StartsWith("The server itself is short of memory.", finding.Advice);
        // Pauses with few full collections are about quick ones, which have nothing to do with it.
        Assert.EndsWith(", mostly because of OmniscienceV3", Of(Evaluate(window.Set(HealthMetric.GcPausePct, 18).Set(HealthMetric.FullGcPerMin, 9), now), "gc")!.Title);
    }

    [Fact]
    public void TheProcessorsAdvice_GivesTheSameReasonForGarbageCollection()
    {
        static (string Cpu, string Gc) Advice(Window window, HealthNow now)
        {
            now.Consumers.Insert(0, User(ConsumerKind.Runtime, "runtime:gc", "Garbage collection", 60));
            var found = Evaluate(window.Set(HealthMetric.Cpu, 97), now);
            return (Of(found, "cpu")!.Advice!, Of(found, "gc")!.Advice!);
        }
        Window Busy(double freeMB) => new Window().Set(HealthMetric.GcPausePct, 6).Set(HealthMetric.FullGcPerMin, 46).Set(HealthMetric.MemoryAvailableMB, freeMB);
        GcReason quick = new() { Reason = "Something allocated quickly", Count = 400, Full = 60 };

        var shortage = Advice(Busy(900), Collecting(quick));
        Assert.Equal(("Garbage is most likely collected this much because the server itself is short of memory. Free some, and most of it stops.",
            "The server itself is short of memory. Free some, and most of these collections stop."), shortage);

        var asked = Advice(Busy(5000), Collecting(quick, new() { Reason = "Code called GC.Collect", Count = 210, Full = 210 }));
        Assert.All(new[] { asked.Cpu, asked.Gc }, text => Assert.Contains("Find the code that calls GC.Collect", text));

        var allocated = Advice(Busy(5000), Collecting(quick));
        Assert.All(new[] { allocated.Cpu, allocated.Gc }, text => Assert.Contains("OmniscienceV3", text));

        // Next to nothing of what was allocated is this service's, so neither names it.
        var unplaced = Machine(Service("KliveAPI", 5, 2));
        unplaced.Runtime.Alloc5mMBPerSec = 200;
        var nobody = Advice(Busy(5000), unplaced);
        Assert.All(new[] { nobody.Cpu, nobody.Gc }, text => Assert.DoesNotContain("KliveAPI", text));
    }

    [Fact]
    public void Gc_SharesAreOfEverythingThatWasAllocated()
    {
        var now = Collecting();
        now.Runtime.Alloc5mMBPerSec = 400;
        var finding = Of(Evaluate(new Window().Set(HealthMetric.GcPausePct, 18), now), "gc")!;
        Assert.Equal(30, finding.Causes.Single().Pct);
        Assert.Contains("270 MB a second of it could not be put down to any service.", finding.Detail);
    }

    // ───────────────────────── disks ─────────────────────────

    /// <summary>C: is quiet, D: has too much to do.</summary>
    private static HealthNow TwoDisks(double programIo, double wait = 60)
    {
        var now = Machine();
        now.Disks =
        [
            new DiskNow { Index = 0, Name = "Samsung SSD 980 1TB", Drives = ["C:"], BusyPct = 5, Busy5mPct = 5, Wait5mMs = 1, Moved5mMBPerSec = 1, Requests5mPerSec = 40, ReadMBPerSec = 1, RequestsPerSec = 40 },
            new DiskNow { Index = 1, Name = "Seagate ST4000", Drives = ["D:"], BusyPct = 99, Busy5mPct = 97, Wait5mMs = wait, Moved5mMBPerSec = 75, Requests5mPerSec = 170, ReadMBPerSec = 20, WriteMBPerSec = 60, RequestsPerSec = 180 },
        ];
        now.Consumers.Add(new Consumer { Key = "program:qbittorrent", Name = "qBittorrent", IoMBPerSec = programIo });
        return now;
    }

    [Fact]
    public void DiskBusy_NamesTheDiskAndAProgramOnlyWhenItStandsOut()
    {
        var blamed = Of(Evaluate(new Window(), TwoDisks(70, 140)), "disk-busy", "D:")!;
        Assert.Equal("The disk with D: (Seagate ST4000) has been overloaded for 5 minutes, with qBittorrent moving the most", blamed.Title);
        Assert.StartsWith("It was busy 97% of the time and each request took 140 ms on average", blamed.Detail);
        Assert.Equal((HealthTone.Crit, false, 140, "ms"), (blamed.Tone, blamed.Urgent, blamed.Value, blamed.Unit));
        Assert.Equal("qBittorrent", Assert.Single(blamed.Causes).Name);
        var shared = TwoDisks(70);
        shared.Consumers.Add(new Consumer { Key = "program:steam", Name = "Steam", IoMBPerSec = 60 });
        Assert.Empty(Of(Evaluate(new Window(), shared), "disk-busy", "D:")!.Causes);
        var open = Of(Evaluate(new Window(), TwoDisks(5)), "disk-busy", "D:")!;
        Assert.Empty(open.Causes);
        Assert.DoesNotContain("qBittorrent", open.Title + open.Detail + open.Advice);
    }

    [Theory]
    [InlineData("system:tiworker", "Windows Update installer", "Let it finish")]
    [InlineData("system:msmpeng", "Windows Defender", "It ends by itself")]
    [InlineData("program:vmmemwsl", "WSL virtual machine", "docker stats")]
    [InlineData("system:system", "Windows kernel and drivers", "This is part of Windows.")]
    [InlineData("program:other-programs", "Small programs", "Task Manager lists them")]
    [InlineData("program:qbittorrent", "qBittorrent", "Pause qBittorrent, or move its files to another disk.")]
    public void DiskBusy_AdviceFitsTheCulprit(string key, string name, string says)
    {
        var now = TwoDisks(0);
        now.Consumers = [new Consumer { Key = key, Kind = key.Split(':')[0], Name = name, IoMBPerSec = 70 }];
        Assert.Contains(says, Of(Evaluate(new Window(), now), "disk-busy", "D:")!.Advice);
    }

    [Theory]
    [InlineData(97.0, 60.0, "warn")]
    [InlineData(97.0, 100.0, "crit")]
    [InlineData(97.0, 24.0, null)]    // busy, and nobody waits
    [InlineData(97.0, null, null)]
    [InlineData(89.0, 300.0, null)]
    [InlineData(61.0, 300.0, null)]
    [InlineData(59.0, 300.0, "ok")]
    [InlineData(null, null, null)]  // plugged in a moment ago
    public void DiskBusy_EveryDiskIsJudgedByItsOwnFiveMinutes(double? busy, double? wait, string? tone)
    {
        var now = TwoDisks(5);
        // Its twin answers at once although it has no less to do, and what a disk does at this moment does not matter.
        (now.Disks[0].BusyPct, now.Disks[0].Busy5mPct, now.Disks[0].Wait5mMs) = (100, 99.9, 1);
        (now.Disks[1].BusyPct, now.Disks[1].Busy5mPct, now.Disks[1].Wait5mMs) = (4, busy, wait);
        // The figures of the busiest disk, as they are kept for the charts.
        var found = Evaluate(new Window().Set(HealthMetric.DiskBusyPct, 100).Set(HealthMetric.DiskLatencyMs, 104), now);
        Assert.Null(Of(found, "disk-busy", "C:"));
        Assert.Equal(tone, Of(found, "disk-busy", "D:")?.Tone);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(2)]     // Omnipotent itself reads the other disk
    public void DiskBusy_NobodyIsBlamedForADiskThatHadLittleOfTheTraffic(double programIo)
    {
        var now = TwoDisks(programIo);
        now.Disks[0].ReadMBPerSec = 310;
        (now.Disks[1].ReadMBPerSec, now.Disks[1].WriteMBPerSec) = (1, 1);
        var finding = Of(Evaluate(new Window(), now), "disk-busy", "D:")!;
        Assert.Empty(finding.Causes);
        Assert.EndsWith("Most of what was read and written then was on another disk, so who keeps this one busy is not known.", finding.Detail);
    }

    [Fact]
    public void DiskBusy_NobodyIsBlamedWhenNothingMoved()
    {
        var now = TwoDisks(0);
        foreach (var disk in now.Disks) (disk.ReadMBPerSec, disk.WriteMBPerSec) = (0, 0);
        Assert.EndsWith("Hardly anything was read or written at that moment, so who keeps it busy is not known.", Of(Evaluate(new Window(), now), "disk-busy", "D:")!.Detail);
    }

    [Fact]
    public void ADiskThatHardlyAnswers_IsNotCalledOverloaded()
    {
        var now = TwoDisks(70, 9000);
        var disk = now.Disks[1];
        // At this moment it finishes all that was waiting, which is not what the five minutes were like.
        (disk.Moved5mMBPerSec, disk.Requests5mPerSec, disk.ReadMBPerSec, disk.WriteMBPerSec, disk.RequestsPerSec) = (0.01, 0.2, 0, 0, 64);
        var finding = Of(Evaluate(new Window(), now), "disk-busy", "D:")!;
        Assert.Equal("The disk with D: (Seagate ST4000) hardly answers", finding.Title);
        Assert.StartsWith("Each request waited 9 seconds on average, where under 25 ms is normal, and next to nothing was read or written in that time.", finding.Detail);
        Assert.Equal("First copy what matters on D: to somewhere else. Then check this disk's cable and its health.", finding.Advice);
        Assert.Equal((HealthTone.Crit, true), (finding.Tone, finding.Urgent));
        Assert.Empty(finding.Causes);
        Assert.Equal("The disk with D: (Seagate ST4000) hardly answered", HealthRules.Reword(finding.Title, finding.Kind, finding.Tone, TimeSpan.FromMinutes(42), over: true));

        // One saved by the first version, which gave a length of time.
        Assert.Equal("The disk with D: hardly answered for 42 minutes", HealthRules.Reword("The disk with D: has hardly answered for 5 minutes", "disk-busy", HealthTone.Crit, TimeSpan.FromMinutes(42), over: true));

        // It hangs, does a lot in a moment and hangs again. What a request took on average says nothing then.
        foreach (double? average in new double?[] { 2255, 297, 18, null })
        {
            (disk.Requests5mPerSec, disk.Moved5mMBPerSec, disk.Silent5mPct, disk.Wait5mMs) = (420, 16, 92, average);
            finding = Of(Evaluate(new Window(), now), "disk-busy", "D:")!;
            Assert.Equal(("The disk with D: (Seagate ST4000) hardly answers", true, average), (finding.Title, finding.Urgent, finding.Value));
            Assert.StartsWith("For 92% of the time requests waited and next to none was finished. That is not too much work", finding.Detail);
        }
        (disk.Silent5mPct, disk.Wait5mMs) = (20, 9000);
        Assert.Contains("has been overloaded", Of(Evaluate(new Window(), now), "disk-busy", "D:")!.Title);

        // It writes slowly, but it writes.
        (disk.Requests5mPerSec, disk.Moved5mMBPerSec, disk.Silent5mPct) = (0.2, 4, 0);
        Assert.Contains("has been overloaded", Of(Evaluate(new Window(), now), "disk-busy", "D:")!.Title);
        // A hard disk with hundreds of tiny requests in line does not move much either, and has a moment with nothing to do.
        (disk.Moved5mMBPerSec, disk.Requests5mPerSec, disk.RequestsPerSec) = (0.4, 94, 3.8);
        Assert.Contains("has been overloaded", Of(Evaluate(new Window(), now), "disk-busy", "D:")!.Title);
    }

    [Fact]
    public void ADriveOnTwoDisks_IsOnlyFineWhenBothAre()
    {
        var now = TwoDisks(5, 200);
        foreach (var disk in now.Disks) disk.Drives = ["D:"];
        PhysicalDisk failing = new() { Index = 0, Drives = ["D:"], Name = "First", Type = "SSD", Health = HealthTone.Crit, TemperatureC = 75 };
        PhysicalDisk well = new() { Index = 1, Drives = ["D:"], Name = "Second", Type = "SSD", Health = HealthTone.Ok, TemperatureC = 40 };
        foreach (var disks in new[] { new[] { failing, well }, new[] { well, failing } })
        {
            var found = Evaluate(new Window(), now, new HardwareReport { Disks = disks.ToList() });
            Assert.Equal(new[] { "disk-busy", "disk-health", "disk-heat" }, found.Select(f => f.Kind));
            Assert.DoesNotContain(found, f => f.Tone == HealthTone.Ok);
        }
        (failing.Health, failing.TemperatureC, now.Disks[1].Busy5mPct) = (HealthTone.Ok, 41, 10);
        var mended = Evaluate(new Window(), now, new HardwareReport { Disks = [failing, well] });
        Assert.Equal(new[] { ("disk-busy", "D:", "ok"), ("disk-health", "D:", "ok"), ("disk-heat", "D:", "ok") }, mended.Select(f => (f.Kind, f.Subject, f.Tone)));
    }

    [Theory]
    [InlineData(476, 100, null, "ok")]
    [InlineData(476, 40, null, "warn")]
    [InlineData(476, 15, null, "crit")]
    [InlineData(100, 9, null, "warn")]
    [InlineData(60, 4.5, null, "crit")]
    [InlineData(4000, 300, null, "ok")]     // 7.5%, but 300 GB is plenty
    [InlineData(4000, 120, null, "ok")]     // 3%, and still 120 GB
    [InlineData(8, 4, null, "ok")]          // half empty: 4 GB is not little for a drive of 8
    [InlineData(1000, 400, 10.0, "warn")]
    [InlineData(1000, 400, 2.0, "crit")]
    [InlineData(1000, 400, 18.0, null)]
    [InlineData(1000, 400, 30.0, "ok")]
    [InlineData(0.5, 0.01, null, null)]
    public void DiskSpace(double total, double free, double? fullInDays, string? tone)
    {
        var now = Machine();
        now.Volumes = [new VolumeNow { Drive = "C:", TotalGB = total, FreeGB = free, GrowthGBPerDay = fullInDays is { } days ? free / days : 0, FullInDays = fullInDays }];
        var finding = Of(Evaluate(new Window(), now), "disk-space", "C:");
        Assert.Equal(tone, finding?.Tone);
        Assert.Equal(tone == "crit", finding?.Urgent ?? false);
    }

    [Theory]
    [InlineData(6, 9, "D: is almost full: 6 GB of 900 GB left", "That is 0.7% of the drive. It fills by 9 GB a day, so it is full in less than a day.")]
    [InlineData(400, 440, "D: will be full in less than a day", "There is 400 GB of 900 GB left. It fills by 440 GB a day, so it is full in less than a day.")]
    [InlineData(400, 40, "D: will be full in about 10 days", "There is 400 GB of 900 GB left. It fills by 40 GB a day, so it is full in about 10 days.")]
    public void DiskSpace_SaysWhenItIsFull(double free, double growth, string title, string detail)
    {
        var now = Machine();
        now.Volumes = [new VolumeNow { Drive = "D:", TotalGB = 900, FreeGB = free, GrowthGBPerDay = growth, FullInDays = free / growth }];
        var finding = Of(Evaluate(new Window(), now), "disk-space", "D:")!;
        Assert.Equal((title, detail), (finding.Title, finding.Detail));
    }

    [Fact]
    public void DiskHealth_PassesOnWhatTheDiskSays()
    {
        var hardware = new HardwareReport
        {
            Disks =
            [
                new PhysicalDisk { Index = 0, Name = "Samsung SSD 870", Type = "SSD", Drives = ["C:"], Health = HealthTone.Ok, TemperatureC = 75, WearPct = 40 },
                new PhysicalDisk { Index = 1, Name = "Seagate ST4000", Type = "Hard disk", Drives = ["D:", "E:"], Health = HealthTone.Crit, HealthDetail = "It says it is about to fail." },
                new PhysicalDisk { Index = 2, Name = "Crucial MX500", Type = "SSD", Drives = ["F:"], Health = HealthTone.Ok, WearPct = 93 },
                new PhysicalDisk { Index = 3, Name = "WD Blue", Type = "Hard disk", Drives = [], Health = HealthTone.Warn, HealthDetail = "It could not read back data 12 times.", ReadErrors = 12, WriteErrors = 2.8e14, WearPct = 95 },
                new PhysicalDisk { Index = 4, Name = "Mystery", Drives = ["G:"], Health = HealthTone.Unknown },
                new PhysicalDisk { Index = 5, Name = "Kingston", Type = "SSD", Drives = ["H:"], Health = HealthTone.Ok, TemperatureC = 41 },
            ],
        };
        var found = Evaluate(new Window(), Machine(), hardware).Where(f => f.Kind == "disk-health").ToList();
        // "Unknown" is neither good nor bad, and a hot disk can be a sound one.
        Assert.Equal(new[] { "D: E:", "F:", "WD Blue (4)", "C:", "H:" }, found.Select(f => f.Subject));
        Assert.Equal("The disk with D: and E: (Seagate ST4000) is failing", found[0].Title);
        Assert.Equal("It says it is about to fail.", found[0].Detail);
        Assert.Contains("93%", found[1].Title);
        Assert.Equal("The WD Blue is showing signs of trouble", found[2].Title);
        // Errors count for more than wear, and a counter the disk does not support does not count.
        Assert.Equal(new (double?, string?)[] { (null, null), (93, "%"), (12, "errors") }, found.Take(3).Select(f => (f.Value, f.Unit)));
        Assert.All(found.Take(3), f => Assert.True(f.Urgent));
        Assert.All(found.Skip(3), f => Assert.Equal(HealthTone.Ok, f.Tone));
    }

    [Theory]
    [InlineData("SSD", 71, null, "SSDs are made for up to 70 °C.")]
    [InlineData("Hard disk", 61, null, "Hard disks are made for up to 60 °C.")]
    [InlineData("Hard disk", 56, 55.0, "Its own limit is 55 °C.")]
    [InlineData("SSD", 76, 85.0, null)]
    // It raises an alarm of its own when it gets too hot.
    [InlineData("NVMe SSD", 76, null, null)]
    [InlineData("NVMe SSD", 86, 85.0, "Its own limit is 85 °C.")]
    public void DiskHeat_TooHotIsWhatTheDiskItselfSays(string type, double celsius, double? warnAt, string? says)
    {
        var hardware = new HardwareReport { Disks = [new PhysicalDisk { Name = "Disk", Type = type, Drives = ["C:"], Health = HealthTone.Ok, TemperatureC = celsius, WarnAtC = warnAt }] };
        var finding = Of(Evaluate(new Window(), Machine(), hardware), "disk-heat", "C:")!;
        Assert.Equal(says == null ? HealthTone.Ok : HealthTone.Warn, finding.Tone);
        if (says != null) Assert.StartsWith(says, finding.Detail);
    }

    [Theory]
    [InlineData(66.0, false, null)]     // under the limit, but it has not cooled down
    [InlineData(65.0, false, "ok")]
    [InlineData(null, false, null)]
    [InlineData(66.0, true, "warn")]
    [InlineData(null, true, "warn")]
    public void DiskHeat_IsOverOnceItHasCooledDownAndTheAlarmIsOff(double? celsius, bool saysTooHot, string? tone)
    {
        var disk = new PhysicalDisk { Name = "Disk", Type = "NVMe SSD", Drives = ["C:"], Health = HealthTone.Ok, TemperatureC = celsius, WarnAtC = 70, SaysTooHot = saysTooHot };
        var finding = Of(Evaluate(new Window(), Machine(), new HardwareReport { Disks = [disk] }), "disk-heat", "C:");
        Assert.Equal(tone, finding?.Tone);
        if (tone != "warn") return;
        Assert.Equal($"The disk with C: (Disk) is too hot{(celsius == null ? "" : " at 66 °C")}", finding!.Title);
        Assert.StartsWith("The disk itself raised the alarm.", finding.Detail);
        Assert.Equal((celsius, celsius == null ? null : "°C", true), (finding.Value, finding.Unit, finding.Urgent));
    }

    [Fact]
    public void DiskHeat_IsAlsoFoundOnADiskThatIsInTroubleAlready()
    {
        var disk = new PhysicalDisk { Name = "WD Blue", Type = "Hard disk", Drives = ["D:"], Health = HealthTone.Warn, HealthDetail = "It could not read back data once.", ReadErrors = 1, TemperatureC = 85, WarnAtC = 70 };
        var found = Evaluate(new Window(), Machine(), new HardwareReport { Disks = [disk] });
        Assert.Equal(new[] { ("disk-health", "D:", 1.0, "errors"), ("disk-heat", "D:", 85.0, "°C") }, found.Select(f => (f.Kind, f.Subject, f.Value!.Value, f.Unit!)));
        disk.TemperatureC = 40;
        Assert.Equal(new[] { ("disk-health", "warn"), ("disk-heat", "ok") }, Evaluate(new Window(), Machine(), new HardwareReport { Disks = [disk] }).Select(f => (f.Kind, f.Tone)));
    }

    // ───────────────────────── speed and heat ─────────────────────────

    [Fact]
    public void SpeedLimit_OnlyMattersWhenThereIsWork()
    {
        Assert.Null(Of(Evaluate(new Window().Set(HealthMetric.CpuSpeedLimit, 50).Set(HealthMetric.Cpu, 20), Machine()), "speed-limit"));
        Assert.Equal(HealthTone.Ok, Of(Evaluate(new Window().Set(HealthMetric.CpuSpeedLimit, 90).Set(HealthMetric.Cpu, 80), Machine()), "speed-limit")!.Tone);
        var hot = Of(Evaluate(new Window().Set(HealthMetric.CpuSpeedLimit, 55).Set(HealthMetric.Cpu, 80).Set(HealthMetric.MachineTemperatureC, 88), Machine()), "speed-limit")!;
        Assert.Equal("The processor has been held to 55% of its speed for 5 minutes", hot.Title);
        Assert.Contains("88 °C", hot.Detail);
        var cool = Of(Evaluate(new Window().Set(HealthMetric.CpuSpeedLimit, 55).Set(HealthMetric.Cpu, 80).Set(HealthMetric.MachineTemperatureC, 51), Machine()), "speed-limit")!;
        Assert.Contains("heat is not the reason", cool.Detail);
        Assert.DoesNotContain("fans", cool.Advice);
    }

    [Fact]
    public void ADisksTemperature_SaysNothingAboutTheProcessor()
    {
        var hardware = new HardwareReport { Temperatures = [new TemperatureReading { Name = "Samsung SSD 870 (D:)", Celsius = 96, IsDisk = true }, new TemperatureReading { Name = "Processor", Celsius = 92 }] };
        var window = new Window().Set(HealthMetric.CpuSpeedLimit, 55).Set(HealthMetric.Cpu, 80).Set(HealthMetric.TemperatureC, 96);
        var unknown = Evaluate(window, Machine(), hardware);
        Assert.Null(Of(unknown, "heat"));
        Assert.Contains("This machine does not report its processor's temperature, so whether heat is the reason is not known.", Of(unknown, "speed-limit")!.Detail);
        Assert.Contains("The warmest sensor is \"Processor\".", Of(Evaluate(window.Set(HealthMetric.MachineTemperatureC, 92), Machine(), hardware), "heat")!.Detail);
    }

    [Theory]
    [InlineData(79, "ok")]
    [InlineData(85, null)]
    [InlineData(91, "warn")]
    [InlineData(99, "crit")]
    public void Heat(double celsius, string? tone) => Assert.Equal(tone, Of(Evaluate(new Window().Set(HealthMetric.MachineTemperatureC, celsius), Machine()), "heat")?.Tone);

    // ───────────────────────── growth ─────────────────────────

    private static double[] Hours(int count, Func<int, double> value) => Enumerable.Range(0, count).Select(value).ToArray();

    [Fact]
    public void Leak_IsAStraightLineUp()
    {
        double[] wobble = [0, 15, -10, 5, 12, -8, 3, 9, -4, 6];
        var now = Machine();
        now.Memory.AvailableMB = 3000;
        var finding = Of(Evaluate(new Window().SetHours(HealthMetric.OmnipotentMB, Hours(10, i => 4000 + 130 * i + wobble[i])), now), "leak")!;
        Assert.Equal(HealthTone.Warn, finding.Tone);
        Assert.Matches(@"^Omnipotent's memory has been growing by 1[23]\d MB an hour for 8 hours$", finding.Title);
        Assert.Contains("about 23 hours", finding.Detail);
        now.Memory.AvailableMB = 600;
        Assert.Equal(HealthTone.Crit, Of(Evaluate(new Window().SetHours(HealthMetric.OmnipotentMB, Hours(10, i => 4000 + 130 * i)), now), "leak")!.Tone);
        now.Memory.AvailableMB = 100;
        Assert.Contains("the server runs out of memory in less than an hour.", Of(Evaluate(new Window().SetHours(HealthMetric.OmnipotentMB, Hours(10, i => 4000 + 130 * i)), now), "leak")!.Detail);
    }

    [Fact]
    public void Leak_IsNotACacheThatFills()
    {
        // Levels off, as memory does after a start.
        Assert.NotEqual(HealthTone.Warn, Of(Evaluate(new Window().SetHours(HealthMetric.OmnipotentMB, Hours(12, i => 6000 - 3000 * Math.Exp(-i / 2.5))), Machine()), "leak")?.Tone);
        // One jump and then nothing.
        Assert.Equal(HealthTone.Ok, Of(Evaluate(new Window().SetHours(HealthMetric.OmnipotentMB, Hours(12, i => i < 6 ? 3000 : 6000)), Machine()), "leak")!.Tone);
        // Too little to matter: 40 MB an hour is 320 MB in 8 hours.
        Assert.Null(Of(Evaluate(new Window().SetHours(HealthMetric.OmnipotentMB, Hours(9, i => 4000 + 45 * i)), Machine()), "leak"));
        // Too short to say.
        Assert.DoesNotContain(Evaluate(new Window().SetHours(HealthMetric.OmnipotentMB, Hours(7, i => 4000 + 300 * i)), Machine()), f => f.Kind == "leak" && f.Tone != HealthTone.Ok);
    }

    [Fact]
    public void Leak_SlowOnesAreFoundOverADay()
    {
        var finding = Of(Evaluate(new Window().SetHours(HealthMetric.OmnipotentMB, Hours(30, i => 4000 + 45 * i)), Machine()), "leak")!;
        Assert.Contains("for 24 hours", finding.Title);
    }

    [Fact]
    public void Leak_OfHandlesIsItsOwnIncident()
    {
        var finding = Of(Evaluate(new Window().SetHours(HealthMetric.OmnipotentHandles, Hours(10, i => 5000 + 2900 * i)), Machine()), "leak", "handles")!;
        Assert.Equal("Omnipotent has been opening 2,900 more handles an hour than it closes for 8 hours", finding.Title);
    }

    // ───────────────────────── waiting ─────────────────────────

    [Fact]
    public void Pool_IsOnlyToBlameWhenTheProcessorHasRoom()
    {
        // From 75% on the processor may well be what they wait for.
        Assert.Null(Of(Evaluate(new Window().Set(HealthMetric.PoolWaiting, 900).Set(HealthMetric.Cpu, 76), Machine()), "pool"));
        Assert.NotNull(Of(Evaluate(new Window().Set(HealthMetric.PoolWaiting, 900).Set(HealthMetric.Cpu, 74), Machine()), "pool"));
        var stuck = Of(Evaluate(new Window().Set(HealthMetric.PoolWaiting, 1240).Set(HealthMetric.Cpu, 34).Set(HealthMetric.PoolThreads, 64), Machine()), "pool")!;
        Assert.Equal("Omnipotent's workers are all stuck waiting, with 1,240 jobs behind them", stuck.Title);
        Assert.Contains("all 64 workers", stuck.Detail);
    }

    [Fact]
    public void Stall_TellsAFrozenServerFromAFrozenOmnipotent()
    {
        var now = Machine(Program("Blender", 88));
        var server = Of(Evaluate(new Window().Set(HealthMetric.StallMs, 14_200).Set(HealthMetric.Cpu, 98).Set(HealthMetric.GcPausePct, 2), now), "stall")!;
        Assert.Equal("Everything on the server froze for 14 seconds", server.Title);
        Assert.Contains("Blender (88%)", server.Detail);
        Assert.Contains("Requests to the busiest disk took 700 ms each at the time.", Of(Evaluate(new Window().Set(HealthMetric.StallMs, 14_200).Set(HealthMetric.DiskLatencyMs, 700), now), "stall")!.Detail);
        Assert.Equal(Now, server.HappenedMs);
        // 14 of the 19 seconds since the last reading went to garbage collection.
        var collecting = Of(Evaluate(new Window().Set(HealthMetric.StallMs, 14_200).Set(HealthMetric.Cpu, 98).Set(HealthMetric.GcPausePct, 73), now), "stall")!;
        Assert.Equal("Omnipotent froze for 14 seconds to collect garbage", collecting.Title);
        Assert.Null(Of(Evaluate(new Window().Set(HealthMetric.StallMs, 9_000), now), "stall"));
    }

    // ───────────────────────── events ─────────────────────────

    [Fact]
    public void Events_OfTheLastDayOnly_TheBlueScreenFirst()
    {
        const long hour = 3_600_000;
        var hardware = new HardwareReport
        {
            Events =
            [
                new MachineEvent { AtMs = Now - hour, Kind = "shutdown", Severity = HealthTone.Crit, Title = "The server went down without shutting down" },
                new MachineEvent { AtMs = Now - hour + 30_000, Kind = "bluescreen", Severity = HealthTone.Crit, Title = "Windows crashed", Detail = "Memory was damaged." },
                new MachineEvent { AtMs = Now - 2 * hour, Kind = "disk", Title = "Windows could not read from a disk", About = "WD Blue (D:)", Count = 14 },
                new MachineEvent { AtMs = Now - 3 * hour, Kind = "hardware", Title = "The memory corrected an error" },
                new MachineEvent { AtMs = Now - 30 * hour, Kind = "shutdown", Title = "Too long ago" },
                // Off for longer than a day, and back an hour ago.
                new MachineEvent { AtMs = Now - 31 * hour, BackMs = Now - hour, Kind = "bluescreen", Severity = HealthTone.Crit, Title = "Windows crashed long ago" },
            ],
        };
        var found = Evaluate(new Window(), Machine(), hardware);
        Assert.Equal(new[] { "Windows crashed long ago", "Windows crashed", "The memory corrected an error", "Windows could not read from a disk", "The server went down without shutting down" }, found.Select(f => f.Title));
        Assert.Equal(new[] { "shutdown", "shutdown", "hardware-error", "hardware-error", "shutdown" }, found.Select(f => f.Kind));
        Assert.Equal((Now - 31 * hour, Now - hour), (found[0].HappenedMs, found[0].OverMs));
        Assert.Equal("Windows wrote it down 14 times that day.", found[3].Detail);
        Assert.All(found, f => Assert.NotNull(f.HappenedMs));
        // Which disk it was, so that another one with the same error is another matter.
        Assert.Equal(new[] { "", "", "", "WD Blue (D:)", "" }, found.Select(f => f.Subject));
    }

    [Theory]
    [InlineData("shutdown", "crit", "shutdown", "crit", true)]
    [InlineData("hardware", "warn", "hardware-error", "warn", false)]
    [InlineData("hardware", "crit", "hardware-error", "crit", true)]
    [InlineData("disk", "warn", "hardware-error", "warn", false)]
    [InlineData("disk", "crit", "hardware-error", "crit", true)]
    [InlineData("memory", "crit", "out-of-memory", "crit", true)]
    [InlineData("omnipotent-crash", "crit", "omnipotent-crash", "warn", false)]
    public void Events_KlivesHearsOfWhatIsSerious(string ofEvent, string severity, string kind, string tone, bool urgent)
    {
        var hardware = new HardwareReport { Events = [new MachineEvent { AtMs = Now - 60_000, Kind = ofEvent, Severity = severity, Title = "It happened", Detail = "It was drive D:", About = "D:", Count = 2 }] };
        var finding = Assert.Single(Evaluate(new Window(), Machine(), hardware));
        Assert.Equal((kind, tone, urgent), (finding.Kind, finding.Tone, finding.Urgent));
        Assert.Equal(kind == "hardware-error" ? "D:" : "", finding.Subject);
        Assert.Equal("It was drive D:. Windows wrote it down twice that day.", finding.Detail);
        Assert.NotNull(finding.Advice);
    }

    // ───────────────────────── the verdict ─────────────────────────

    private static HealthVerdict Verdict(double cpu, List<Incident> lately, params Consumer[] consumers)
    {
        var now = Machine(consumers);
        now.Cpu.Avg5mPct = cpu;
        now.Memory.UsedPct = 63;
        now.Lately = lately;
        return HealthVerdicts.For(now, TimeSpan.FromHours(5));
    }

    private static Incident Over(string kind, string title, int startedMinutesAgo, int endedMinutesAgo, string severity = HealthTone.Warn, double? peak = null, string detail = "") => new()
    {
        Kind = kind, Title = title, Severity = severity, Peak = peak, Detail = detail, StartedMs = Now - startedMinutesAgo * 60_000L, EndedMs = Now - endedMinutesAgo * 60_000L,
    };

    [Theory]
    [InlineData("service:OmniscienceV3", "OmniscienceV3", 12, "Busy but healthy, shared by many, led by OmniscienceV3")]
    [InlineData("service:OmniscienceV3", "OmniscienceV3", 45, "Busy but healthy, mostly OmniscienceV3")]
    [InlineData("runtime:unassigned", "Omnipotent, unassigned", 45, "Busy but healthy, mostly Omnipotent work that could not be put to a service")]
    public void Verdict_MostlySomeone_OnlyWhenItIsHalfOfIt(string key, string name, double pct, string title) =>
        Assert.Equal(title, Verdict(83, [], User(key.Split(':')[0], key, name, pct)).Title);

    [Fact]
    public void Verdict_ServerThatKeepsFreezing_IsNotHealthy()
    {
        var often = Verdict(43, [Over("stall", HealthRules.FrozeAgain("Everything on the server froze for 35 seconds", 7), 25, 4, peak: 35), Over("stall", HealthRules.FrozeAgain("Everything on the server froze for 20 seconds", 5), 55, 34, peak: 20)]);
        Assert.Equal((HealthTone.Warn, "The server froze 12 times in the last hour"), (often.Tone, often.Title));
        Assert.Equal("The longest took 35 seconds, and the last was 4 minutes ago. Processor 43%, memory 63%.", often.Detail);
        Assert.Equal("Omnipotent froze for 14 seconds, 20 minutes ago", Verdict(43, [Over("stall", "Omnipotent froze for 14 seconds to collect garbage", 20, 20, peak: 14)]).Title);
        // One incident can go on for longer than the hour it is remembered for.
        Assert.Equal("The server froze 40 times in the last 4 hours", Verdict(43, [Over("stall", HealthRules.FrozeAgain("Everything on the server froze for 35 seconds", 40), 185, 4, peak: 35)]).Title);
    }

    [Fact]
    public void Verdict_WhatHappenedLately_TheMostSeriousFirst()
    {
        var verdict = Verdict(43,
        [
            Over("stall", "Omnipotent froze for 14 seconds to collect garbage", 20, 20, peak: 14),
            Over("omnipotent-crash", "Omnipotent crashed", 200, 200),
            Over("shutdown", "Windows crashed with a blue screen", 300, 296, HealthTone.Crit, detail: "It was back after 4 minutes."),
        ]);
        Assert.Equal((HealthTone.Crit, "The server went down without warning 5 hours ago"), (verdict.Tone, verdict.Title));
        Assert.Equal("Windows crashed with a blue screen. It was back after 4 minutes. Omnipotent froze for 14 seconds, 20 minutes ago. Omnipotent crashed 3 hours ago. Processor 43%, memory 63%.", verdict.Detail);
        Assert.Equal("A disk has a part that can no longer be read, reported 2 hours ago", Verdict(43, [Over("hardware-error", "A disk has a part that can no longer be read", 120, 120, HealthTone.Crit)]).Title);
        // Five days of the same error, the last time just now.
        Assert.Equal("A disk has a part that can no longer be read, reported 20 minutes ago", Verdict(43, [Over("hardware-error", "A disk has a part that can no longer be read", 7200, 20, HealthTone.Crit)]).Title);
        Assert.Equal("Windows ran out of memory twice in the last day", Verdict(43, [Over("out-of-memory", "Windows ran out of memory to give to programs", 120, 120, HealthTone.Crit), Over("out-of-memory", "Windows ran out of memory to give to programs", 800, 800, HealthTone.Crit)]).Title);
    }

    [Fact]
    public void Verdict_WhatIsOpenComesBeforeWhatIsOver_AndAFigureCanBeUnknown()
    {
        var now = Machine();
        now.Lately = [Over("shutdown", "The server stopped", 300, 296, HealthTone.Crit)];
        now.Open = [new Incident { Kind = "disk-space", Title = "C: is almost full", Detail = "That is 3% of the drive." }];
        var open = HealthVerdicts.For(now, TimeSpan.FromHours(5));
        Assert.Equal((HealthTone.Warn, "C: is almost full", "That is 3% of the drive."), (open.Tone, open.Title, open.Detail));
        Assert.Equal("Processor not known, memory 63%.", Verdict(double.NaN, []).Detail);
    }

    // ───────────────────────── words ─────────────────────────

    [Theory]
    [InlineData("The processor has been full for 5 minutes, mostly KliveAPI", "cpu", 5, false, "The processor has been full for 5 minutes, mostly KliveAPI")]
    [InlineData("The processor has been full for 5 minutes, mostly KliveAPI", "cpu", 130, false, "The processor has been full for 2 hours, mostly KliveAPI")]
    [InlineData("The processor has been full for 5 minutes, mostly KliveAPI", "cpu", 42, true, "The processor was full for 42 minutes, mostly KliveAPI")]
    [InlineData("Memory and page file together have been 94% taken for 3 minutes", "commit", 9, true, "Memory and page file together were 94% taken for 9 minutes")]
    [InlineData("C: is almost full: 8 GB of 476 GB left", "disk-space", 9000, true, "C: was almost full: 8 GB of 476 GB left")]
    [InlineData("C: will be full in about 3 days", "disk-space", 9000, true, "C: was going to be full in about 3 days")]
    [InlineData("Omnipotent's workers are all stuck waiting, with 300 jobs behind them", "pool", 5, true, "Omnipotent's workers were all stuck waiting, with 300 jobs behind them")]
    public void Titles_SayHowLongItReallyLastedAndWhetherItIsOver(string title, string kind, int minutes, bool over, string expected) =>
        Assert.Equal(expected, HealthRules.Reword(title, kind, HealthTone.Warn, TimeSpan.FromMinutes(minutes), over));
}
