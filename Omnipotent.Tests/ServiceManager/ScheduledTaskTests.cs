using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Logging;
using Omnipotent.Service_Manager;

namespace Omnipotent.Tests.ServiceManager
{
    public class ScheduledTaskTests
    {
        #region GetTimespanRemaining

        [Fact]
        public void GetTimespanRemaining_FutureTask_ReturnsPositiveTimeSpan()
        {
            var task = new TimeManager.ScheduledTask
            {
                dateTimeDue = DateTime.Now.AddHours(1),
            };

            TimeSpan remaining = task.GetTimespanRemaining();
            Assert.True(remaining.TotalMinutes > 50);
        }

        [Fact]
        public void GetTimespanRemaining_PastTask_ReturnsZero()
        {
            var task = new TimeManager.ScheduledTask
            {
                dateTimeDue = DateTime.Now.AddHours(-1),
            };

            TimeSpan remaining = task.GetTimespanRemaining();
            Assert.Equal(TimeSpan.Zero, remaining);
        }

        [Fact]
        public void GetTimespanRemaining_TaskDueNow_ReturnsApproximatelyZero()
        {
            var task = new TimeManager.ScheduledTask
            {
                dateTimeDue = DateTime.Now,
            };

            TimeSpan remaining = task.GetTimespanRemaining();
            Assert.True(remaining.TotalSeconds < 1);
        }

        #endregion

        #region HasTaskTimePassed

        [Fact]
        public void HasTaskTimePassed_FutureTask_ReturnsFalse()
        {
            var task = new TimeManager.ScheduledTask
            {
                dateTimeDue = DateTime.Now.AddHours(1),
            };

            Assert.False(task.HasTaskTimePassed());
        }

        [Fact]
        public void HasTaskTimePassed_PastTask_ReturnsTrue()
        {
            var task = new TimeManager.ScheduledTask
            {
                dateTimeDue = DateTime.Now.AddHours(-1),
            };

            Assert.True(task.HasTaskTimePassed());
        }

        [Fact]
        public void HasTaskTimePassed_FarFuture_ReturnsFalse()
        {
            var task = new TimeManager.ScheduledTask
            {
                dateTimeDue = DateTime.Now.AddYears(1),
            };

            Assert.False(task.HasTaskTimePassed());
        }

        [Fact]
        public void HasTaskTimePassed_FarPast_ReturnsTrue()
        {
            var task = new TimeManager.ScheduledTask
            {
                dateTimeDue = DateTime.Now.AddYears(-1),
            };

            Assert.True(task.HasTaskTimePassed());
        }

        #endregion

        #region ScheduledTask Properties

        [Fact]
        public void ScheduledTask_SurvivesItsFileFormat()
        {
            // The scheduler keeps each task as JSON and reads it back after a restart.
            var task = new TimeManager.ScheduledTask
            {
                taskName = "Test Task",
                dateTimeDue = new DateTime(2030, 5, 6, 3, 30, 0, DateTimeKind.Local),
                dateTimeSet = new DateTime(2030, 5, 5, 3, 30, 1, DateTimeKind.Local),
                agentName = "TestAgent",
                topic = "Testing",
                reason = "Unit test",
                isImportant = true,
                timeID = "12345",
                randomidentifier = "abc",
                prefired = true,
                PassableData = new { Key = "Value" },
            };

            var read = JsonConvert.DeserializeObject<TimeManager.ScheduledTask>(JsonConvert.SerializeObject(task))!;

            Assert.Equal(task.taskName, read.taskName);
            Assert.Equal(task.dateTimeDue, read.dateTimeDue);
            Assert.Equal(task.dateTimeSet, read.dateTimeSet);
            Assert.Equal(task.agentName, read.agentName);
            Assert.Equal(task.topic, read.topic);
            Assert.Equal(task.reason, read.reason);
            Assert.True(read.isImportant);
            Assert.Equal(task.timeID, read.timeID);
            Assert.Equal(task.randomidentifier, read.randomidentifier);
            Assert.True(read.prefired);
            Assert.Equal("Value", JObject.FromObject(read.PassableData)["Key"]!.Value<string>());
        }

