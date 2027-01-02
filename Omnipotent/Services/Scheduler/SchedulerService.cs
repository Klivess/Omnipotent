using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;

namespace Omnipotent.Services.Scheduler
{
    /// <summary>
    /// The platform scheduler: a cron schedule over HTTP for ANY service, not just KliveAgent's
    /// own turns.
    ///
    /// What already existed, and why this is a new thing rather than a duplicate:
    ///   * TimeManager (Service Manager/TimeManager.cs) holds a waiting task for ONE DateTime and
    ///     retires it when it fires (:135 CreateNewScheduledTask, :404 TaskBecameDue / DeliverAsync).
    ///     It has no repeat field and TWO read-ish HTTP routes only (:555 /timemanager/getalltasks,
    ///     :559 /timemanager/prefiretask) - nothing can create, pause, delete or list a DEFINITION.
    ///   * KliveAgentScheduler is per-agent and fires a model turn; its repeat is a relative
    ///     interval ("1d"), not cron, and it cannot run another service's work.
    ///   * There is no cron parser anywhere in the tree.
    ///
    /// This service adds exactly those three missing pieces and reuses TimeManager for the clock:
    /// every enabled schedule keeps one TimeManager task named "scheduler-{id}" at its next firing,
    /// and when that task comes due the service runs the allow-listed action and arms the
    /// following occurrence. TimeManager already persists each waiting task to an .omnitask file
    /// and holds an overdue one until its owner subscribes, so a restart neither loses a firing
    /// nor fires twice: this service subscribes to TaskDue in its own start and then re-arms.
    ///
    /// An action is a NAME registered in code (RegisterAction) - never a shell command, a URL or
    /// an expression. The payload is text handed to that handler as data.
    /// </summary>
    public sealed class SchedulerService : OmniService
    {
        private static readonly JsonSerializerSettings JsonSettings = new()
        {
            ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Include,
        };

        private readonly object storeGate = new();
        private readonly object actionGate = new();
        private readonly List<SchedulerTask> tasks = new();
        private readonly Dictionary<string, Func<SchedulerActionContext, Task<string?>>> actions =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly BoundedRunLog runLog = new();
        private readonly CancellationTokenSource lifetime = new();
        private readonly string dataDirectory;
        private readonly string storePath;

        private Omnipotent.Services.KliveAPI.KliveAPI? routeApi;
        private TimeManager? timeManager;
        private int routesRegistered;
        private long reconcileRuns;

        public int RoutesRegistered => routesRegistered;
        public string StorePath => storePath;
        public int TaskCount { get { lock (storeGate) return tasks.Count; } }
        public BoundedRunLog RunLog => runLog;
        public long ReconcilePasses => Interlocked.Read(ref reconcileRuns);

        public SchedulerService(Omnipotent.Services.KliveAPI.KliveAPI? api = null, string? dataDirectory = null)
        {
            name = "Scheduler";
            threadAnteriority = ThreadAnteriority.Standard;
            routeApi = api;
            this.dataDirectory = string.IsNullOrWhiteSpace(dataDirectory)
                ? System.IO.Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.SavedDataDirectory), "Scheduler")
                : dataDirectory;
            storePath = System.IO.Path.Combine(this.dataDirectory, "schedules.json");

