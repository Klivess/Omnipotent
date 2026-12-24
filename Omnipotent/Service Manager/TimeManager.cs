using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using static Omnipotent.Profiles.KMProfileManager;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Service_Manager
{
    public class TimeManager : OmniService
    {
        private const string TaskFileExtension = "omnitask";
        public class ScheduledTask
        {
            public string taskName;
            public DateTime dateTimeDue;
            public DateTime dateTimeSet;
            public string agentName;
            public string topic;
            public string reason;
            public bool isImportant;
            public string timeID;
            public string randomidentifier;
            public object PassableData { get; set; }
            public bool prefired;

            public TimeSpan GetTimespanRemaining()
            {
                long value = (dateTimeDue - DateTime.Now).Ticks;
                if (value < 0)
                    value = 0;
                return new TimeSpan(ticks: value);
            }

            public bool HasTaskTimePassed()
            {
                return DateTime.Now.CompareTo(dateTimeDue) > 0;
            }

        }

        private sealed class Waiter
        {
            public ScheduledTask Task;
            public CancellationTokenSource Cts;
            // A later run of the same name, armed once this one is due (see IsStartupRearm).
            public ScheduledTask? Next;
        }

        private sealed class HeldTask
        {
            public ScheduledTask Task;
            public DateTime? UnclaimedSinceUtc;
        }

        private sealed class Subscription
        {
            public EventHandler<ScheduledTask> Handler;
            public string? Owner;
            public DateTime SubscribedAt = DateTime.Now;
        }

        // Longest single Task.Delay; longer waits are re-measured against the clock each chunk.
        private static readonly TimeSpan MaxDelayChunk = TimeSpan.FromHours(6);
        // Once the owner has been active this long without subscribing, a held task goes to every
        // handler if one of them has an owner OwnerOf can't tell (it may be this task's).
        internal static readonly TimeSpan HeldTaskGrace = TimeSpan.FromMinutes(10);
        // A held task that nobody has claimed for this long is dropped.
        internal static readonly TimeSpan HeldTaskMaxUnclaimed = TimeSpan.FromHours(24);
        // Services subscribe part-way through their start and then look their tasks up with GetTask, so
        // a held task (and its file) stays until the start has settled.
        internal TimeSpan HeldDeliveryDelay = TimeSpan.FromMinutes(2);
        // Tests stand in for the running services here.
        internal Func<string, OmniService?>? FindService;

        private readonly object scheduleLock = new();
        // Scheduled tasks not yet due, keyed by name: replacing or prefiring one cancels its waiter.
        private readonly Dictionary<string, Waiter> waiters = new(StringComparer.OrdinalIgnoreCase);
        // Tasks that came due before their owner subscribed to TaskDue (e.g. overdue at boot).
        private readonly List<HeldTask> heldTasks = new();
        private readonly List<Subscription> subscriptions = new();
        // Serialises task file writes and deletes, so a stale delete can't remove a replacement's file.
        private readonly SemaphoreSlim fileGate = new(1, 1);

        public event EventHandler<ScheduledTask> TaskDue
        {
            add
            {
                if (value == null) return;
                var subscription = new Subscription { Handler = value, Owner = OwnerOf(value) };
                List<HeldTask> claimed;
                lock (scheduleLock)
                {
                    subscriptions.Add(subscription);
                    claimed = heldTasks.Where(h => IsOwner(subscription.Owner, h.Task)).ToList();
                }
                foreach (var held in claimed) _ = DeliverHeldAfterDelayAsync(held);
            }
            remove
            {
                lock (scheduleLock)
                {
                    int index = subscriptions.FindIndex(k => k.Handler == value);
                    if (index >= 0) subscriptions.RemoveAt(index);
                }
            }
        }

        public SynchronizedCollection<ScheduledTask> tasks;
        public TimeManager()
        {
            name = "Time Management";
            threadAnteriority = ThreadAnteriority.High;
            tasks = new();
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="dueDateTime"></param>
        /// <param name="nameIdentifier"></param>
        /// <param name="topic"></param>
        /// <param name="T"></param> Type of Service calling this function.
        /// <param name="reason"></param>
        /// <param name="important"></param>
        /// <param name="embeddedFunction"></param>
        public void CreateNewScheduledTask(DateTime dueDateTime, string nameIdentifier, string topic, string agentName, string reason = "", bool important = true, object passableData = null!)
        {
            //Create task
            ScheduledTask task = new ScheduledTask();
            task.taskName = nameIdentifier;
            task.dateTimeDue = dueDateTime;
            task.topic = topic;
            task.agentName = agentName;
            task.reason = reason;
            task.isImportant = important;
            task.prefired = false;
            task.randomidentifier = RandomGeneration.GenerateRandomLengthOfNumbers(20);
            task.dateTimeSet = DateTime.Now;
            task.timeID = RandomGeneration.GenerateRandomLengthOfNumbers(10);
            task.PassableData = passableData;
            DateTime? ownerStartedAt = OwnerStartedAt(agentName);
            lock (scheduleLock)
            {
                //If a scheduled task with identical taskName exists, replace it and stop its waiter.
                //A task that is already due and held for its owner is left to be delivered.
                waiters.TryGetValue(task.taskName, out var existing);
                if (existing?.Next != null)
                {
                    tasks.Remove(existing.Next);
                    existing.Next = null;
                }
                tasks.Add(task);
                if (existing != null && IsStartupRearm(existing.Task, task, ownerStartedAt))
                {
                    existing.Next = task;
                }
                else
                {
                    if (existing != null)
                    {
                        existing.Cts.Cancel();
                        tasks.Remove(existing.Task);
                    }
                    ArmWaiter(task);
                }
            }
            _ = SyncTaskFileAsync(task);
            //Log task creation
            _ = ServiceLog($"New task made: {task.taskName} - '{task.reason}'");
        }

        private string FormFilePathWithTask(ScheduledTask task)
        {
            string directoryPath = OmniPaths.GetPath(OmniPaths.GlobalPaths.TimeManagementTasksDirectory);
            string fileName = $"{task.taskName}.{TaskFileExtension}";
            return Path.Combine(directoryPath, fileName);
        }

        /// <summary>
        /// Brings the file named after this task up to date: it holds the earliest run of that name not
        /// yet delivered, so a restart can't lose it to a later one, and goes when there is none left.
        /// </summary>
        private async Task SyncTaskFileAsync(ScheduledTask task)
        {
            await fileGate.WaitAsync();
            try
            {
                var pending = EarliestPending(task.taskName);
                if (pending == null)
                {
                    await GetDataHandler().DeleteFile(FormFilePathWithTask(task));
                    return;
                }
                string directoryPath = OmniPaths.GetPath(OmniPaths.GlobalPaths.TimeManagementTasksDirectory);
                await GetDataHandler().CreateDirectory(directoryPath);
                await GetDataHandler().WriteToFile(FormFilePathWithTask(pending), JsonConvert.SerializeObject(pending));
            }
            catch (Exception ex)
            {
                _ = ServiceLogError(ex, $"Couldn't update the task file for '{task.taskName}'.");
            }
            finally
            {
                fileGate.Release();
            }
        }

        internal ScheduledTask? EarliestPending(string taskName) => GetAllUpcomingTasks()
            .Where(k => string.Equals(k.taskName, taskName, StringComparison.OrdinalIgnoreCase))
            .MinBy(k => k.dateTimeDue);

        public async Task<List<ScheduledTask>> GetAllUpcomingTasksFromDisk()
        {
            List<ScheduledTask> tasks = new List<ScheduledTask>();
            //Filter only files that are taskfiles
            string path = OmniPaths.GetPath(OmniPaths.GlobalPaths.TimeManagementTasksDirectory);
            Directory.CreateDirectory(path);
            string[] files = Directory.GetFiles(path);
            foreach (var item in files.Where(k => k.EndsWith(TaskFileExtension)))
            {
                try
                {
                    ScheduledTask task = JsonConvert.DeserializeObject<ScheduledTask>(await GetDataHandler().ReadDataFromFile(item));
                    if (task != null)
                    {
                        tasks.Add(task);
                    }
                }
                catch (Exception ex)
                {
                    ServiceLogError(ex, "Couldn't deserialise/read task.");
                }
            }
            return tasks;
        }

        public List<ScheduledTask> GetAllUpcomingTasks()
        {
            // Copy under the collection's lock: enumerating it directly races waiters and services.
            lock (tasks.SyncRoot) return tasks.ToList();
        }

        protected override async void ServiceMain()
        {
            var upcomingTasks = await GetAllUpcomingTasksFromDisk();
            foreach (var task in upcomingTasks)
            {
                AddLoadedTask(task);
            }
            CreateRoutes();
            WaitLoop();
        }

        internal void AddLoadedTask(ScheduledTask task)
        {
            if (task == null || string.IsNullOrEmpty(task.taskName)) return;
            bool due = false;
            bool carried = false;
            lock (scheduleLock)
            {
                // Already loaded (the service was restarted) or held.
                if (GetAllUpcomingTasks().Any(k => k.randomidentifier == task.randomidentifier)) return;
                if (waiters.TryGetValue(task.taskName, out var rearmed))
                {
                    // A service already re-armed it before the disk load finished. Only a run that was
                    // missed while the server was down, or that comes before the new one, is still needed.
                    if (task.HasTaskTimePassed())
                    {
                        tasks.Add(task);
                        due = true;
                    }
                    else
                    {
                        if (!IsOwner(task.agentName, rearmed.Task) || task.dateTimeDue >= rearmed.Task.dateTimeDue) return;
                        tasks.Add(task);
                        rearmed.Cts.Cancel();
                        ArmWaiter(task).Next = rearmed.Task;
                        carried = true;
                    }
                }
                else
                {
                    tasks.Add(task);
                    ArmWaiter(task);
                }
            }
            if (due) TaskBecameDue(task);
            // The re-arm may have overwritten this run's file.
            if (due || carried) _ = SyncTaskFileAsync(task);
        }

        // Call under scheduleLock.
        private Waiter ArmWaiter(ScheduledTask task)
        {
            var waiter = new Waiter { Task = task, Cts = new CancellationTokenSource() };
            waiters[task.taskName] = waiter;
            _ = WaitThenFireAsync(waiter);
            return waiter;
        }

        // Call under scheduleLock, when a waiter's task is due or prefired.
        private void RetireWaiter(Waiter waiter)
        {
            waiters.Remove(waiter.Task.taskName);
            if (waiter.Next != null) ArmWaiter(waiter.Next);
        }

        /// <summary>
        /// True when a service that is still starting re-arms a task it set before that start, for a later
        /// time. Schedulers do this on every start without looking at what is waiting (at 01:00 they arm
        /// tomorrow's 03:30), so it must not cancel the run still to come tonight. Once the service has
        /// subscribed, scheduling a name again replaces it. Call under scheduleLock.
        /// </summary>
        private bool IsStartupRearm(ScheduledTask waiting, ScheduledTask replacement, DateTime? ownerStartedAt)
        {
            if (!IsOwner(waiting.agentName, replacement) || waiting.dateTimeDue >= replacement.dateTimeDue) return false;
            if (ownerStartedAt != null && waiting.dateTimeSet >= ownerStartedAt) return false;
            return !subscriptions.Any(k => IsOwner(k.Owner, waiting) && (ownerStartedAt == null || k.SubscribedAt >= ownerStartedAt));
        }

        private OmniService? FindOwner(string agentName)
        {
            try { return FindService != null ? FindService(agentName) : GetServiceByName(agentName); }
            catch { return null; }
        }

        /// <summary>When the service last started, or null when it isn't registered or running yet.</summary>
        private DateTime? OwnerStartedAt(string agentName)
        {
            var owner = FindOwner(agentName);
            if (owner == null || !owner.IsServiceActive()) return null;
            try { return DateTime.Now - owner.GetServiceUptime(); }
            catch { return null; }
        }

        private async Task WaitThenFireAsync(Waiter waiter)
        {
            var task = waiter.Task;
            try
            {
                await Task.Yield();
                while (true)
                {
                    TimeSpan remaining = task.dateTimeDue - DateTime.Now;
                    if (remaining.TotalMilliseconds < 1) break;
                    await Task.Delay(remaining < MaxDelayChunk ? remaining : MaxDelayChunk, waiter.Cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            lock (scheduleLock)
            {
                // Replaced or prefired while waiting.
                if (waiter.Cts.IsCancellationRequested) return;
                if (!waiters.TryGetValue(task.taskName, out var current) || !ReferenceEquals(current, waiter)) return;
                RetireWaiter(waiter);
            }
            TaskBecameDue(task);
        }

        private void TaskBecameDue(ScheduledTask task)
        {
            bool ownerSubscribed;
            lock (scheduleLock)
            {
                ownerSubscribed = subscriptions.Any(k => IsOwner(k.Owner, task));
                if (!ownerSubscribed) heldTasks.Add(new HeldTask { Task = task });
            }
            if (ownerSubscribed)
            {
                _ = DeliverAsync(task);
            }
            else
            {
                _ = ServiceLog($"Task '{task.taskName}' is due but {task.agentName} has not subscribed to due tasks yet; holding it until it does.");
            }
        }

        private async Task DeliverHeldAfterDelayAsync(HeldTask held)
        {
            await Task.Delay(HeldDeliveryDelay);
            lock (scheduleLock)
            {
                // The owner stopped listening again meanwhile: keep holding for its next subscription.
                if (!subscriptions.Any(k => IsOwner(k.Owner, held.Task))) return;
                if (!heldTasks.Remove(held)) return;
            }
            _ = ServiceLog($"Delivering held task '{held.Task.taskName}' now that {held.Task.agentName} has subscribed.");
            await DeliverAsync(held.Task);
        }

        /// <summary>Invokes every TaskDue handler with the task, then retires it and its file.</summary>
        private async Task DeliverAsync(ScheduledTask task)
        {
            (EventHandler<ScheduledTask> Handler, string? Owner)[] handlers;
            lock (scheduleLock) handlers = subscriptions.Select(k => (k.Handler, k.Owner)).ToArray();
            foreach (var (handler, owner) in handlers)
            {
                _ = Task.Run(() =>
                {
                    // The work is the subscriber's, not the clock's.
                    if (owner != null) WorkMeter.Enter(WorkMeter.TagFor(owner));
                    try { handler(this, task); }
                    catch (Exception ex) { _ = ServiceLogError(ex, $"A TaskDue handler failed for '{task.taskName}'."); }
                });
            }
            tasks.Remove(task);
            await SyncTaskFileAsync(task);
        }

        private static bool IsOwner(string? owner, ScheduledTask task) =>
            owner != null && string.Equals(owner, task.agentName, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The service a TaskDue handler belongs to: its target, or a service the target holds
        /// (schedulers keep their service in a field). Null when it can't be told.
        /// </summary>
        internal static string? OwnerOf(Delegate handler)
        {
            object? target = handler.Target;
            if (target == null) return null;
            if (target is OmniService service) return service.GetName();
            foreach (var field in target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (typeof(OmniService).IsAssignableFrom(field.FieldType) && field.GetValue(target) is OmniService owner)
                    return owner.GetName();
            }
            return null;
        }

        public async void WaitLoop()
        {
            while (true)
            {
                try
                {
                    CheckHeldTasks(DateTime.UtcNow);
                }
                catch (Exception ex)
                {
                    _ = ServiceLogError(ex, "Error in TimeManager WaitLoop.");
                }
                // No GC.Collect() here. One used to run on every 2 s pass: a blocking, compacting
                // full collection of the whole heap ~30 times a minute that froze every thread in the
                // process, every in-flight API request included (API telemetry: ~26 gen2 GCs/min and
                // 75-80 ms of GC pause per second even when the server was otherwise idle).
                await Task.Delay(5000);
            }
        }

        /// <summary>
        /// Settles held tasks whose owner is running but has not subscribed in a way OwnerOf recognises.
        /// Start-up can outlast the grace by far, so without an unrecognised handler they stay held.
        /// </summary>
        internal void CheckHeldTasks(DateTime nowUtc)
        {
            HeldTask[] snapshot;
            lock (scheduleLock) snapshot = heldTasks.ToArray();
            foreach (var held in snapshot)
            {
                var owner = FindOwner(held.Task.agentName);
                bool deliver;
                lock (scheduleLock)
                {
                    // A subscribed owner gets it from DeliverHeldAfterDelayAsync.
                    if (!heldTasks.Contains(held) || subscriptions.Any(k => IsOwner(k.Owner, held.Task))) continue;
                    if (owner != null && !owner.IsServiceActive())
                    {
                        held.UnclaimedSinceUtc = null;
                        continue;
                    }
                    held.UnclaimedSinceUtc ??= nowUtc;
                    TimeSpan unclaimed = nowUtc - held.UnclaimedSinceUtc.Value;
                    deliver = owner != null && unclaimed >= HeldTaskGrace && subscriptions.Any(k => k.Owner == null);
                    if (!deliver && unclaimed < HeldTaskMaxUnclaimed) continue;
                    heldTasks.Remove(held);
                }
                var task = held.Task;
                if (deliver)
                {
                    _ = ServiceLog($"Delivering held task '{task.taskName}' to every handler: {task.agentName} has been running {HeldTaskGrace.TotalMinutes:0} minutes without a recognisable subscription.");
                    _ = DeliverAsync(task);
                }
                else
                {
                    _ = ServiceLogError($"Dropped task '{task.taskName}', due {task.dateTimeDue:yyyy-MM-dd HH:mm}: {task.agentName} did not claim it within {HeldTaskMaxUnclaimed.TotalHours:0} hours.");
                    tasks.Remove(task);
                    _ = SyncTaskFileAsync(task);
                }
            }
        }

        public async Task<ScheduledTask?> GetTask(string taskName)
        {
            var tasks = await GetAllUpcomingTasksFromDisk();
            ScheduledTask? task = tasks.Find(k => k.taskName.ToLower() == taskName.ToLower());
            //Check that Task is not default value
            if (task != null && task.taskName != null && task.taskName != string.Empty)
            {
                return task;
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// Fires a scheduled (or held) task now instead of at its due time, or as soon as its owner
        /// subscribes if it hasn't yet. Returns false when no task of that name is waiting.
        /// </summary>
        public async Task<bool> PrefireTask(string taskname)
        {
            if (string.IsNullOrWhiteSpace(taskname)) return false;
            ScheduledTask task;
            bool deliver;
            lock (scheduleLock)
            {
                var held = heldTasks.FirstOrDefault(k => string.Equals(k.Task.taskName, taskname, StringComparison.OrdinalIgnoreCase));
                // A run that is already due and held is the one to start; a later run keeps its time.
                if (held == null && waiters.TryGetValue(taskname, out var waiter))
                {
                    waiter.Cts.Cancel();
                    RetireWaiter(waiter);
                    held = new HeldTask { Task = waiter.Task };
                    heldTasks.Add(held);
                }
                if (held == null) return false;
                task = held.Task;
                task.prefired = true;
                // With nobody listening it would fire into nothing and be deleted, so it stays held.
                deliver = subscriptions.Any(k => k.Owner == null || IsOwner(k.Owner, task));
                if (deliver) heldTasks.Remove(held);
            }
            if (deliver)
                await DeliverAsync(task);
            else
                _ = ServiceLog($"Task '{task.taskName}' was prefired but {task.agentName} has not subscribed to due tasks yet; it runs once it does.");
            return true;
        }

        private async void CreateRoutes()
        {
            await CreateAPIRoute("/timemanager/getalltasks", async (request) =>
            {
                await request.ReturnResponse(JsonConvert.SerializeObject(GetAllUpcomingTasks()), code: HttpStatusCode.OK);
            }, HttpMethod.Get, SystemPerms.SchedulerRead);
            await CreateAPIRoute("/timemanager/prefiretask", async (request) =>
            {
                try
                {
                    if (await PrefireTask(request.userParameters["name"]))
                        await request.ReturnResponse("Task prefired successfully.", code: HttpStatusCode.OK);
                    else
                        await request.ReturnResponse("No waiting task has that name.", code: HttpStatusCode.NotFound);
                }
                catch (Exception ex)
                {
                    ServiceLogError(ex, $"Error in {request.route} while prefiring task.");
                    await request.ReturnResponse($"Error: {ex.Message}", code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, SystemPerms.SchedulerRun);
        }
    }
}