        #endregion

        #region TimeManager

        /// <summary>A running service that subscribed to due tasks, as the schedulers do.</summary>
        private sealed class Owner : OmniService
        {
            public readonly ConcurrentQueue<TimeManager.ScheduledTask> Received = new();
            public readonly ConcurrentQueue<DateTime> ReceivedAt = new();
            public Owner(string serviceName) { name = serviceName; serviceUptime = Stopwatch.StartNew(); }
            public void Handle(object? sender, TimeManager.ScheduledTask task)
            {
                ReceivedAt.Enqueue(DateTime.Now); // first, so a task that can be seen has its time
                Received.Enqueue(task);
            }
        }

        private static void MarkActive(OmniService service) =>
            typeof(OmniService).GetField("ServiceActive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, true);

        /// <summary>
        /// A TimeManager with a real file handler, one running service and a logger that only queues. The
        /// manager's own constructor would start the whole platform.
        /// </summary>
        private static (TimeManager Scheduler, Owner Owner) StartScheduler()
        {
            var owner = new Owner("Owner " + Guid.NewGuid().ToString("N"));
            MarkActive(owner);
            var logger = new OmniLogging();
            MarkActive(logger);
            var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            void Set(string field, object value) =>
                typeof(OmniServiceManager).GetField(field, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(manager, value);
            Set("registryLock", new object()); // only where the registry has a lock
            Set("logger", logger);
            manager.activeServices = new List<OmniService> { owner };
            manager.fileHandlerService = new DataUtil();
            manager.fileHandlerService.ReplaceDataManager(manager);
            MarkActive(manager.fileHandlerService);
            typeof(DataUtil).GetMethod("ServiceMain", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(manager.fileHandlerService, null);

            var scheduler = new TimeManager();
            scheduler.ReplaceDataManager(manager);
            scheduler.TaskDue += owner.Handle;
            return (scheduler, owner);
        }

        private static string NewTaskName() => "scheduledtasktests-" + Guid.NewGuid().ToString("N");

        private static string TaskFile(string taskName) =>
            Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.TimeManagementTasksDirectory), taskName + ".omnitask");

        private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
        {
            var waited = Stopwatch.StartNew();
            while (!await condition())
            {
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "gave up waiting until " + what);
                await Task.Delay(20);
            }
        }

        private static Task WaitUntilAsync(Func<bool> condition, string what) => WaitUntilAsync(() => Task.FromResult(condition()), what);

        [Fact]
        public async Task NewTask_ReplacesTheOneWithTheSameName_InMemoryAndOnDisk()
        {
            var (scheduler, owner) = StartScheduler();
            string name = NewTaskName();
            try
            {
                scheduler.CreateNewScheduledTask(DateTime.Now.AddDays(1), name, "t", owner.GetName(), reason: "old");
                await WaitUntilAsync(async () => (await scheduler.GetTask(name))?.reason == "old", "the first task is on disk");

                scheduler.CreateNewScheduledTask(DateTime.Now.AddDays(2), name, "t", owner.GetName(), reason: "new");
                Assert.Equal("new", Assert.Single(scheduler.GetAllUpcomingTasks()).reason);
                await WaitUntilAsync(async () => (await scheduler.GetTask(name))?.reason == "new", "the replacement is on disk");

                // The name is matched whatever its casing.
                scheduler.CreateNewScheduledTask(DateTime.Now.AddDays(3), name.ToUpperInvariant(), "t", owner.GetName(), reason: "newest");
                Assert.Equal("newest", Assert.Single(scheduler.GetAllUpcomingTasks()).reason);
                await WaitUntilAsync(async () => (await scheduler.GetTask(name))?.reason == "newest", "the last replacement is on disk");
                Assert.Empty(owner.Received);
            }
            finally { DeleteTaskFiles(name); }
        }

