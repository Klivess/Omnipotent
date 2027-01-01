using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Service_Manager;

namespace Omnipotent.Services.WorkQueue
{
    /// <summary>
    /// The platform work queue: a durable, leased, retried queue ANY service can hand work to.
    ///
    /// What already existed, and why this is a new thing rather than a duplicate:
    ///   * OmniscienceV3's JobQueue (OmniscienceV3/Kernel/Jobs/JobQueue.cs:24) is a real durable
    ///     queue - leases (:191), exponential backoff with jitter (:356), dead-letter and retry
    ///     (:502-512), crash recovery (:419) - but it is constructed per ModuleHost
    ///     (Kernel/ModuleHost.cs:113,121) and reachable only as /omniscience/v3/jobs* for
    ///     Omniscience's own ingest modules. No other service can put work on it.
    ///   * KliveAgent's /kliveagent/jobs* are agent GOALS (AgentLongTermJob), not work items.
    ///   * KliveAgentBackgroundTask is a fire-and-forget in-process task.
    ///   * TimeManager is a timer, not a queue: one fire per task, no retry, no dead-letter.
    ///   * No third-party queue exists (repo search: 0 hits for Hangfire / Quartz).
    ///
    /// So this service adds the missing primitive without touching JobQueue: a persisted queue
    /// (SavedData/WorkQueue/items.json) with
    ///   - an allow-listed handler registry (RegisterHandler) - an item names a handler NAME
    ///     registered in code, never a shell command, a URL or an expression;
    ///   - a lease with expiry, so a crash mid-handling reclaims the item instead of losing it;
    ///   - exponential backoff for a transient failure and a dead-letter state after the attempt
    ///     cap (WorkQueueRules.BackoffSecondsFor / NextNotBeforeUtc);
    ///   - a single-flight dedupe key: at most one live item per key;
    ///   - a reader-facing snapshot (list / get / stats) and manage routes (cancel / retry / purge).
    ///
    /// The two built-in handlers this build ships: "noop" (records that it ran) and
    /// "timemanager.prefire" (fires a named TimeManager task now, TimeManager.PrefireTask :523).
    /// A service that owns real work calls RegisterHandler(name, handler) in its own start.
    /// </summary>
    public sealed class WorkQueueService : OmniService
    {
        private static readonly JsonSerializerSettings JsonSettings = new()
        {
            ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
            NullValueHandling = NullValueHandling.Include,
        };

        private readonly object storeGate = new();
        private readonly object handlerGate = new();
        private readonly List<WorkItem> items = new();
        private readonly Dictionary<string, Func<WorkQueueHandlerContext, Task<WorkQueueOutcome>>> handlers =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly CancellationTokenSource lifetime = new();
        private readonly string dataDirectory;
        private readonly string storePath;
        private readonly int leaseSeconds;
        private readonly int pollMilliseconds;
        private readonly Random jitter = new();

        private Omnipotent.Services.KliveAPI.KliveAPI? routeApi;
        private int routesRegistered;
        private long passes;
        private long claimedTotal;
        private long completedTotal;
        private long deadTotal;

        public int RoutesRegistered => routesRegistered;
        public string StorePath => storePath;
        public int LeaseSeconds => leaseSeconds;
        public long WorkerPasses => Interlocked.Read(ref passes);
        public long ClaimedTotal => Interlocked.Read(ref claimedTotal);
        public long CompletedTotal => Interlocked.Read(ref completedTotal);
        public long DeadTotal => Interlocked.Read(ref deadTotal);

        public WorkQueueService(Omnipotent.Services.KliveAPI.KliveAPI? api = null, string? dataDirectory = null,
            int leaseSeconds = WorkQueueRules.DefaultLeaseSeconds, int pollMilliseconds = 2000)
        {
            name = "Work Queue";
            threadAnteriority = ThreadAnteriority.Standard;
            routeApi = api;
            this.dataDirectory = string.IsNullOrWhiteSpace(dataDirectory)
                ? Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.SavedDataDirectory), "WorkQueue")
                : dataDirectory;
            storePath = Path.Combine(this.dataDirectory, "items.json");
            this.leaseSeconds = leaseSeconds < 5 ? 5 : leaseSeconds;
            this.pollMilliseconds = pollMilliseconds < 100 ? 100 : pollMilliseconds;

