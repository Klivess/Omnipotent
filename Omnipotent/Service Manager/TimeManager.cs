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
        }

        private sealed class HeldTask
        {
            public ScheduledTask Task;
            public DateTime? OwnerActiveSinceUtc;
        }

        private sealed class Subscription
        {
            public EventHandler<ScheduledTask> Handler;
            public string? Owner;
        }

        // Longest single Task.Delay; longer waits are re-measured against the clock each chunk.
        private static readonly TimeSpan MaxDelayChunk = TimeSpan.FromHours(6);
        // A due task whose owner never subscribes through a recognisable handler is delivered to
        // every handler once the owner has been active this long.
        internal static TimeSpan HeldTaskGrace = TimeSpan.FromMinutes(10);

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
                List<ScheduledTask> release = new();
                lock (scheduleLock)
                {
                    subscriptions.Add(subscription);
                    if (subscription.Owner != null)
                    {
                        foreach (var held in heldTasks.Where(h => IsOwner(subscription.Owner, h.Task)).ToList())
                        {
                            heldTasks.Remove(held);
                            release.Add(held.Task);
                        }
                    }
                }
                foreach (var task in release)
                {
                    _ = ServiceLog($"Delivering held task '{task.taskName}' now that {task.agentName} has subscribed.");
                    _ = DeliverAsync(task);
                }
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
            lock (scheduleLock)
            {
                //If a scheduled task with identical taskName exists, replace it and stop its waiter.
                //A task that is already due and held for its owner is left to be delivered.
                if (waiters.TryGetValue(task.taskName, out var existing))
                {
                    waiters.Remove(task.taskName);
                    existing.Cts.Cancel();
                    tasks.Remove(existing.Task);
                }
                //Add task to tasks and save.
                tasks.Add(task);
                ArmWaiter(task);
            }
            QueueSaveTaskToFile(task);
            //Log task creation
            _ = ServiceLog($"New task made: {task.taskName} - '{task.reason}'");
        }

        private string FormFilePathWithTask(ScheduledTask task)
        {
            string directoryPath = OmniPaths.GetPath(OmniPaths.GlobalPaths.TimeManagementTasksDirectory);
            string fileName = $"{task.taskName}.{TaskFileExtension}";
            return Path.Combine(directoryPath, fileName);
        }

        private void QueueSaveTaskToFile(ScheduledTask task)
        {
            _ = SaveTaskToFileAsync(task);
        }

        private async Task SaveTaskToFileAsync(ScheduledTask task)
        {
            await fileGate.WaitAsync();
            try
            {
                // Replaced, prefired or delivered before this save ran: writing it now would resurrect it.
                if (!tasks.Contains(task)) return;
                string directoryPath = OmniPaths.GetPath(OmniPaths.GlobalPaths.TimeManagementTasksDirectory);
                await GetDataHandler().CreateDirectory(directoryPath);

                string path = FormFilePathWithTask(task);
                await GetDataHandler().WriteToFile(path, JsonConvert.SerializeObject(task));
            }
            catch (Exception ex)
            {
                _ = ServiceLogError(ex, $"Couldn't save task file for '{task.taskName}'.");
            }
            finally
            {
                fileGate.Release();
            }
        }

        private async Task DeleteTaskFileAsync(ScheduledTask task)
        {
            await fileGate.WaitAsync();
            try
            {
                // The file is named after the task, so a same-named replacement (often the run this
                // task's handler just re-armed) owns it now.
                if (GetAllUpcomingTasks().Any(k => !ReferenceEquals(k, task) && string.Equals(k.taskName, task.taskName, StringComparison.OrdinalIgnoreCase)))
                    return;
                await GetDataHandler().DeleteFile(FormFilePathWithTask(task));
            }
            catch (Exception ex)
            {
                _ = ServiceLogError(ex, "Couldn't delete task file.");
            }
            finally
            {
                fileGate.Release();
            }
        }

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
            lock (scheduleLock)
            {
                // Already loaded (the service was restarted) or held.
                if (tasks.ToArray().Any(k => k.randomidentifier == task.randomidentifier)) return;
                if (waiters.ContainsKey(task.taskName))
                {
                    // A service already replaced it before the disk load finished. Only a run that was
                    // missed while the server was down still needs delivering.
                    if (!task.HasTaskTimePassed()) return;
                    tasks.Add(task);
                    due = true;
                }
                else
                {
                    tasks.Add(task);
                    ArmWaiter(task);
                }
            }
            if (due) TaskBecameDue(task);
        }

        // Call under scheduleLock.
        private void ArmWaiter(ScheduledTask task)
        {
            var waiter = new Waiter { Task = task, Cts = new CancellationTokenSource() };
            waiters[task.taskName] = waiter;
            _ = WaitThenFireAsync(waiter);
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
                waiters.Remove(task.taskName);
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

        /// <summary>Invokes every TaskDue handler with the task, then retires it and its file.</summary>
        private async Task DeliverAsync(ScheduledTask task)
        {
            EventHandler<ScheduledTask>[] handlers;
            lock (scheduleLock) handlers = subscriptions.Select(k => k.Handler).ToArray();
            foreach (var handler in handlers)
            {
                _ = Task.Run(() =>
                {
                    try { handler(this, task); }
                    catch (Exception ex) { _ = ServiceLogError(ex, $"A TaskDue handler failed for '{task.taskName}'."); }
                });
            }
            tasks.Remove(task);
            await DeleteTaskFileAsync(task);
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
            // Releases held tasks whose owner is running but never subscribed in a way OwnerOf recognises.
            while (true)
            {
                try
                {
                    HeldTask[] snapshot;
                    lock (scheduleLock) snapshot = heldTasks.ToArray();
                    var release = new List<ScheduledTask>();
                    foreach (var held in snapshot)
                    {
                        OmniService? owner = null;
                        try { owner = GetServiceByName(held.Task.agentName); } catch { }
                        lock (scheduleLock)
                        {
                            if (!heldTasks.Contains(held)) continue;
                            if (owner == null || !owner.IsServiceActive())
                            {
                                held.OwnerActiveSinceUtc = null;
                                continue;
                            }
                            held.OwnerActiveSinceUtc ??= DateTime.UtcNow;
                            if (DateTime.UtcNow - held.OwnerActiveSinceUtc.Value < HeldTaskGrace) continue;
                            heldTasks.Remove(held);
                            release.Add(held.Task);
                        }
                    }
                    foreach (var task in release)
                    {
                        _ = ServiceLog($"Delivering held task '{task.taskName}' to every handler: {task.agentName} has been running {HeldTaskGrace.TotalMinutes:0} minutes without a recognisable subscription.");
                        _ = DeliverAsync(task);
                    }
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
        /// Fires a scheduled (or held) task now instead of at its due time. Returns false when no
        /// task of that name is waiting.
        /// </summary>
        public async Task<bool> PrefireTask(string taskname)
        {
            if (string.IsNullOrWhiteSpace(taskname)) return false;
            ScheduledTask? task = null;
            lock (scheduleLock)
            {
                if (waiters.TryGetValue(taskname, out var waiter))
                {
                    waiters.Remove(taskname);
                    waiter.Cts.Cancel();
                    task = waiter.Task;
                }
                else
                {
                    var held = heldTasks.FirstOrDefault(k => string.Equals(k.Task.taskName, taskname, StringComparison.OrdinalIgnoreCase));
                    if (held != null)
                    {
                        heldTasks.Remove(held);
                        task = held.Task;
                    }
                }
            }
            if (task == null) return false;
            task.prefired = true;
            await DeliverAsync(task);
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