        [Fact]
        public async Task DueTask_FiresOnceForItsOwner_AndIsRemovedWithItsFile()
        {
            var (scheduler, owner) = StartScheduler();
            string name = NewTaskName();
            try
            {
                scheduler.CreateNewScheduledTask(DateTime.Now.AddSeconds(5), name, "t", owner.GetName(), reason: "due", passableData: "payload");
                await WaitUntilAsync(async () => await scheduler.GetTask(name) != null, "the task is on disk");
                Assert.Empty(owner.Received);
                scheduler.WaitLoop();

                await WaitUntilAsync(() => !owner.Received.IsEmpty, "the task fires");
                Assert.True(owner.Received.TryPeek(out var fired) && Equals("payload", fired.PassableData));
                // The scheduler's timer may end a tick before the due time.
                Assert.True(owner.ReceivedAt.TryPeek(out var firedAt) && firedAt >= fired.dateTimeDue.AddMilliseconds(-100),
                    $"fired at {firedAt:O}, due {fired.dateTimeDue:O}");
                await WaitUntilAsync(() => scheduler.GetAllUpcomingTasks().Count == 0 && !File.Exists(TaskFile(name)), "the fired task and its file are gone");
                await Task.Delay(2_500); // past the next pass of the wait loop
                Assert.Single(owner.Received);
            }
            finally { DeleteTaskFiles(name); }
        }

        [Fact]
        public async Task OverdueTask_FiresOnceAndIsRemoved()
        {
            var (scheduler, owner) = StartScheduler();
            string name = NewTaskName();
            try
            {
                scheduler.CreateNewScheduledTask(DateTime.Now.AddHours(-1), name, "t", owner.GetName(), reason: "missed");
                scheduler.WaitLoop();

                await WaitUntilAsync(() => !owner.Received.IsEmpty, "the overdue task fires");
                await WaitUntilAsync(() => scheduler.GetAllUpcomingTasks().Count == 0, "the fired task is gone");
                await Task.Delay(2_500); // past the next pass of the wait loop
                Assert.Equal("missed", Assert.Single(owner.Received).reason);
            }
            finally { DeleteTaskFiles(name); }
        }

        [Fact]
        public async Task PrefireTask_FiresATaskThatIsNotDueYet()
        {
            var (scheduler, owner) = StartScheduler();
            string name = NewTaskName();
            try
            {
                scheduler.CreateNewScheduledTask(DateTime.Now.AddDays(1), name, "t", owner.GetName(), reason: "early");
                await WaitUntilAsync(async () => await scheduler.GetTask(name) != null, "the task is on disk");

                await scheduler.PrefireTask(name.ToUpperInvariant());
                await WaitUntilAsync(() => !owner.Received.IsEmpty, "the task fires");
                var fired = Assert.Single(owner.Received);
                Assert.True(fired.prefired);
                Assert.False(fired.HasTaskTimePassed());
            }
            finally { DeleteTaskFiles(name); }
        }

        private static void DeleteTaskFiles(string name)
        {
            foreach (string file in new[] { TaskFile(name), TaskFile(name.ToUpperInvariant()) })
                try { File.Delete(file); } catch (IOException) { /* a save still under way; the name is unique */ }
        }

        #endregion

        #region ThreadAnteriority Enum

        [Fact]
        public void ThreadAnteriority_HasExpectedValues()
        {
            Assert.True(Enum.IsDefined(typeof(ThreadAnteriority), ThreadAnteriority.Low));
            Assert.True(Enum.IsDefined(typeof(ThreadAnteriority), ThreadAnteriority.Standard));
            Assert.True(Enum.IsDefined(typeof(ThreadAnteriority), ThreadAnteriority.High));
            Assert.True(Enum.IsDefined(typeof(ThreadAnteriority), ThreadAnteriority.Critical));
        }

        [Fact]
        public void ThreadAnteriority_OrderIsCorrect()
        {
            Assert.True(ThreadAnteriority.Low < ThreadAnteriority.Standard);
            Assert.True(ThreadAnteriority.Standard < ThreadAnteriority.High);
            Assert.True(ThreadAnteriority.High < ThreadAnteriority.Critical);
        }

        #endregion
    }
}
