using System.Runtime.InteropServices;
using Omnipotent.Service_Manager;

namespace Omnipotent.Tests.ServerHealth
{
    /// <summary>
    /// The meter is one per process and other tests run beside these, so every test uses service names of its own
    /// and compares the meter with the cycle counter of the thread that did the work, never with the clock.
    /// </summary>
    public sealed class WorkMeterTests
    {
        private static int unique;
        private static string Name(string label) => $"Meter test {Interlocked.Increment(ref unique)} {label}";

        private static double sink;
        private static void Burn(int rounds)
        {
            double value = 1;
            for (int i = 0; i < rounds * 100_000; i++) value += Math.Sqrt(i + value);
            Volatile.Write(ref sink, value);
        }

        [DllImport("kernel32.dll")]
        private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);
        private static long ThreadCycles() { QueryThreadCycleTime(new IntPtr(-2), out ulong cycles); return (long)cycles; }

        private static WorkMeter.Reading Read(string service, string? activity = null) =>
            WorkMeter.Read(out _, out _).Single(reading => reading.Tag.Service == service && reading.Tag.Activity == activity);

        [Fact]
        public void TheSameServiceAndActivity_IsAlwaysTheSameTag()
        {
            string service = Name("interned");
            Assert.Same(WorkMeter.TagFor(service, "GET /a"), WorkMeter.TagFor(service, "GET /a"));
            Assert.NotSame(WorkMeter.TagFor(service, "GET /a"), WorkMeter.TagFor(service));
            Assert.Same(WorkMeter.TagFor(service), WorkMeter.TagFor(service, "  "));
            Assert.Equal("Unnamed service", WorkMeter.TagFor(null).Service);
        }

        [Fact]
        public async Task WorkSharingTheThreadPool_IsChargedToWhoeverStartedIt()
        {
            string[] services = [Name("one"), Name("two"), Name("four")];
            int[] weights = [1, 2, 4];
            long[] spent = new long[3];

            await Task.WhenAll(Enumerable.Range(0, 3).Select(which => WorkMeter.RunAsync(WorkMeter.TagFor(services[which]), async () =>
            {
                for (int round = 0; round < 40; round++)
                {
                    long before = ThreadCycles();
                    Burn(weights[which]);
                    Interlocked.Add(ref spent[which], ThreadCycles() - before);
                    await Task.Yield();
                }
            })));

            for (int which = 0; which < 3; which++)
            {
                long charged = Read(services[which]).Cycles;
                Assert.True(charged >= spent[which] * 0.98, $"{services[which]}: charged {charged:N0} of {spent[which]:N0} cycles");
                // The awaits between the rounds are its work too, and they are small beside the burning.
                Assert.True(charged <= spent[which] * 1.3, $"{services[which]}: charged {charged:N0} for {spent[which]:N0} cycles");
            }
        }

        [Fact]
        public void AThreadThatNeverSwitches_ShowsWhileItIsStillWorking()
        {
            string service = Name("own thread");
            using var working = new ManualResetEventSlim();
            using var stop = new ManualResetEventSlim();
            var thread = new Thread(() =>
            {
                WorkMeter.Enter(WorkMeter.TagFor(service));
                Burn(2);
                working.Set();
                while (!stop.IsSet) Burn(1);
            }) { IsBackground = true };
            thread.Start();
            Assert.True(working.Wait(TimeSpan.FromSeconds(60)));

            long first = Read(service).Cycles;
            Assert.True(first > 0);
            Assert.True(SpinWait.SpinUntil(() => Read(service).Cycles > first, TimeSpan.FromSeconds(60)), "the total did not rise while the thread was working");
            stop.Set();
            Assert.True(thread.Join(TimeSpan.FromSeconds(60)));
        }

