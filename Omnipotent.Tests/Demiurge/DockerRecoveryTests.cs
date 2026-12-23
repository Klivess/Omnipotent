using System.IO.Pipes;
using System.Text;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>Bringing Docker back: what is left alone, what is tried, in which order and how often. The
    /// computer and its clock are stand-ins, so an hours-long outage takes milliseconds.</summary>
    public sealed class DockerRecoveryTests
    {
        internal sealed class FakeHost : IDockerHost
        {
            public DateTime UtcNow { get; private set; } = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
            public DateTime BootedUtc { get; set; } = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            public readonly List<string> Did = new();
            public DockerEngineState Engine = DockerEngineState.Absent;
            public DockerProcesses Processes = DockerProcesses.None;
            public WslState Wsl = new(true, "ok", true, new[] { "docker-desktop" });
            public HashSet<string> Answering = new();
            /// <summary>Called with the number of starts so far, after each start.</summary>
            public Action<int>? Started;
            /// <summary>Called whenever time passes.</summary>
            public Action? Tick;
            public bool Installed = true;
            public string? State;
            public int Starts;
            public DockerHostFacts Facts = new("4.2.0", 19042, new WslState(true, "ok", true, Array.Empty<string>()), 100, 8, "", Array.Empty<string>(), true);

            public void Pass(TimeSpan time) => UtcNow += time;
            public async Task DelayAsync(TimeSpan time, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                UtcNow += time;
                Tick?.Invoke();
                await Task.Yield();
            }

            public Task<DockerEngineProbe> Look(CancellationToken ct = default) =>
                Task.FromResult(new DockerEngineProbe(Engine, Engine == DockerEngineState.Answering ? null : "it does not answer"));

            public string? FindDockerDesktop() => Installed ? "Docker Desktop.exe" : null;
            public Task<string?> InstallDockerAsync(CancellationToken ct) { Did.Add("install"); Installed = true; return Task.FromResult<string?>(null); }
            public DockerProcesses GetDockerProcesses() => Processes;
            public Task StartDockerAsync(string exe, CancellationToken ct)
            {
                Did.Add("start docker");
                Processes = new DockerProcesses(2, UtcNow);
                Started?.Invoke(++Starts);
                return Task.CompletedTask;
            }
            public Task StopDockerAsync(CancellationToken ct) { Did.Add("stop docker"); Processes = DockerProcesses.None; Engine = DockerEngineState.Absent; return Task.CompletedTask; }
            /// <summary>Called each time WSL is asked, which takes a minute on a loaded host.</summary>
            public Action? AskedWsl;
            public Task<WslState> GetWslAsync(CancellationToken ct) { AskedWsl?.Invoke(); return Task.FromResult(Wsl); }
            public Task<bool> DistroAnswersAsync(string distro, CancellationToken ct) => Task.FromResult(Answering.Contains(distro));
            public Task TerminateDistroAsync(string distro, CancellationToken ct) { Did.Add("end " + distro); return Task.CompletedTask; }
            public Task<bool> ShutDownWslAsync(CancellationToken ct) { Did.Add("shut down wsl"); return Task.FromResult(true); }
            public Task<string> RestartWslServiceAsync(CancellationToken ct) { Did.Add("restart wsl service"); return Task.FromResult(""); }
            public Task<string> RestartVirtualMachineServiceAsync(CancellationToken ct) { Did.Add("restart vm service"); return Task.FromResult(""); }
            public Task<string?> RepairWslPackageAsync(string wslStatus, CancellationToken ct) => Task.FromResult<string?>(null);
            public string? CapMemory() => null;
            public double? FreeMemoryGB() => 8;
            public Task<bool> ReleaseDockerMemoryAsync(CancellationToken ct) => Task.FromResult(true);
            public Task<DockerHostFacts> GetFactsAsync(string dockerExe, WslState wsl, CancellationToken ct) => Task.FromResult(Facts);
            public string? ReadState() => State;
            public void WriteState(string json) => State = json;
        }

        private static readonly TimeSpan Patient = TimeSpan.FromSeconds(30);

        private static Task<bool> Ensure(ContainerDependencyBootstrapper recovery, FakeHost host, CancellationToken ct = default) =>
            recovery.EnsureDaemonAsync(host.Look, ct, wait: Patient);

        /// <summary>Runs one due try after another, as the every-minute supervision does.</summary>
        private static async Task RunFor(ContainerDependencyBootstrapper recovery, FakeHost host, TimeSpan time)
        {
            DateTime until = host.UtcNow + time;
            while (host.UtcNow < until && !await Ensure(recovery, host)) host.Pass(TimeSpan.FromMinutes(1));
        }

        // The outage this was written for: a loaded engine that answers late was ended with every computer in it.
        [Fact]
        public async Task ABusyEngineIsWaitedForAndNotTouched()
        {
            var host = new FakeHost { Engine = DockerEngineState.Busy, Processes = new(3, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)) };
            DateTime from = host.UtcNow;
            host.Tick = () => { if (host.UtcNow - from > TimeSpan.FromMinutes(4)) host.Engine = DockerEngineState.Answering; };
            var recovery = new ContainerDependencyBootstrapper(null, host);

            Assert.True(await Ensure(recovery, host));

            Assert.Empty(host.Did);
            Assert.Equal("up", recovery.View.State);
            Assert.Null(recovery.View.DownSinceUtc);
        }

        [Theory]
        [InlineData(DockerEngineState.Busy, false, 5 * 60)]
        [InlineData(DockerEngineState.Busy, true, 15 * 60)]
        [InlineData(DockerEngineState.Failing, false, 90)]
        [InlineData(DockerEngineState.Absent, false, 45)]
        [InlineData(DockerEngineState.Absent, true, 15 * 60)]
        internal void HowLongAnEngineIsLeftAlone(DockerEngineState seen, bool computersAnswer, int seconds)
        {
            var since = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
            var old = new DockerProcesses(3, since.AddDays(-1));
            var trouble = new DockerTrouble(since) { ComputerAnsweredUtc = computersAnswer ? since : null }.Saw(seen, since);
            Assert.Equal(since.AddSeconds(seconds), ContainerDependencyBootstrapper.ActAfter(trouble, old, since, now: false));
            Assert.Equal(since, ContainerDependencyBootstrapper.ActAfter(trouble, old, since, now: true));
        }

        private static FakeHost LongRunning(DockerEngineState engine) =>
            new() { Engine = engine, Processes = new(3, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)) };

        [Theory]
        [InlineData(DockerEngineState.Failing)]
        [InlineData(DockerEngineState.Absent)]
        internal async Task OneOddLookDoesNotEndThePatienceWithABusyEngine(DockerEngineState odd)
        {
            var host = LongRunning(DockerEngineState.Busy);
            DateTime from = host.UtcNow;
            host.Tick = () =>
            {
                double minutes = (host.UtcNow - from).TotalMinutes;
                host.Engine = minutes >= 4.5 ? DockerEngineState.Answering : minutes is >= 3 and < 3.2 ? odd : DockerEngineState.Busy;
            };
            Assert.True(await Ensure(new ContainerDependencyBootstrapper(null, host), host));
            Assert.Empty(host.Did);
        }

        [Theory]
        [InlineData(1, true)]   // one round missed its limit
        [InlineData(5, false)]  // they are gone too
        public async Task WorkingComputersKeepDockerAliveThroughAMissedRound(int silentMinutes, bool spared)
        {
            var host = LongRunning(DockerEngineState.Failing);
            DateTime from = host.UtcNow;
            host.Tick = () => { if (host.UtcNow - from >= TimeSpan.FromMinutes(12)) host.Engine = DockerEngineState.Answering; };
            var recovery = new ContainerDependencyBootstrapper(null, host)
            {
                ComputersAnswer = _ => Task.FromResult(host.UtcNow - from is var t && (t < TimeSpan.FromMinutes(6) || t > TimeSpan.FromMinutes(6 + silentMinutes))),
            };
            Assert.True(await Ensure(recovery, host));
            Assert.Equal(spared, host.Did.Count == 0);
        }

        // Asking WSL takes up to a minute on a loaded host, long enough for a busy engine to be through.
        [Fact]
        public async Task AnEngineThatAnswersJustBeforeItWouldBeEndedIsLeftAlone()
        {
            var host = LongRunning(DockerEngineState.Failing);
            host.AskedWsl = () => host.Engine = DockerEngineState.Answering;
            var recovery = new ContainerDependencyBootstrapper(null, host);
            Assert.True(await Ensure(recovery, host));
            Assert.Empty(host.Did);
            Assert.Empty(recovery.View.Attempts);
        }

        // Windows starts Docker Desktop at sign-in, about when Omnipotent first looks for it.
        [Fact]
        public async Task ADockerThatStartsByItselfMeanwhileIsNotRestarted()
        {
            var host = new FakeHost { Wsl = new(false, "Timed out", false, Array.Empty<string>()) };
            host.AskedWsl = () => { host.Pass(TimeSpan.FromSeconds(40)); host.Processes = new(2, host.UtcNow); };
            host.Started = _ => host.Engine = DockerEngineState.Answering;
            Assert.True(await Ensure(new ContainerDependencyBootstrapper(null, host), host));
            Assert.Equal(new[] { "start docker" }, host.Did);
        }

        // An agent's lucky check used to end the outage under a repair that was still going on. The next caller
        // was then told Docker was fine, and a relapse got the same too-weak repair again.
        [Fact]
        public async Task ACallerThatSeesDockerAnswerDoesNotConfuseTheRepairUnderWay()
        {
            var host = new FakeHost();
            var recovery = new ContainerDependencyBootstrapper(null, host);
            Task<DockerEngineProbe> SeesItAnswer(CancellationToken _) => Task.FromResult(DockerEngineProbe.Up);
            string? during = null;
            bool told = true;
            host.Started = _ =>
            {
                Assert.True(recovery.EnsureDaemonAsync(SeesItAnswer, wait: TimeSpan.Zero).Result);
                during = recovery.View.State;
                told = recovery.EnsureDaemonAsync(host.Look, wait: TimeSpan.Zero).Result;
                Assert.True(recovery.EnsureDaemonAsync(SeesItAnswer, wait: TimeSpan.Zero).Result);
            };
            Assert.True(await Ensure(recovery, host));
            Assert.Equal("repairing", during);
            Assert.False(told); // it was down again by then
            Assert.True(Assert.Single(recovery.View.Attempts).Worked);

            host.Pass(TimeSpan.FromMinutes(5));
            host.Did.Clear();
            host.Started = _ => host.Engine = DockerEngineState.Answering;
            Assert.True(await Ensure(recovery, host));
            Assert.Contains("stop docker", host.Did); // stronger than the first
        }

        [Fact]
        public async Task AnEngineSomeoneSawAnswerGetsItsWholePatienceAgain()
        {
            var host = LongRunning(DockerEngineState.Busy);
            DateTime from = host.UtcNow;
            ContainerDependencyBootstrapper recovery = null!;
            bool seen = false;
            host.Tick = () =>
            {
                if (seen || host.UtcNow - from < TimeSpan.FromMinutes(4)) return;
                seen = true;
                Assert.True(recovery.EnsureDaemonAsync(_ => Task.FromResult(DockerEngineProbe.Up), wait: TimeSpan.Zero).Result);
            };
            recovery = new ContainerDependencyBootstrapper(null, host);
            Assert.True(await Ensure(recovery, host));
            Assert.Empty(host.Did);
            Assert.True(host.UtcNow - from < TimeSpan.FromMinutes(5));
        }

        [Fact]
        public async Task ADockerOnAnotherComputerIsNotRepairedHere()
        {
            var host = new FakeHost();
            Assert.Contains("another computer", await new ContainerDependencyBootstrapper(null, host).TryNowAsync(host.Look, dockerUri: "tcp://10.0.0.5:2375"));
            Assert.Empty(host.Did);
        }

        [Fact]
        public void ADockerThatIsStillStartingIsNotStartedOver()
        {
            var since = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
            var gone = new DockerTrouble(since).Saw(DockerEngineState.Absent, since);
            Assert.Equal(since.AddMinutes(-1) + ContainerDependencyBootstrapper.StartBudget,
                ContainerDependencyBootstrapper.ActAfter(gone, new DockerProcesses(3, since.AddMinutes(-1)), since, now: false));
            Assert.Equal(since, ContainerDependencyBootstrapper.ActAfter(gone, DockerProcesses.None, since, now: false));
        }

        [Fact]
        public async Task ADockerThatIsNotRunningIsStartedAtOnce()
        {
            var host = new FakeHost();
            DateTime from = host.UtcNow;
            host.Started = _ => host.Engine = DockerEngineState.Answering;
            var recovery = new ContainerDependencyBootstrapper(null, host);
            TimeSpan? outage = null;
            recovery.Recovered += (took, asked) => { outage = took; Assert.False(asked); };

            Assert.True(await Ensure(recovery, host));

            Assert.Equal(new[] { "start docker" }, host.Did);
            Assert.True(host.UtcNow - from < TimeSpan.FromSeconds(30));
            Assert.NotNull(outage);
            var attempt = Assert.Single(recovery.View.Attempts);
            Assert.True(attempt.Worked);
            Assert.Equal("Start Docker Desktop", attempt.What);
        }

        [Fact]
        public async Task EachFailedTryIsFollowedByAStrongerOneAndAPersonIsAskedOnce()
        {
            var host = new FakeHost { Engine = DockerEngineState.Failing, Processes = new(3, new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc)) };
            var notices = new List<string>();
            var recovery = new ContainerDependencyBootstrapper(null, host);
            bool discordIsUp = false;
            recovery.AttentionNeeded = text => { if (discordIsUp) notices.Add(text); else discordIsUp = true; return Task.FromResult(notices.Count > 0); };

            await RunFor(recovery, host, TimeSpan.FromHours(4));

            var tries = recovery.View.Attempts.Reverse().Select(a => a.What).ToList();
            Assert.Equal("Restart Docker Desktop", tries[0]);
            Assert.Equal("Restart Docker Desktop and WSL", tries[1]);
            Assert.All(tries.Skip(2), t => Assert.Equal("Restart Docker Desktop, WSL and its Windows services", t));
            Assert.Contains("restart vm service", host.Did);
            Assert.InRange(tries.Count, 6, 8); // tried on, but not all the time
            Assert.Single(notices);
            Assert.Contains("restart Windows", notices[0]); // the first was lost with Discord down, so it was sent again
            Assert.Contains("did not help", recovery.View.Cause);
            Assert.True(recovery.RestartRequired);
            Assert.Equal("needs-restart", recovery.View.State);
            Assert.NotNull(recovery.View.NextAttemptUtc);

            // It came back after all: said once more, because he had been asked for help.
            bool? asked = null;
            recovery.Recovered += (_, wasAsked) => asked = wasAsked;
            host.Engine = DockerEngineState.Answering;
            Assert.True(await Ensure(recovery, host));
            Assert.True(asked);
            Assert.False(recovery.RestartRequired);
            Assert.Equal("up", recovery.View.State);
        }

        [Fact]
        public async Task ARestartOfOmnipotentGoesOnWhereItWasAndOneOfWindowsBeginsAgain()
        {
            var host = new FakeHost();
            await RunFor(new ContainerDependencyBootstrapper(null, host), host, TimeSpan.FromMinutes(75));
            Assert.Contains("restart vm service", host.Did);

            host.Did.Clear();
            var second = new ContainerDependencyBootstrapper(null, host);
            Assert.False(await Ensure(second, host)); // still within the pause
            Assert.Empty(host.Did);
            Assert.NotEqual("up", second.View.State);
            host.Pass(TimeSpan.FromMinutes(2)); // and that pause was cut short, for an update may be the cure
            Assert.False(await Ensure(second, host));
            Assert.Contains("restart vm service", host.Did);

            host.Did.Clear();
            host.Processes = DockerProcesses.None;
            host.BootedUtc = host.UtcNow + TimeSpan.FromSeconds(1);
            host.Pass(TimeSpan.FromMinutes(1));
            host.Started = _ => host.Engine = DockerEngineState.Answering;
            var third = new ContainerDependencyBootstrapper(null, host);
            Assert.True(await Ensure(third, host));
            Assert.Equal(new[] { "start docker" }, host.Did);
        }

        [Fact]
        public async Task DockerFailingAgainSoonAfterARepairGetsAStrongerOne()
        {
            var host = new FakeHost();
            host.Started = _ => host.Engine = DockerEngineState.Answering;
            var recovery = new ContainerDependencyBootstrapper(null, host);
            Assert.True(await Ensure(recovery, host));
            host.Pass(TimeSpan.FromMinutes(5));
            host.Did.Clear();
            host.Engine = DockerEngineState.Failing;

            Assert.True(await Ensure(recovery, host));

            Assert.Contains("stop docker", host.Did);
            Assert.Equal("Restart Docker Desktop", recovery.View.Attempts[0].What);
        }

        [Fact]
        public async Task AHangingWslIsRestartedWithoutTryingWithoutItFirst()
        {
            var host = new FakeHost { Wsl = new(false, "Timed out", false, Array.Empty<string>()), Engine = DockerEngineState.Failing, Processes = new(1, null) };
            host.Started = _ => host.Engine = DockerEngineState.Answering;
            Assert.True(await Ensure(new ContainerDependencyBootstrapper(null, host), host));
            Assert.Equal(new[] { "stop docker", "shut down wsl", "restart wsl service", "start docker" }, host.Did);
        }

        // The listing alone can be late. Shutting WSL down then ended distros nobody had asked about.
        [Fact]
        public async Task ALateListingDoesNotEndOtherDistrosThatAnswer()
        {
            var host = LongRunning(DockerEngineState.Failing);
            host.Wsl = new(false, "Timed out", false, Array.Empty<string>());
            host.Answering.Add("work");
            int asked = 0;
            host.AskedWsl = () => { if (++asked == 2) host.Wsl = new(true, "ok", true, new[] { "docker-desktop", "work" }); };
            host.Started = _ => host.Engine = DockerEngineState.Answering;
            Assert.True(await Ensure(new ContainerDependencyBootstrapper(null, host), host));
            Assert.DoesNotContain("shut down wsl", host.Did);
            Assert.DoesNotContain("end work", host.Did);
            Assert.Contains("end docker-desktop", host.Did);
        }

        // On the live server a leftover distro named "wslfix" ran, and its mere presence kept the hung
        // machine underneath from ever being restarted.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AnotherDistroIsSparedOnlyWhileItAnswersAndOnlyAtFirst(bool answers)
        {
            var host = new FakeHost { Wsl = new(true, "ok", true, new[] { "docker-desktop", "wslfix" }), Engine = DockerEngineState.Failing, Processes = new(1, null) };
            if (answers) host.Answering.Add("wslfix");
            var perStart = new List<List<string>>();
            host.Started = _ => { perStart.Add(host.Did.ToList()); host.Did.Clear(); };
            await RunFor(new ContainerDependencyBootstrapper(null, host), host, TimeSpan.FromMinutes(60));

            Assert.DoesNotContain("shut down wsl", perStart[0]);
            Assert.Contains("end docker-desktop", perStart[0]);
            Assert.Equal(!answers, perStart[1].Contains("shut down wsl"));
            Assert.Contains("shut down wsl", perStart[2]);
        }

        [Fact]
        public async Task AnAgentThatGivesUpDoesNotLeaveDockerStopped()
        {
            var host = new FakeHost { Engine = DockerEngineState.Failing, Processes = new(1, null) };
            using var agent = new CancellationTokenSource();
            var started = new TaskCompletionSource();
            host.Started = _ => { host.Engine = DockerEngineState.Answering; started.TrySetResult(); };
            host.Tick = () => agent.Cancel();
            var recovery = new ContainerDependencyBootstrapper(null, host);
            try { await Ensure(recovery, host, agent.Token); } catch (OperationCanceledException) { }
            await started.Task.WaitAsync(Patient);
            for (int i = 0; i < 200 && recovery.InProgress; i++) await Task.Delay(10);
            Assert.Equal("up", recovery.View.State);
        }

        [Fact]
        public async Task TryNowSkipsThePauseAndNeverTouchesADockerThatAnswers()
        {
            var host = new FakeHost();
            var recovery = new ContainerDependencyBootstrapper(null, host);
            await RunFor(recovery, host, TimeSpan.FromMinutes(75));
            int starts = host.Starts;
            Assert.True(recovery.View.NextAttemptUtc > host.UtcNow);
            host.Started = _ => host.Engine = DockerEngineState.Answering;

            await recovery.TryNowAsync(host.Look);
            for (int i = 0; i < 500 && recovery.View.State != "up"; i++) await Task.Delay(10);
            Assert.Equal(starts + 1, host.Starts);
            Assert.Equal("up", recovery.View.State);

            host.Did.Clear();
            Assert.Contains("Docker answers", await recovery.TryNowAsync(host.Look));
            Assert.Empty(host.Did);
        }

        [Fact]
        public void TheReasonIsSaidInPlainWords()
        {
            var facts = new FakeHost().Facts;
            Assert.Null(ContainerDependencyBootstrapper.Explain(facts));
            Assert.Contains("almost full (1.4 GB free)", ContainerDependencyBootstrapper.Explain(facts with { FreeDiskGB = 1.42 }));
            Assert.Contains("out of memory", ContainerDependencyBootstrapper.Explain(facts with { FreeMemoryGB = 0.4 }));
            Assert.Contains("hanging", ContainerDependencyBootstrapper.Explain(facts with { Wsl = new(false, "Timed out after 20s.", false, Array.Empty<string>()) }));
            Assert.Contains("closes by itself", ContainerDependencyBootstrapper.Explain(facts with { DockerRunning = false }));
            Assert.Contains("virtual machine", ContainerDependencyBootstrapper.Explain(facts with { DockerLog = new[] { "wsl: exit 0x80370109 vmcompute timed out" } }));
        }

        [Fact]
        public void DockersLogIsReducedToItsLastComplaints()
        {
            string log = "[2026-12-23T18:54:26Z][com.docker.backend][I] cache << GET /containers/json\n" +
                "[2026-12-23T18:54:27Z][com.docker.backend][E] engine linux/wsl failed to run: starting WSL engine: context deadline exceeded\n" +
                "[2026-12-23T18:54:28Z][com.docker.backend][E] engine linux/wsl failed to run: starting WSL engine: context deadline exceeded\r\n";
            Assert.Equal("engine linux/wsl failed to run: starting WSL engine: context deadline exceeded", Assert.Single(WindowsDockerHost.DockerLogComplaints(log)));
        }

        // Docker.DotNet gives a pipe 100 ms by default. Several calls at once to an engine that takes them
        // one by one then failed as "The operation has timed out.", which read as an engine that is down.
        [Fact]
        public async Task CallsWaitTheirTurnAtABusyEngine()
        {
            if (!OperatingSystem.IsWindows()) return;
            string name = "docker_engine_test_" + Guid.NewGuid().ToString("N");
            string uri = "npipe://./pipe/" + name;
            Assert.False(DockerEngineConnection.IsListening(uri));
            Assert.Throws<DockerEngineAbsentException>(() => DockerEngineConnection.ThrowIfAbsent(uri));

            using var stop = new CancellationTokenSource();
            var first = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var serving = Task.Run(async () =>
            {
                var pipe = first;
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        await pipe.WaitForConnectionAsync(stop.Token);
                        await Task.Delay(300, stop.Token);
                        await pipe.ReadAsync(new byte[4096], stop.Token);
                        await pipe.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"), stop.Token);
                        pipe.WaitForPipeDrain();
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                    try { if (pipe.IsConnected) pipe.Disconnect(); } catch (IOException) { }
                }
                pipe.Dispose();
            });
            Assert.True(DockerEngineConnection.IsListening(uri));
            using var client = DockerEngineConnection.CreateClient(uri);
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.System.PingAsync())).WaitAsync(TimeSpan.FromSeconds(20));
            stop.Cancel();
            await serving;
        }
    }
}
