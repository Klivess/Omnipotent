using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAgent.Models;
using System.Collections.Concurrent;

namespace Omnipotent.Services.KliveAgent
{
    public class KliveAgentBackgroundTasks
    {
        private readonly KliveAgent agentService;
        private readonly ConcurrentDictionary<string, AgentBackgroundTaskInfo> tasks = new();
        private readonly ConcurrentDictionary<string, CancellationTokenSource> cancellationTokens = new();
        private readonly ConcurrentDictionary<string, Task> running = new();
        private readonly CancellationToken serviceToken;

        /// <summary>The message a task stopped by KliveAgent stopping or restarting is recorded with.</summary>
        internal const string StoppedByServiceMessage = "Stopped because KliveAgent stopped or restarted (background tasks do not resume across restarts).";

        /// <param name="serviceToken">The service's token: every task stops when it is cancelled, where a task
        /// used to run on unseen and uncancellable after KliveAgent restarted.</param>
        public KliveAgentBackgroundTasks(KliveAgent agentService, CancellationToken serviceToken = default)
        {
            this.agentService = agentService;
            this.serviceToken = serviceToken;
        }

        /// <summary>
        /// Stops every task still running and waits up to <paramref name="wait"/> for them to record how they
        /// ended, so the instance that replaces this one reads their final records.
        /// </summary>
        public async Task StopAllAsync(TimeSpan wait)
        {
            foreach (var cts in cancellationTokens.Values)
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
            }
            var tasks = running.Values.ToArray();
            if (tasks.Length == 0) return;
            try { await Task.WhenAll(tasks).WaitAsync(wait); } catch { }
        }

        public async Task InitializeAsync()
        {
            var dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentBackgroundTasksDirectory);
            if (!Directory.Exists(dir))
            {
                await agentService.GetDataHandler().CreateDirectory(dir);
                return;
            }