        [Fact]
        public void WorkOfAThreadThatHasEnded_IsKept()
        {
            string service = Name("ended thread");
            long spent = 0;
            for (int i = 0; i < 5; i++)
            {
                var thread = new Thread(() =>
                {
                    WorkMeter.Enter(WorkMeter.TagFor(service));
                    long before = ThreadCycles();
                    Burn(2);
                    spent += ThreadCycles() - before;
                });
                thread.Start();
                thread.Join();
            }
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); GC.WaitForPendingFinalizers();
            long after = Read(service).Cycles;
            Assert.True(after >= spent * 0.98, $"{after:N0} of {spent:N0} cycles");
            // Retiring a thread must not count it a second time.
            Assert.Equal(after, Read(service).Cycles);
        }

        [Fact]
        public void ThreadsThatEndWhileNobodyReads_AreLetGoOf_AndTheirWorkIsKept()
        {
            string service = Name("nobody reads");
            long spent = 0;
            int most = 0;
            for (int i = 0; i < 1000; i++)
            {
                var thread = new Thread(() =>
                {
                    WorkMeter.Enter(WorkMeter.TagFor(service));
                    long before = ThreadCycles();
                    if (i % 10 == 0) Burn(1);
                    spent += ThreadCycles() - before;
                });
                thread.Start();
                thread.Join();
                // That a thread has ended shows once it is collected.
                if (i % 50 == 0) { GC.Collect(); GC.WaitForPendingFinalizers(); }
                most = Math.Max(most, WorkMeter.ThreadsHeld);
            }
            Assert.True(most < 700, $"handles to {most} threads were held at once");
            long charged = Read(service).Cycles;
            Assert.True(charged >= spent * 0.98, $"{charged:N0} of {spent:N0} cycles");
        }

        [Fact]
        public async Task AllocatedMemory_IsChargedToo()
        {
            string service = Name("allocations");
            const int blocks = 200, size = 100_000;
            await WorkMeter.RunAsync(WorkMeter.TagFor(service), async () =>
            {
                for (int i = 0; i < blocks; i++)
                {
                    GC.KeepAlive(new byte[size]);
                    if (i % 20 == 0) await Task.Yield();
                }
            });
            await Task.Yield();
            long bytes = Read(service).Bytes;
            Assert.InRange(bytes, (long)blocks * size, (long)(blocks * size * 1.2));
        }

        [Fact]
        public async Task AnActivity_EndsWithTheMethodThatNamedIt()
        {
            string service = Name("activities");
            await WorkMeter.RunAsync(WorkMeter.TagFor(service), async () =>
            {
                await Job();
                Assert.Null(WorkMeter.Current!.Activity);
                Burn(1);
            });
            Assert.True(Read(service, "a job").Cycles > 0);
            Assert.True(Read(service).Cycles > 0);

            static async Task Job()
            {
                WorkMeter.EnterActivity("a job");
                await Task.Yield();
                Assert.Equal("a job", WorkMeter.Current!.Activity);
                Burn(1);
            }
        }

        [Fact]
        public void NamingAnActivity_WithNoServiceBehindIt_DoesNothing()
        {
            WorkTag? named = WorkMeter.TagFor("not looked at yet");
            var thread = new Thread(() =>
            {
                WorkMeter.Enter(null);
                WorkMeter.EnterActivity("nobody's job");
                named = WorkMeter.Current;
            });
            thread.Start();
            thread.Join();
            Assert.Null(named);
        }

        [Fact]
        public void WorkStartedWithTheFlowSuppressed_KeepsItsServiceWhenCarried()
        {
            string service = Name("carried");
            // On a thread of its own, so that the suppressed flow cannot reach the test runner.
            var results = new string?[2];
            var thread = new Thread(() =>
            {
                WorkMeter.Enter(WorkMeter.TagFor(service));
                Task<string?> carried, dropped;
                using (ExecutionContext.SuppressFlow())
                {
                    carried = Task.Run(WorkMeter.Carry(() => WorkMeter.Current?.Service));
                    dropped = Task.Run(() => WorkMeter.Current?.Service);
                }
                results[0] = carried.Result;
                results[1] = dropped.Result;
            });
            thread.Start();
            thread.Join();
            Assert.Equal(service, results[0]);
            Assert.Null(results[1]);
        }

        [Fact]
        public async Task TimersAndNewThreads_BelongToTheServiceThatStartedThem()
        {
            string service = Name("timers and threads");
            string? fromTimer = null, fromThread = null;
            await WorkMeter.RunAsync(WorkMeter.TagFor(service), async () =>
            {
                var fired = new TaskCompletionSource();
                using var timer = new Timer(_ => { fromTimer = WorkMeter.Current?.Service; fired.TrySetResult(); }, null, 1, Timeout.Infinite);
                await fired.Task;
                var thread = new Thread(() => fromThread = WorkMeter.Current?.Service);
                thread.Start();
                thread.Join();
            });
            Assert.Equal(service, fromTimer);
            Assert.Equal(service, fromThread);
        }

        [Fact]
        public async Task ManyThreadsReadingAndSwitching_NeverLoseOrInventWork()
        {
            string service = Name("race");
            long spent = 0;
            using var stop = new CancellationTokenSource();
            var reader = Task.Run(() => { while (!stop.IsCancellationRequested) WorkMeter.Read(out _, out _); });
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => WorkMeter.RunAsync(WorkMeter.TagFor(service), async () =>
            {
                for (int i = 0; i < 300; i++)
                {
                    long before = ThreadCycles();
                    Burn(1);
                    Interlocked.Add(ref spent, ThreadCycles() - before);
                    await Task.Yield();
                }
            })));
            stop.Cancel();
            await reader;
            long charged = Read(service).Cycles;
            Assert.InRange(charged, (long)(spent * 0.98), (long)(spent * 1.3));
        }

        [Fact]
        public async Task Exceptions_AreCountedForTheServiceThatThrewThem()
        {
            WorkMeter.CountExceptions();
            string service = Name("exceptions");
            await WorkMeter.RunAsync(WorkMeter.TagFor(service), () =>
            {
                for (int i = 0; i < 7; i++) { try { throw new InvalidOperationException("expected by the test"); } catch (InvalidOperationException) { } }
                return Task.CompletedTask;
            });
            Assert.Equal(7, Read(service).Exceptions);
        }

        [Fact]
        public async Task AnExceptionOnItsWayUpThroughManyAwaits_CountsOnce()
        {
            WorkMeter.CountExceptions();
            string service = Name("deep exceptions");
            // On the pool, where nothing sends the awaits below to another thread as the test runner's context would.
            await Task.Run(() => WorkMeter.RunAsync(WorkMeter.TagFor(service), async () =>
            {
                for (int i = 0; i < 50; i++) { try { await Fail(8); } catch (InvalidOperationException) { } }
            }));
            // Each is thrown again nine times on its way up. One that moved to another thread meanwhile may count twice.
            Assert.InRange(Read(service).Exceptions, 50, 60);

            static async Task Fail(int deeper)
            {
                if (deeper > 0) { await Fail(deeper - 1); return; }
                await Task.Yield();
                throw new InvalidOperationException("expected by the test");
            }
        }
    }
}