            // The two actions this build ships with. Anything else must be added in code by the
            // service that owns the work (RegisterAction) before a schedule can name it.
            RegisterAction(SchedulerRules.NoopAction, ctx => Task.FromResult<string?>("noop: nothing to do."));
            RegisterAction(SchedulerRules.PrefireAction, PrefireTimeManagerTaskAsync);
        }

        protected override async void ServiceMain()
        {
            try
            {
                System.IO.Directory.CreateDirectory(dataDirectory);
                LoadTasks();
                await new SchedulerRoutes(this).RegisterRoutes();
                ServiceQuitRequest += Stop;
                StartWatchdog();
                await ServiceLog($"Scheduler ready: {TaskCount} schedule(s), {ActionNames().Count} action(s), store={storePath}.");
            }
            catch (Exception ex) { await ServiceLogError(ex, "Scheduler service startup failed."); }
        }

        private void Stop()
        {
            try { lifetime.Cancel(); } catch { }
            try { if (timeManager != null) timeManager.TaskDue -= OnTimeManagerTaskDue; } catch { }
        }

        // ---- route registration (typed KliveAPI: fails loudly and names the route) -------------

        private async Task<Omnipotent.Services.KliveAPI.KliveAPI> ResolveRouteApiAsync()
        {
            if (routeApi != null) return routeApi;
            DateTime deadline = DateTime.UtcNow.AddSeconds(90);
            while (true)
            {
                var api = GetActiveServices().OfType<Omnipotent.Services.KliveAPI.KliveAPI>().FirstOrDefault();
                if (api != null) return routeApi = api;
                if (DateTime.UtcNow >= deadline)
                    throw new InvalidOperationException("KliveAPI did not become active within 90s; Scheduler routes cannot register.");
                await Task.Delay(250);
            }
        }

        internal async Task RegisterRouteAsync(string path, Func<Omnipotent.Services.KliveAPI.KliveAPI.UserRequest, Task> handler,
            HttpMethod method, Omnipotent.Profiles.Permissions.PermissionDef permission)
        {
            var api = await ResolveRouteApiAsync();
            await api.CreateRoute(path, handler, method, permission);
            Interlocked.Increment(ref routesRegistered);
        }

        internal async Task RegisterBufferedRouteAsync(string path, Func<Omnipotent.Services.KliveAPI.KliveAPI.UserRequest, Task> handler,
            HttpMethod method, Omnipotent.Profiles.Permissions.PermissionDef permission, long maxBodyBytes)
        {
            var api = await ResolveRouteApiAsync();
            await api.CreateBufferedRoute(path, handler, method, permission, maxBodyBytes);
            Interlocked.Increment(ref routesRegistered);
        }

        // ---- action registry (the allow-list) -------------------------------------------------

        /// <summary>Adds (or replaces) an allow-listed action. A handler returns the outcome text,
        /// or null for "done". It runs off the clock, so it must not assume a request context.</summary>
        public void RegisterAction(string action, Func<SchedulerActionContext, Task<string?>> handler)
        {
            if (string.IsNullOrWhiteSpace(action) || handler == null) return;
            lock (actionGate) actions[action.Trim()] = handler;
        }

        public List<string> ActionNames()
        {
            lock (actionGate) return actions.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public bool IsActionRegistered(string? action)
        {
            if (string.IsNullOrWhiteSpace(action)) return false;
            lock (actionGate) return actions.ContainsKey(action.Trim());
        }

        private async Task<string?> PrefireTimeManagerTaskAsync(SchedulerActionContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Payload))
                return "payload must name the TimeManager task to fire (e.g. \"omniscience-nightly\").";
            var tm = timeManager ?? FindTimeManager();
            if (tm == null) return "TimeManager is not available.";
            bool fired = await tm.PrefireTask(ctx.Payload.Trim());
            return fired
                ? $"prefired TimeManager task '{ctx.Payload.Trim()}'."
                : $"no waiting TimeManager task is named '{ctx.Payload.Trim()}'.";
        }

        private TimeManager? FindTimeManager()
        {
            try { return GetServiceByName("Time Management") as TimeManager; }
            catch { return null; }
        }

        // ---- the clock: TimeManager's TaskDue + a reconcile watchdog --------------------------

        private void StartWatchdog()
        {
            var token = lifetime.Token;
            _ = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        var tm = FindTimeManager();
                        if (tm != null && !ReferenceEquals(timeManager, tm))
                        {
                            if (timeManager != null) timeManager.TaskDue -= OnTimeManagerTaskDue;
                            tm.TaskDue += OnTimeManagerTaskDue;
                            timeManager = tm;
                            _ = ServiceLog("Scheduler: attached to TimeManager due tasks; every schedule now keeps one TimeManager task named scheduler-{id}.");
                        }
                        if (timeManager != null)
                        {
                            Reconcile(timeManager);
                            Interlocked.Increment(ref reconcileRuns);
                        }
                    }
                    catch (Exception ex) { _ = ServiceLogError(ex, "Scheduler: clock pass failed."); }
                    try { await Task.Delay(TimeSpan.FromSeconds(5), token); } catch (OperationCanceledException) { return; }
                }
            }, token);
        }

        /// <summary>Gives every enabled schedule that has no TimeManager task waiting one at its next
        /// firing. This is what re-arms a schedule whose TimeManager task was lost (a restart in the
        /// middle of a firing, a task file deleted) - and it is safe to run at any time because
        /// CreateNewScheduledTask replaces a same-name task rather than adding a second.</summary>
        internal int Reconcile(TimeManager tm)
        {
            int armed = 0;
            DateTime now = DateTime.UtcNow;
            foreach (var task in SnapshotTasks())
            {
                if (!task.Enabled) continue;
                try
                {
                    var pending = tm.GetAllUpcomingTasks()
                        .FirstOrDefault(t => string.Equals(t.taskName, SchedulerRules.TimeTaskName(task.Id), StringComparison.OrdinalIgnoreCase));
                    if (pending != null) continue;
                    if (Arm(tm, task, now)) armed++;
                }
                catch (Exception ex) { _ = ServiceLogError(ex, $"Scheduler: could not re-arm schedule '{task.Name}'."); }
            }
            return armed;
        }

        /// <summary>Puts one TimeManager task at the next firing of this schedule. Returns false when
        /// the cron expression has no next firing (the schedule is reported instead).</summary>
        internal bool Arm(TimeManager tm, SchedulerTask task, DateTime nowUtc)
        {
            if (tm == null || task == null) return false;
            if (!SchedulerRules.TryNextDueUtc(task.Cron, nowUtc, out DateTime nextUtc, out string? error))
            {
                task.LastRunOutcome = "not armed: " + (error ?? "that cron expression never fires.");
                SaveTasks();
                return false;
            }
            tm.CreateNewScheduledTask(nextUtc.ToLocalTime(), SchedulerRules.TimeTaskName(task.Id),
                topic: "cron " + task.Cron, agentName: GetName(), reason: "scheduler: " + task.Name,
                important: false, passableData: task.Action);
            return true;
        }

        private void OnTimeManagerTaskDue(object? sender, TimeManager.ScheduledTask dueTask)
        {
            try
            {
                if (dueTask == null || !SchedulerRules.IsOwnTimeTask(dueTask.taskName)) return;
                string id = dueTask.taskName!.Substring(SchedulerRules.TimeTaskPrefix.Length);
                var task = FindTask(id);
                if (task == null) return;
                // A due task can still arrive for a schedule that was paused or deleted in the
                // meantime: CancelPending withdraws the pending TimeManager task by prefiring it,
                // and TimeManager delivers that due event to the handler. Never run a paused
                // schedule - the pause must be the last word.
                if (!task.Enabled) return;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await ExecuteTaskAsync(task, manual: false, scheduledForUtc: dueTask.dateTimeDue.ToUniversalTime());
                    }
                    catch (Exception ex) { _ = ServiceLogError(ex, $"Scheduler: run of '{task.Name}' failed."); }
                });
            }
            catch (Exception ex) { _ = ServiceLogError(ex, "Scheduler: due-task handler failed."); }
        }

        /// <summary>Runs one schedule's action, records the run, and (for a clock firing of an
        /// enabled schedule) arms the next occurrence.</summary>
        internal async Task<SchedulerRunRecord> ExecuteTaskAsync(SchedulerTask task, bool manual, DateTime scheduledForUtc)
        {
            var record = new SchedulerRunRecord
            {
                Id = SchedulerRules.NewId(),
                TaskId = task.Id,
                TaskName = task.Name,
                Action = task.Action,
                ScheduledForUtc = scheduledForUtc,
                StartedAtUtc = DateTime.UtcNow,
                Manual = manual,
            };
            string? outcome;
            Func<SchedulerActionContext, Task<string?>>? handler = null;
            lock (actionGate) actions.TryGetValue(task.Action ?? "", out handler);
            if (handler == null)
            {
                outcome = $"action '{task.Action}' is not registered; nothing was run.";
            }
            else
            {
                try
                {
                    outcome = await handler(new SchedulerActionContext
                    {
                        TaskId = task.Id,
                        TaskName = task.Name,
                        Action = task.Action,
                        Payload = task.Payload ?? "",
                        Manual = manual,
                        OccurredAtUtc = record.StartedAtUtc,
                    });
                }
                catch (Exception ex)
                {
                    outcome = "the action threw: " + ex.Message;
                }
            }
            record.Ok = outcome == null;
            record.Outcome = outcome ?? "done.";
            record.DurationMs = (long)(DateTime.UtcNow - record.StartedAtUtc).TotalMilliseconds;

            lock (storeGate)
            {
                task.LastRunAtUtc = record.StartedAtUtc;
                task.LastRunOutcome = record.Ok ? "ok" : record.Outcome;
                task.RunCount++;
                if (!record.Ok) task.FailureCount++;
            }
            runLog.Add(record);
            SaveTasks();

            // The clock keeps going: arm the next firing after now. A manual run does not move the
            // clock (the pending TimeManager task, if any, is left alone).
            if (!manual && task.Enabled)
            {
                var tm = timeManager ?? FindTimeManager();
                if (tm != null) Arm(tm, task, DateTime.UtcNow);
            }
            if (!record.Ok) _ = ServiceLogError($"Scheduler: '{task.Name}' ({task.Action}) -> {record.Outcome}");
            else _ = ServiceLog($"Scheduler: '{task.Name}' ({task.Action}) -> {record.Outcome}");
            return record;
        }

        // ---- the schedule store --------------------------------------------------------------

        private void LoadTasks()
        {
            try
            {
                if (!System.IO.File.Exists(storePath)) return;
                string text = System.IO.File.ReadAllText(storePath);
                var list = JsonConvert.DeserializeObject<List<SchedulerTask>>(text) ?? new List<SchedulerTask>();
                lock (storeGate)
                {
                    tasks.Clear();
                    foreach (var task in list)
                    {
                        if (task == null || string.IsNullOrWhiteSpace(task.Id) || string.IsNullOrWhiteSpace(task.Cron)) continue;
                        tasks.Add(task);
                    }
                }
            }
            catch (Exception ex) { _ = ServiceLogError(ex, "Scheduler: the schedule store could not be read."); }
        }

        private void SaveTasks()
        {
            lock (storeGate)
            {
                try
                {
                    System.IO.Directory.CreateDirectory(dataDirectory);
                    string json = JsonConvert.SerializeObject(tasks, Formatting.Indented);
                    System.IO.File.WriteAllText(storePath, json, new System.Text.UTF8Encoding(false));
                }
                catch (Exception ex) { _ = ServiceLogError(ex, "Scheduler: the schedule store could not be written."); }
            }
        }

        public List<SchedulerTask> SnapshotTasks()
        {
            lock (storeGate) return tasks.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public SchedulerTask? FindTask(string? id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            lock (storeGate) return tasks.FirstOrDefault(t => string.Equals(t.Id, id!.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        public SchedulerTask? FindTaskByName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            lock (storeGate) return tasks.FirstOrDefault(t => string.Equals(t.Name, name!.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Creates a schedule. Validates the name (unique, ignoring case), the cron
        /// expression (must fire at least once in the next four years) and the action (must be an
        /// allow-listed name). Arms it straight away when enabled.</summary>
        public SchedulerTask? CreateTask(JObject body, string? createdBy, out string? error)
        {
            error = null;
            if (!SchedulerBody.Text(body, "name", true, out string rawName, out error)) return null;
            if (!SchedulerRules.TryNormalizeName(rawName, out string name, out error)) return null;
            if (!SchedulerBody.Text(body, "cron", true, out string cron, out error)) return null;
            if (!SchedulerBody.Text(body, "action", true, out string action, out error)) return null;
            if (!SchedulerBody.Text(body, "payload", false, out string payload, out error)) return null;
            if (!SchedulerRules.TryValidatePayload(payload, out string cleanPayload, out error)) return null;
            if (!SchedulerBody.Flag(body, "enabled", true, out bool enabled, out error)) return null;

            cron = cron.Trim();
            action = action.Trim();
            if (cron.Length > SchedulerRules.MaxCronLength) { error = "The cron expression is too long."; return null; }
            if (!SchedulerRules.TryNextDueUtc(cron, DateTime.UtcNow, out _, out error)) return null;
            if (!IsActionRegistered(action))
            {
                error = $"'{action}' is not a registered action. GET /scheduler/actions lists the ones this build allows.";
                return null;
            }

            SchedulerTask task;
            lock (storeGate)
            {
                if (tasks.Count >= SchedulerRules.MaxTasks) { error = $"At most {SchedulerRules.MaxTasks} schedules are allowed."; return null; }
                if (tasks.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
                {
                    error = $"A schedule named '{name}' already exists.";
                    return null;
                }
                task = new SchedulerTask
                {
                    Id = SchedulerRules.NewId(),
                    Name = name,
                    Cron = cron,
                    Action = action,
                    Payload = cleanPayload,
                    Enabled = enabled,
                    CreatedAtUtc = DateTime.UtcNow,
                    CreatedBy = createdBy,
                };
                tasks.Add(task);
            }
            SaveTasks();
            var tm = timeManager ?? FindTimeManager();
            if (task.Enabled && tm != null) Arm(tm, task, DateTime.UtcNow);
            _ = ServiceLog($"Scheduler: created '{task.Name}' ({task.Cron}) -> {task.Action}" + (task.Enabled ? "" : " [paused]"));
            return task;
        }

        /// <summary>Changes cron/payload/name/enabled of one schedule and re-arms it: the waiting
        /// TimeManager task is replaced (same name) or removed when the schedule is paused.</summary>
        public SchedulerTask? UpdateTask(string? id, JObject body, out string? error)
        {
            error = null;
            var task = FindTask(id);
            if (task == null) { error = "No schedule has that id."; return null; }

            if (body?["cron"] != null)
            {
                if (!SchedulerBody.Text(body, "cron", true, out string cron, out error)) return null;
                cron = cron.Trim();
                if (cron.Length > SchedulerRules.MaxCronLength) { error = "The cron expression is too long."; return null; }
                if (!SchedulerRules.TryNextDueUtc(cron, DateTime.UtcNow, out _, out error)) return null;
                task.Cron = cron;
            }
            if (body?["action"] != null)
            {
                if (!SchedulerBody.Text(body, "action", true, out string action, out error)) return null;
                action = action.Trim();
                if (!IsActionRegistered(action))
                {
                    error = $"'{action}' is not a registered action. GET /scheduler/actions lists the ones this build allows.";
                    return null;
                }
                task.Action = action;
            }
            if (body?["payload"] != null)
            {
                if (!SchedulerBody.Text(body, "payload", false, out string payload, out error)) return null;
                if (!SchedulerRules.TryValidatePayload(payload, out string cleanPayload, out error)) return null;
                task.Payload = cleanPayload;
            }
            if (body?["enabled"] != null)
            {
                if (!SchedulerBody.Flag(body, "enabled", task.Enabled, out bool enabled, out error)) return null;
                task.Enabled = enabled;
            }
            if (body?["name"] != null)
            {
                if (!SchedulerBody.Text(body, "name", true, out string rawName, out error)) return null;
                if (!SchedulerRules.TryNormalizeName(rawName, out string name, out error)) return null;
                lock (storeGate)
                {
                    if (tasks.Any(t => t.Id != task.Id && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        error = $"A schedule named '{name}' already exists.";
                        return null;
                    }
                }
                task.Name = name;
            }

            SaveTasks();
            var tm = timeManager ?? FindTimeManager();
            if (tm != null)
            {
                if (task.Enabled) Arm(tm, task, DateTime.UtcNow);
                else CancelPending(tm, task);
            }
            return task;
        }

        public bool DeleteTask(string? id)
        {
            SchedulerTask? task;
            lock (storeGate)
            {
                task = tasks.FirstOrDefault(t => string.Equals(t.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));
                if (task == null) return false;
                tasks.Remove(task);
            }
            SaveTasks();
            var tm = timeManager ?? FindTimeManager();
            if (tm != null) CancelPending(tm, task);
            _ = ServiceLog($"Scheduler: deleted '{task.Name}' ({task.Id}).");
            return true;
        }

        public SchedulerTask? PauseTask(string? id, out string? error)
        {
            error = null;
            var task = FindTask(id);
            if (task == null) { error = "No schedule has that id."; return null; }
            task.Enabled = false;
            SaveTasks();
            var tm = timeManager ?? FindTimeManager();
            if (tm != null) CancelPending(tm, task);
            return task;
        }

        public SchedulerTask? ResumeTask(string? id, out string? error)
        {
            error = null;
            var task = FindTask(id);
            if (task == null) { error = "No schedule has that id."; return null; }
            if (!SchedulerRules.TryNextDueUtc(task.Cron, DateTime.UtcNow, out _, out error)) return null;
            task.Enabled = true;
            SaveTasks();
            var tm = timeManager ?? FindTimeManager();
            if (tm != null) Arm(tm, task, DateTime.UtcNow);
            return task;
        }

        /// <summary>Fires a schedule now, without moving its clock. The same action and the same
        /// run log a clock firing uses, with Manual = true on the record.</summary>
        public async Task<(SchedulerRunRecord? Record, string? Error)> RunTaskNowAsync(string? id)
        {
            var task = FindTask(id);
            if (task == null) return (null, "No schedule has that id.");
            return (await ExecuteTaskAsync(task, manual: true, scheduledForUtc: DateTime.UtcNow), null);
        }

        /// <summary>Removes the schedule's waiting TimeManager task. TimeManager exposes no cancel,
        /// so the task is prefired into nothing: PrefireTask retires the waiter, and this service
        /// ignores a due task for a schedule that is paused or gone.</summary>
        private void CancelPending(TimeManager tm, SchedulerTask task)
        {
            try
            {
                string name = SchedulerRules.TimeTaskName(task.Id);
                bool waiting = tm.GetAllUpcomingTasks()
                    .Any(t => string.Equals(t.taskName, name, StringComparison.OrdinalIgnoreCase));
                if (waiting) _ = tm.PrefireTask(name);
            }
            catch (Exception ex) { _ = ServiceLogError(ex, $"Scheduler: could not withdraw the pending task for '{task.Name}'."); }
        }

        internal static string Json(object value) => JsonConvert.SerializeObject(value, JsonSettings);
    }
}