            // Restore persisted task history so GetAllTasks/GetActiveTasks survive a restart. A task
            // still marked Running was interrupted by the restart — background C# ran partway with
            // side effects, so it cannot be safely resumed. Mark it orphaned (Failed) rather than
            // silently losing it or pretending it's still alive.
            int loaded = 0, orphaned = 0;
            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    var info = await agentService.GetDataHandler().ReadAndDeserialiseDataFromFile<AgentBackgroundTaskInfo>(file);
                    if (info == null || string.IsNullOrWhiteSpace(info.TaskId)) continue;
                    if (info.Status == AgentTaskStatus.Running)
                    {
                        info.Status = AgentTaskStatus.Failed;
                        info.ErrorMessage = "Interrupted by an Omnipotent restart (background tasks do not resume across restarts).";
                        info.CompletedAt = DateTime.UtcNow;
                        await PersistTaskAsync(info);
                        orphaned++;
                    }
                    tasks[info.TaskId] = info;
                    loaded++;
                }
                catch { }
            }
            if (loaded > 0)
                agentService.ServiceLog($"Restored {loaded} background task record(s){(orphaned > 0 ? $"; {orphaned} were interrupted by a restart and marked failed" : "")}.");
        }

        public string SpawnTask(string description, string code) => SpawnTask(description, code, null);

        /// <param name="startedBy">The run whose script starts this one, which may do and schedule what that run may.</param>
        /// <param name="readOutside">Whether that run had read outside content, which what this script schedules goes by.</param>
        /// <param name="earlierOutside">Whether what that run saves is unreviewed, so that what this script saves is too.</param>
        internal string SpawnTask(string description, string code, V2.V2RunAuthority? startedBy, bool readOutside = false, bool earlierOutside = false)
        {
            var authority = startedBy?.ForSpawnedScript(description);
            // The record (a file, and GET /kliveagent/tasks) keeps the script with any secret in it masked;
            // the task below runs the script as written.
            var guard = agentService.SecretGuard;
            var taskInfo = new AgentBackgroundTaskInfo
            {
                Description = description,
                Code = guard.MaskText(code)!,
            };

            var cts = CancellationTokenSource.CreateLinkedTokenSource(serviceToken);
            tasks[taskInfo.TaskId] = taskInfo;
            cancellationTokens[taskInfo.TaskId] = cts;

            // Persist at spawn (Running state) so a restart can SEE an interrupted task and mark it
            // orphaned, rather than losing it — the finally block only persists terminal states.
            _ = PersistTaskAsync(taskInfo);

            var work = Task.Run(async () =>
            {
                try
                {
                    var globals = new ScriptGlobals(agentService, cts.Token) { Authority = authority, ReadOutside = readOutside || KliveAgentOutsideContent.ScriptBringsOutsideText(code), EarlierOutside = earlierOutside };
                    // JavaScript, like every script KliveAgent writes (C# scripts were retired on 22 Nov 2026).
                    var result = await KliveAgentJsEngine.RunOnceAsync(code, globals, TimeSpan.FromHours(24));

                    taskInfo.Result = guard.MaskText(result.Output)!;
                    taskInfo.ErrorMessage = guard.MaskText(result.ErrorMessage)!;
                    taskInfo.CompletedAt = DateTime.UtcNow;
                    // A stopped script returns its result rather than throwing.
                    if (cts.IsCancellationRequested)
                    {
                        MarkCancelled(taskInfo);
                        return;
                    }
                    taskInfo.Status = result.Success ? AgentTaskStatus.Completed : AgentTaskStatus.Failed;

                    // Notify Klives on completion. Only the masked record goes to Discord, clipped: what the
                    // script printed can hold a secret, and the DM is kept by a third party.
                    try
                    {
                        var statusEmoji = result.Success ? "✅" : "❌";
                        await agentService.ExecuteServiceMethod<Services.KliveBot_Discord.KliveBotDiscord>(
                            "SendMessageToKlives",
                            $"{statusEmoji} KliveAgent background task finished: {Clip(guard.MaskText(description), 200)}\n"
                            + Clip(result.Success ? taskInfo.Result : taskInfo.ErrorMessage, 1500));
                    }
                    catch { }
                }
                catch (OperationCanceledException)
                {
                    MarkCancelled(taskInfo);
                }
                catch (Exception ex)
                {
                    taskInfo.Status = AgentTaskStatus.Failed;
                    taskInfo.ErrorMessage = guard.MaskText(ex.Message)!;
                    taskInfo.CompletedAt = DateTime.UtcNow;
                }
                finally
                {
                    await PersistTaskAsync(taskInfo);
                    await agentService.ReportSkippedAsync(authority);
                    cancellationTokens.TryRemove(taskInfo.TaskId, out _);
                    try { cts.Dispose(); } catch { }
                }
            });
            running[taskInfo.TaskId] = work;
            _ = work.ContinueWith(_ => running.TryRemove(taskInfo.TaskId, out var _), TaskScheduler.Default);

            agentService.ServiceLog($"Background task spawned: {description} (ID: {taskInfo.TaskId})");
            return taskInfo.TaskId;
        }

        private void MarkCancelled(AgentBackgroundTaskInfo taskInfo)
        {
            taskInfo.Status = AgentTaskStatus.Cancelled;
            taskInfo.CompletedAt ??= DateTime.UtcNow;
            if (serviceToken.IsCancellationRequested) taskInfo.ErrorMessage = StoppedByServiceMessage;
        }

        private static string Clip(string? text, int max)
        {
            text ??= string.Empty;
            return text.Length <= max ? text : text[..max] + "…";
        }

        public bool CancelTask(string taskId)
        {
            if (cancellationTokens.TryGetValue(taskId, out var cts))
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
                if (tasks.TryGetValue(taskId, out var task))
                {
                    task.Status = AgentTaskStatus.Cancelled;
                    task.CompletedAt = DateTime.UtcNow;
                }
                return true;
            }
            return false;
        }

        public List<AgentBackgroundTaskInfo> GetAllTasks()
        {
            return tasks.Values.OrderByDescending(t => t.CreatedAt).ToList();
        }

        public List<AgentBackgroundTaskInfo> GetActiveTasks()
        {
            return tasks.Values.Where(t => t.Status == AgentTaskStatus.Running).OrderByDescending(t => t.CreatedAt).ToList();
        }

        private async Task PersistTaskAsync(AgentBackgroundTaskInfo taskInfo)
        {
            try
            {
                var path = Path.Combine(
                    OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentBackgroundTasksDirectory),
                    $"{taskInfo.TaskId}.json");
                await agentService.GetDataHandler().SerialiseObjectToFile(path, taskInfo);
            }
            catch { }
        }
    }
}
