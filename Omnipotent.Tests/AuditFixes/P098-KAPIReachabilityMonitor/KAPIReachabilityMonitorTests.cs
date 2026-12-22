using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;
using Omnipotent.Logging;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KAPIReachabilityMonitor;

namespace Omnipotent.Tests.AuditFixes.P098KAPIReachabilityMonitor
{
    public class KAPIReachabilityMonitorTests
    {
        private static readonly DateTime March = new(2026, 3, 10, 9, 0, 0, DateTimeKind.Local);
        private static readonly DateTime June = new(2026, 6, 10, 9, 0, 0, DateTimeKind.Local);

        [Fact]
        public void AnOldButtonDoesNotClearALaterChange()
        {
            var state = new ReachabilityState { LastKnownPublicIP = "1.1.1.1" };
            string marchButton = state.RecordChange("2.2.2.2", March).GetButtonId();
            Assert.True(state.TryResolve(marchButton, out _));

            PendingIpChange june = state.RecordChange("3.3.3.3", June);
            Assert.False(state.TryResolve(marchButton, out PendingIpChange stillPending));
            Assert.Same(june, stillPending);
            Assert.Same(june, state.PendingChange);

            Assert.True(state.TryResolve(june.GetButtonId(), out stillPending));
            Assert.Null(stillPending);
            Assert.Null(state.PendingChange);
        }

        [Fact]
        public void AButtonForTheSameIpsAtAnotherTimeIsAnotherButton()
        {
            var state = new ReachabilityState { LastKnownPublicIP = "1.1.1.1" };
            string first = state.RecordChange("2.2.2.2", March).GetButtonId();
            state.TryResolve(first, out _);
            state.LastKnownPublicIP = "1.1.1.1";
            state.RecordChange("2.2.2.2", June);

            Assert.False(state.TryResolve(first, out _));
            Assert.NotNull(state.PendingChange);
        }

        [Fact]
        public void AChangeThatMovesOnWhileUnresolvedKeepsTheOldIpAndRetiresTheEarlierButton()
        {
            var state = new ReachabilityState { LastKnownPublicIP = "1.1.1.1" };
            string first = state.RecordChange("2.2.2.2", March).GetButtonId();
            PendingIpChange second = state.RecordChange("3.3.3.3", March.AddHours(1));

            Assert.Equal("1.1.1.1", second.OldIP);
            Assert.Equal("3.3.3.3", second.NewIP);
            Assert.Equal("3.3.3.3", state.LastKnownPublicIP);
            Assert.Equal(DateTime.MinValue, second.LastNotifiedAt);
            Assert.False(state.TryResolve(first, out _));
            Assert.True(state.TryResolve(second.GetButtonId(), out _));
        }

        [Fact]
        public void TheOldFixedButtonIdClearsNothing()
        {
            var state = new ReachabilityState { LastKnownPublicIP = "1.1.1.1" };
            Assert.False(state.TryResolve(KAPIReachabilityMonitor.ResolvedButtonId, out PendingIpChange stillPending));
            Assert.Null(stillPending);

            state.RecordChange("2.2.2.2", June);
            Assert.False(state.TryResolve(KAPIReachabilityMonitor.ResolvedButtonId, out _));
            Assert.NotNull(state.PendingChange);
        }

        [Fact]
        public void AButtonSentBeforeARestartStillResolvesItsChange()
        {
            var state = new ReachabilityState { LastKnownPublicIP = "1.1.1.1" };
            string button = state.RecordChange("2001:0db8:85a3:0000:0000:8a2e:0370:7334", DateTime.Now).GetButtonId();
            Assert.StartsWith(KAPIReachabilityMonitor.ResolvedButtonId, button);
            Assert.True(button.Length <= 100, "Discord allows 100 characters in a button ID");

            var reloaded = JsonConvert.DeserializeObject<ReachabilityState>(JsonConvert.SerializeObject(state))!;
            Assert.True(reloaded.TryResolve(button, out _));
        }

        [Fact]
        public async Task ARestartEndsTheOldCheckLoop()
        {
            var probe = new LoopProbe();
            probe.ReplaceDataManager(ManagerWithLoggerOnly());
            probe.ServiceStart();
            Assert.True(SpinWait.SpinUntil(() => probe.Loops.Count == 1, TimeSpan.FromSeconds(10)));

            Assert.True(await probe.RestartService());
            Assert.True(SpinWait.SpinUntil(() => probe.Loops.Count == 2, TimeSpan.FromSeconds(10)));

            // The interval is an hour, so the old loop can only end by being told to.
            await probe.Loops[0].WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(probe.Loops[1].IsCompleted);

            await probe.TerminateService();
            await probe.Loops[1].WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(2, probe.Checks);
        }

        private sealed class LoopProbe : KAPIReachabilityMonitor
        {
            public readonly List<Task> Loops = new();
            public int Checks;

            protected override void ServiceMain() => Loops.Add(RunChecksAsync(() =>
            {
                Interlocked.Increment(ref Checks);
                return Task.CompletedTask;
            }, TimeSpan.FromHours(1), cancellationToken.Token));
        }

        // The real constructor boots the whole platform; stopping and starting only needs a logger.
        private static OmniServiceManager ManagerWithLoggerOnly()
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var logger = new OmniLogging();
            typeof(OmniService).GetField("ServiceActive", hidden)!.SetValue(logger, true);
            var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            typeof(OmniServiceManager).GetField("logger", hidden)!.SetValue(manager, logger);
            return manager;
        }
    }
}