            // The two handlers this build ships. Anything else must be registered in code by the
            // service that owns the work, before an item can name it.
            RegisterHandler(WorkQueueRules.DefaultHandlerName,
                ctx => Task.FromResult(WorkQueueOutcome.Success("noop: nothing to do.")));
            RegisterHandler("timemanager.prefire", PrefireTimeManagerTaskAsync);
        }

        protected override async void ServiceMain()
        {
            try
            {
                Directory.CreateDirectory(dataDirectory);
                LoadStore();
                await new WorkQueueRoutes(this).RegisterRoutes();
                ServiceQuitRequest += Stop;
                StartWorkerLoop();
                await ServiceLog($"Work Queue ready: {ItemCount()} item(s), {HandlerNames().Count} handler(s), store={storePath}.");
            }
            catch (Exception ex) { await ServiceLogError(ex, "Work Queue service startup failed."); }
        }

        private void Stop()
        {
            try { lifetime.Cancel(); } catch { }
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
                    throw new InvalidOperationException("KliveAPI did not become active within 90s; Work Queue routes cannot register.");
                await Task.Delay(250);
            }
        }

        internal async Task RegisterRouteAsync(string path, Func<Omnipotent.Services.KliveAPI.KliveAPI.UserRequest, Task> handler,
            HttpMethod method, PermissionDef permission)
        {
            var api = await ResolveRouteApiAsync();
            try
            {
                await api.CreateRoute(path, handler, method, permission);
                Interlocked.Increment(ref routesRegistered);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, $"Work Queue: failed to register route {path}");
                throw;
            }
        }

        internal async Task RegisterBufferedRouteAsync(string path, Func<Omnipotent.Services.KliveAPI.KliveAPI.UserRequest, Task> handler,
            HttpMethod method, PermissionDef permission, long maxBodyBytes)
        {
            var api = await ResolveRouteApiAsync();
            try
            {
                await api.CreateBufferedRoute(path, handler, method, permission, maxBodyBytes);
                Interlocked.Increment(ref routesRegistered);
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, $"Work Queue: failed to register route {path}");
                throw;
            }
        }

        public static string Json(object value) => Newtonsoft.Json.JsonConvert.SerializeObject(value, JsonSettings);

        // ---- the handler allow-list ------------------------------------------------------------

        /// <summary>Adds (or replaces) an allow-listed handler. A handler runs off the request
        /// thread, so it must not assume a request context.</summary>
        public void RegisterHandler(string handler, Func<WorkQueueHandlerContext, Task<WorkQueueOutcome>> fn)
        {
            if (!WorkQueueRules.TryNormalizeHandler(handler, out string name, out _) || fn == null) return;
            lock (handlerGate) handlers[name] = fn;
        }

        public List<string> HandlerNames()
        {
            lock (handlerGate) return handlers.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public bool IsHandlerRegistered(string? handler)
        {
            if (string.IsNullOrWhiteSpace(handler)) return false;
            lock (handlerGate) return handlers.ContainsKey(handler.Trim());
        }

        private Func<WorkQueueHandlerContext, Task<WorkQueueOutcome>>? FindHandler(string? handler)
        {
            if (string.IsNullOrWhiteSpace(handler)) return null;
            lock (handlerGate) return handlers.TryGetValue(handler.Trim(), out var fn) ? fn : null;
        }

        private async Task<WorkQueueOutcome> PrefireTimeManagerTaskAsync(WorkQueueHandlerContext ctx)
        {
            if (string.IsNullOrWhiteSpace(ctx.Payload))
                return WorkQueueOutcome.Failed("payload must name the TimeManager task to fire (e.g. \"omniscience-nightly\").");
            TimeManager? tm = null;
            try { tm = GetServiceByName("Time Management") as TimeManager; } catch { }
            if (tm == null) return WorkQueueOutcome.RetryLater("TimeManager is not available yet.");
            bool fired = await tm.PrefireTask(ctx.Payload.Trim());
            return fired
                ? WorkQueueOutcome.Success($"prefired TimeManager task '{ctx.Payload.Trim()}'.")
                : WorkQueueOutcome.Failed($"no waiting TimeManager task is named '{ctx.Payload.Trim()}'.");
        }

        // ---- the store -------------------------------------------------------------------------

        private void LoadStore()
        {
            lock (storeGate)
            {
                items.Clear();
                if (!File.Exists(storePath)) return;
                try
                {
                    string text = File.ReadAllText(storePath, Encoding.UTF8);
                    var loaded = Newtonsoft.Json.JsonConvert.DeserializeObject<List<WorkItem>>(text, JsonSettings);
                    if (loaded != null)
                    {
                        foreach (var item in loaded)
                        {
                            if (item == null || string.IsNullOrEmpty(item.Id) || string.IsNullOrEmpty(item.Handler)) continue;
                            items.Add(item);
                        }
                    }
                }
                catch
                {
                    // A corrupt store must not stop the service: start empty and let the next save
                    // rewrite it (the damaged bytes are not deleted here, they are overwritten).
                    items.Clear();
                }
            }
        }

        private void SaveStoreLocked()
        {
            try
            {
                Directory.CreateDirectory(dataDirectory);
                string json = Newtonsoft.Json.JsonConvert.SerializeObject(items, Formatting.Indented, JsonSettings);
                string temp = storePath + ".tmp";
                File.WriteAllText(temp, json, new UTF8Encoding(false));
                if (File.Exists(storePath)) File.Replace(temp, storePath, null);
                else File.Move(temp, storePath);
            }
            catch { }
        }

        public int ItemCount() { lock (storeGate) return items.Count; }

        public Dictionary<string, int> StateCounts()
        {
            lock (storeGate) return WorkQueueRules.CountsByState(items);
        }

        public List<WorkItem> Snapshot(string? queue = null, string? state = null, int limit = 100)
        {
            if (limit <= 0) limit = 100;
            if (limit > 500) limit = 500;
            lock (storeGate)
            {
                IEnumerable<WorkItem> source = items;
                if (!string.IsNullOrWhiteSpace(queue))
                    source = source.Where(i => string.Equals(i.Queue, queue, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(state))
                    source = source.Where(i => string.Equals(i.State, state, StringComparison.OrdinalIgnoreCase));
                return source.OrderByDescending(i => i.Priority)
                    .ThenBy(i => i.CreatedAtUtc)
                    .Take(limit)
                    .ToList();
            }
        }

        public WorkItem? FindItem(string? id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            lock (storeGate) return items.FirstOrDefault(i => string.Equals(i.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        // ---- submit ----------------------------------------------------------------------------

        /// <summary>
        /// Adds one work item. The handler must be one this build allows (IsHandlerRegistered);
        /// a dedupe key that is already live returns the LIVE item instead of adding a second one
        /// (alreadyLive = true). Every failure is a message, never an exception.
        /// </summary>
        public WorkItem? Enqueue(string queue, string handler, string payload, int priority, string? dedupeKey,
            int maxAttempts, string? createdBy, out string? error, out bool alreadyLive)
        {
            alreadyLive = false;
            error = null;
            if (!WorkQueueRules.TryNormalizeQueue(queue, out string queueName, out error)) return null;
            if (!WorkQueueRules.TryNormalizeHandler(handler, out string handlerName, out error)) return null;
            if (!IsHandlerRegistered(handlerName))
            {
                error = $"No handler named '{handlerName}' is registered in this build. GET /workqueue/handlers lists the allowed names.";
                return null;
            }
            if (!WorkQueueRules.TryValidatePayload(payload, out string body, out error)) return null;
            if (!WorkQueueRules.TryNormalizeDedupeKey(dedupeKey, out string? key, out error)) return null;
            if (!WorkQueueRules.IsValidPriority(priority))
            {
                error = $"'priority' must be between {WorkQueueRules.MinPriority} and {WorkQueueRules.MaxPriority}.";
                return null;
            }
            if (!WorkQueueRules.IsValidMaxAttempts(maxAttempts))
            {
                error = $"'maxAttempts' must be between {WorkQueueRules.MinAttempts} and {WorkQueueRules.MaxAttemptsCap}.";
                return null;
            }

            lock (storeGate)
            {
                if (key != null)
                {
                    var live = items.FirstOrDefault(i => i.DedupeKey != null
                        && string.Equals(i.DedupeKey, key, StringComparison.Ordinal)
                        && WorkQueueRules.IsLiveState(i.State));
                    if (live != null) { alreadyLive = true; return live; }
                }
                if (items.Count >= WorkQueueRules.MaxItems)
                {
                    PruneFinishedLocked();
                    if (items.Count >= WorkQueueRules.MaxItems)
                    {
                        error = $"The queue holds its maximum of {WorkQueueRules.MaxItems} items; finish or purge some first.";
                        return null;
                    }
                }
                DateTime now = DateTime.UtcNow;
                var item = new WorkItem
                {
                    Id = WorkQueueRules.NewId(),
                    Queue = queueName,
                    Handler = handlerName,
                    Payload = body,
                    Priority = priority,
                    DedupeKey = key,
                    MaxAttempts = maxAttempts,
                    Attempts = 0,
                    State = WorkItemStates.Queued,
                    NotBeforeUtc = now,
                    CreatedAtUtc = now,
                    CreatedBy = string.IsNullOrWhiteSpace(createdBy) ? null : createdBy!.Trim(),
                };
                items.Add(item);
                SaveStoreLocked();
                return item;
            }
        }

        private void PruneFinishedLocked()
        {
            var finished = items.Where(i => WorkQueueRules.IsFinalState(i.State))
                .OrderBy(i => i.FinishedAtUtc ?? i.CreatedAtUtc)
                .ToList();
            int excess = finished.Count - WorkQueueRules.MaxFinishedRetained;
            for (int i = 0; i < excess; i++) items.Remove(finished[i]);
        }

        // ---- manage ----------------------------------------------------------------------------

        /// <summary>Withdraws a QUEUED item. False with a reason when it is leased or already final.</summary>
        public bool Cancel(string? id, out string? error)
        {
            error = null;
            lock (storeGate)
            {
                var item = items.FirstOrDefault(i => string.Equals(i.Id, (id ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
                if (item == null) { error = "No work item has that id."; return false; }
                if (!WorkQueueRules.CanCancel(item.State))
                {
                    error = $"That item is {item.State} and cannot be cancelled (only a queued item can).";
                    return false;
                }
                item.State = WorkItemStates.Cancelled;
                item.FinishedAtUtc = DateTime.UtcNow;
                item.LeasedBy = null;
                item.LeaseExpiresUtc = null;
                SaveStoreLocked();
                return true;
            }
        }

        /// <summary>Puts a dead (or cancelled) item back in the queue with a fresh attempt budget.</summary>
        public bool Retry(string? id, out string? error)
        {
            error = null;
            lock (storeGate)
            {
                var item = items.FirstOrDefault(i => string.Equals(i.Id, (id ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
                if (item == null) { error = "No work item has that id."; return false; }
                if (!WorkQueueRules.CanRetry(item.State))
                {
                    error = $"That item is {item.State} and cannot be retried (only a dead or cancelled item can).";
                    return false;
                }
                item.State = WorkItemStates.Queued;
                item.Attempts = 0;
                item.NotBeforeUtc = DateTime.UtcNow;
                item.LeasedBy = null;
                item.LeaseExpiresUtc = null;
                item.FinishedAtUtc = null;
                item.LastError = null;
                SaveStoreLocked();
                return true;
            }
        }

        /// <summary>Removes FINISHED items (succeeded / dead / cancelled), optionally one queue's.</summary>
        public int Purge(string? queue, string? state)
        {
            lock (storeGate)
            {
                var victims = items.Where(i => WorkQueueRules.IsFinalState(i.State)
                        && (string.IsNullOrWhiteSpace(queue) || string.Equals(i.Queue, queue, StringComparison.OrdinalIgnoreCase))
                        && (string.IsNullOrWhiteSpace(state) || string.Equals(i.State, state, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                foreach (var victim in victims) items.Remove(victim);
                if (victims.Count > 0) SaveStoreLocked();
                return victims.Count;
            }
        }

        // ---- the worker loop -------------------------------------------------------------------

        private void StartWorkerLoop()
        {
            var token = lifetime.Token;
            _ = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await RunOnceAsync(token);
                    }
                    catch (Exception ex) { try { await ServiceLogError(ex, "Work Queue worker pass failed."); } catch { } }
                    try { await Task.Delay(pollMilliseconds, token); } catch (OperationCanceledException) { break; }
                }
            });
        }

        /// <summary>One pass: claim the next due item (or reclaim an expired lease) and run it.</summary>
        internal async Task<bool> RunOnceAsync(CancellationToken token)
        {
            Interlocked.Increment(ref passes);
            WorkItem? claimed;
            bool reclaimed;
            string worker = "workqueue-worker-" + Environment.ProcessId;
            lock (storeGate)
            {
                DateTime now = DateTime.UtcNow;
                claimed = WorkQueueRules.SelectNext(items, now, out reclaimed);
                if (claimed == null) return false;
                if (reclaimed)
                {
                    // The previous holder's lease ran out: count it as an attempt that failed, so
                    // an item that kills its worker every time eventually dead-letters.
                    claimed.Attempts = Math.Max(claimed.Attempts + 1, 1);
                    claimed.LastError = $"The lease held by '{claimed.LeasedBy ?? "a worker"}' expired before the item finished.";
                }
                if (!IsHandlerRegistered(claimed.Handler))
                {
                    claimed.State = WorkItemStates.Dead;
                    claimed.FinishedAtUtc = now;
                    claimed.LastError = $"No handler named '{claimed.Handler}' is registered in this build.";
                    Interlocked.Increment(ref deadTotal);
                    SaveStoreLocked();
                    return false;
                }
                claimed.State = WorkItemStates.Leased;
                claimed.LeasedBy = worker;
                claimed.StartedAtUtc = now;
                claimed.LastAttemptAtUtc = now;
                claimed.LeaseExpiresUtc = now.AddSeconds(leaseSeconds);
                claimed.Attempts += 1;
                SaveStoreLocked();
            }
            Interlocked.Increment(ref claimedTotal);
            await ExecuteClaimAsync(claimed, worker, token);
            return true;
        }

        /// <summary>Runs one claimed item's handler and records its outcome.</summary>
        internal async Task ExecuteClaimAsync(WorkItem claimed, string worker, CancellationToken token)
        {
            var handler = FindHandler(claimed.Handler);
            WorkQueueOutcome outcome;
            if (handler == null)
            {
                outcome = WorkQueueOutcome.Failed($"No handler named '{claimed.Handler}' is registered in this build.");
            }
            else
            {
                var ctx = new WorkQueueHandlerContext
                {
                    ItemId = claimed.Id,
                    Queue = claimed.Queue,
                    Handler = claimed.Handler,
                    Payload = claimed.Payload,
                    Attempt = claimed.Attempts,
                    Worker = worker,
                    ClaimedAtUtc = claimed.StartedAtUtc ?? DateTime.UtcNow,
                };
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    cts.CancelAfter(TimeSpan.FromSeconds(leaseSeconds));
                    Task<WorkQueueOutcome> run = handler(ctx);
                    Task finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(leaseSeconds), cts.Token));
                    outcome = ReferenceEquals(finished, run)
                        ? await run
                        : WorkQueueOutcome.RetryLater($"The handler did not finish within {leaseSeconds}s; the lease expired.");
                }
                catch (Exception ex)
                {
                    // An exception is treated as transient: retried with backoff to the attempt cap.
                    outcome = WorkQueueOutcome.RetryLater("The handler threw: " + ex.Message);
                }
            }
            RecordOutcome(claimed.Id, outcome);
        }

        internal void RecordOutcome(string id, WorkQueueOutcome outcome)
        {
            lock (storeGate)
            {
                var item = items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));
                if (item == null) return;
                DateTime now = DateTime.UtcNow;
                item.LeasedBy = null;
                item.LeaseExpiresUtc = null;
                if (outcome.Ok)
                {
                    item.State = WorkItemStates.Succeeded;
                    item.FinishedAtUtc = now;
                    item.LastError = null;
                    item.Result = WorkQueueRules.Clamp(outcome.Message, WorkQueueRules.MaxResultLength);
                    Interlocked.Increment(ref completedTotal);
                }
                else if (outcome.Transient && item.Attempts < item.MaxAttempts)
                {
                    item.State = WorkItemStates.Queued;
                    item.LastError = WorkQueueRules.Clamp(outcome.Message, WorkQueueRules.MaxErrorLength);
                    double jitterFraction = jitter.NextDouble() * 0.25;
                    item.NotBeforeUtc = WorkQueueRules.NextNotBeforeUtc(now, item.Attempts, jitterFraction);
                }
                else
                {
                    item.State = WorkItemStates.Dead;
                    item.FinishedAtUtc = now;
                    item.LastError = WorkQueueRules.Clamp(outcome.Message, WorkQueueRules.MaxErrorLength);
                    Interlocked.Increment(ref deadTotal);
                }
                PruneFinishedLocked();
                SaveStoreLocked();
            }
        }
    }
}
