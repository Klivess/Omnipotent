using System.Collections.Concurrent;
using Omnipotent.Service_Manager;

namespace Omnipotent.Tests.AuditFixes.P025_Core
{
    // The TimeManager here has no service manager, so its file writes and logs fail quietly;
    // these tests cover the in-memory scheduling only.
    public class TimeManagerSchedulingTests
    {
        private sealed class FakeOwner : OmniService
        {
            public readonly ConcurrentQueue<TimeManager.ScheduledTask> Received = new();
            public FakeOwner(string serviceName) { name = serviceName; }
            public void Handle(object? sender, TimeManager.ScheduledTask task) => Received.Enqueue(task);
        }

        // Shaped like OmniscienceScheduler / KliveRAGScheduler: the handler's target holds its service.
        private sealed class FakeScheduler
        {
            private readonly FakeOwner service;
            public readonly ConcurrentQueue<TimeManager.ScheduledTask> Received = new();
            public FakeScheduler(FakeOwner service) { this.service = service; }
            public void Handle(object? sender, TimeManager.ScheduledTask task) => Received.Enqueue(task);
        }

        private static async Task WaitUntil(Func<bool> condition, int timeoutMs = 5000)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!condition() && sw.ElapsedMilliseconds < timeoutMs) await Task.Delay(20);
        }

        private static TimeManager.ScheduledTask DiskTask(string name, string agent, DateTime due) => new()
        {
            taskName = name,
            agentName = agent,
            dateTimeDue = due,
            dateTimeSet = due.AddDays(-1),
            randomidentifier = Guid.NewGuid().ToString("N"),
            timeID = "1",
        };

        [Fact]
        public void OwnerOf_FindsTheServiceBehindAHandler()
        {
            var owner = new FakeOwner("Alpha");
            var scheduler = new FakeScheduler(owner);
            Assert.Equal("Alpha", TimeManager.OwnerOf(new EventHandler<TimeManager.ScheduledTask>(owner.Handle)));
            Assert.Equal("Alpha", TimeManager.OwnerOf(new EventHandler<TimeManager.ScheduledTask>(scheduler.Handle)));
            Assert.Null(TimeManager.OwnerOf(new EventHandler<TimeManager.ScheduledTask>((_, _) => { })));
        }

        [Fact]
        public async Task DueTask_FiresOnceForItsSubscribedOwner()
        {
            var tm = new TimeManager();
            var owner = new FakeOwner("Alpha");
            tm.TaskDue += owner.Handle;
            tm.CreateNewScheduledTask(DateTime.Now.AddMilliseconds(200), "Nightly", "t", "Alpha");

            await WaitUntil(() => owner.Received.Count > 0);
            await Task.Delay(500);
            Assert.Single(owner.Received);
            Assert.DoesNotContain(tm.GetAllUpcomingTasks(), t => t.taskName == "Nightly");
        }

        [Fact]
        public async Task ReplacedTask_NeverFiresItsOldDueTime()
        {
            var tm = new TimeManager();
            var owner = new FakeOwner("Alpha");
            tm.TaskDue += owner.Handle;
            tm.CreateNewScheduledTask(DateTime.Now.AddMilliseconds(200), "Nightly", "t", "Alpha", reason: "old");
            tm.CreateNewScheduledTask(DateTime.Now.AddMilliseconds(900), "nightly", "t", "Alpha", reason: "new");

            await Task.Delay(600);
            Assert.Empty(owner.Received);
            await WaitUntil(() => owner.Received.Count > 0);
            await Task.Delay(300);
            var fired = Assert.Single(owner.Received);
            Assert.Equal("new", fired.reason);
        }

        [Fact]
        public async Task Prefire_FiresNowAndNotAgainAtTheDueTime()
        {
            var tm = new TimeManager();
            var owner = new FakeOwner("Alpha");
            tm.TaskDue += owner.Handle;
            tm.CreateNewScheduledTask(DateTime.Now.AddMilliseconds(600), "Nightly", "t", "Alpha");

            Assert.True(await tm.PrefireTask("NIGHTLY"));
            await WaitUntil(() => owner.Received.Count > 0);
            await Task.Delay(1000);
            var fired = Assert.Single(owner.Received);
            Assert.True(fired.prefired);
            Assert.False(await tm.PrefireTask("Nightly"));
            Assert.False(await tm.PrefireTask("NoSuchTask"));
        }

        [Fact]
        public async Task OverdueTask_IsHeldUntilItsOwnerSubscribes()
        {
            var tm = new TimeManager();
            var other = new FakeOwner("Beta");
            tm.TaskDue += other.Handle;
            tm.AddLoadedTask(DiskTask("Nightly", "Alpha", DateTime.Now.AddHours(-2)));

            await Task.Delay(500);
            Assert.Empty(other.Received);
            Assert.Contains(tm.GetAllUpcomingTasks(), t => t.taskName == "Nightly");

            var scheduler = new FakeScheduler(new FakeOwner("Alpha"));
            tm.TaskDue += scheduler.Handle;
            await WaitUntil(() => scheduler.Received.Count > 0);
            await Task.Delay(300);
            Assert.Single(scheduler.Received);
            Assert.DoesNotContain(tm.GetAllUpcomingTasks(), t => t.taskName == "Nightly");
        }

        [Fact]
        public async Task MissedRun_IsStillDeliveredWhenTheOwnerReplacedItFirst()
        {
            var tm = new TimeManager();
            // The service re-arms tomorrow's run before the disk load finishes...
            tm.CreateNewScheduledTask(DateTime.Now.AddDays(1), "Nightly", "t", "Alpha", reason: "tomorrow");
            // ...a future copy on disk is ignored, but last night's missed run is kept.
            tm.AddLoadedTask(DiskTask("Nightly", "Alpha", DateTime.Now.AddDays(2)));
            tm.AddLoadedTask(DiskTask("Nightly", "Alpha", DateTime.Now.AddHours(-3)));

            var owner = new FakeOwner("Alpha");
            tm.TaskDue += owner.Handle;
            await WaitUntil(() => owner.Received.Count > 0);
            await Task.Delay(300);
            var fired = Assert.Single(owner.Received);
            Assert.True(fired.dateTimeDue < DateTime.Now);
            var left = Assert.Single(tm.GetAllUpcomingTasks());
            Assert.Equal("tomorrow", left.reason);
        }

        [Fact]
        public void LoadingTheSameTaskTwice_AddsItOnce()
        {
            var tm = new TimeManager();
            var task = DiskTask("Weekly", "Alpha", DateTime.Now.AddDays(3));
            var copy = DiskTask("Weekly", "Alpha", task.dateTimeDue);
            copy.randomidentifier = task.randomidentifier;
            tm.AddLoadedTask(task);
            tm.AddLoadedTask(copy);
            Assert.Single(tm.GetAllUpcomingTasks());
        }
    }
}
