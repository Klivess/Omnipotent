using DSharpPlus.Entities;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveBot_Discord;
using Omnipotent.Services.KliveGames;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniDefence;

namespace Omnipotent.Klives_Management.General_Analytics
{
    /// <summary>
    /// The files SyncAndStartOmnipotent.bat and the running process share in serverBuild\deploy-state.
    /// The script writes shutdown.request once the pull has passed its checks; the process then stops
    /// every service (so their quit flushes run) and answers with shutdown.done, and only then is it
    /// force-killed. last-deploy.txt records how each deploy ended, and the process reports it.
    /// Write access to this folder is write access to the deployed binaries beside it, so a request
    /// found here carries no more trust than the build itself.
    /// </summary>
    public static class DeployHandshake
    {
        public const string RequestFile = "shutdown.request";
        public const string DoneFile = "shutdown.done";
        public const string StatusFile = "last-deploy.txt";
        public const string BuildLogFile = "last-build.log";
        public const string TreeChangesFile = "tree-changes.txt";
        private const string ReportedFile = "last-deploy.reported";

        public static readonly TimeSpan ServiceStopTimeout = TimeSpan.FromSeconds(90);

        /// <summary>How the last deploy ended, as SyncAndStartOmnipotent.bat recorded it.</summary>
        public sealed class DeployStatus
        {
            /// <summary>running, ok, refused (the tree was not a clean copy of origin/master) or failed.</summary>
            public string Result = string.Empty;
            public string Step = string.Empty;
            public string Detail = string.Empty;
            public string Commit = string.Empty;
            public DateTime RecordedUtc;
            /// <summary>Compiler errors from the build log, when the build was the step that failed.</summary>
            public List<string> BuildErrors = new();
            /// <summary>The first local changes found, when a modified working tree refused the deploy.</summary>
            public List<string> LocalChanges = new();
        }

        /// <summary>Null until a deploy status has been read.</summary>
        public static DeployStatus? LastStatus { get; private set; }

        private static long lastLaunchTicks;

        /// <summary>
        /// Claims the launch of the update script; false while an earlier run is still at work, so the caller
        /// can be told. The script holds its own lock (deploy.lock), which also covers launches that do not
        /// come through here.
        /// </summary>
        public static bool TryBeginLaunch(DateTime nowUtc)
        {
            if (IsUnderWay(LastStatus, nowUtc)) return false;
            long previous = Interlocked.Read(ref lastLaunchTicks);
            if (nowUtc.Ticks - previous < TimeSpan.FromSeconds(15).Ticks) return false;
            return Interlocked.CompareExchange(ref lastLaunchTicks, nowUtc.Ticks, previous) == previous;
        }

        /// <summary>A "running" status older than this belongs to a script that was closed mid-run.</summary>
        public static bool IsUnderWay(DeployStatus? status, DateTime nowUtc) =>
            status?.Result == "running" && nowUtc - status.RecordedUtc < TimeSpan.FromMinutes(5);

        /// <summary>
        /// What a deploy stops. Not KliveGames: quitting it shuts its game servers down, while a server left
        /// running outlives this process and is adopted by the next one.
        /// </summary>
        internal static OmniService[] ServicesToStop(IEnumerable<OmniService> services, OmniService owner) =>
            services.Where(s => s != null && !ReferenceEquals(s, owner) && s is not KliveGames).ToArray();

        /// <summary>
        /// Stops the services, then closes the model ledger. The script ends this process with taskkill /F,
        /// which skips the ProcessExit handler that closes the ledger in any other stop, so calls still running
        /// were in no row and no budget. Closing takes at most ten seconds more, which together with
        /// <see cref="ServiceStopTimeout"/> stays within the 120 the script waits.
        /// </summary>
        internal static async Task<List<string>> StopForDeployAsync(OmniService[] services)
        {
            // The model ledger and the request log also record what the other services do while stopping.
            var unfinished = await GracefulShutdown.StopAllAsync(services, ServiceStopTimeout, last: s => s is KliveLLM or OmniDefence);
            foreach (var llm in services.OfType<KliveLLM>())
            {
                try { await llm.CloseLedgerAsync(); } catch { }
            }
            return unfinished;
        }

        public static string? StateDirectory()
        {
            try
            {
                string script = ExistentialBotUtilities.GetUpdateBotScriptPath();
                return Path.Combine(Path.GetDirectoryName(script)!, "serverBuild", "deploy-state");
            }
            catch { return null; }
        }

        public static DeployStatus? Parse(string text, DateTime recordedUtc)
        {
            var status = new DeployStatus { RecordedUtc = recordedUtc };
            bool any = false;
            foreach (var raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line[..eq].Trim().ToLowerInvariant();
                string value = line[(eq + 1)..].Trim();
                switch (key)
                {
                    case "result": status.Result = value.ToLowerInvariant(); any = true; break;
                    case "step": status.Step = value; break;
                    case "detail": status.Detail = value; break;
                    case "commit": status.Commit = value; break;
                }
            }
            return any ? status : null;
        }

        /// <summary>The distinct compiler and restore errors in a dotnet publish log, at most <paramref name="max"/>.</summary>
        public static List<string> BuildErrors(IEnumerable<string> logLines, int max = 5)
        {
            return logLines
                .Where(l => l.Contains(": error ", StringComparison.OrdinalIgnoreCase))
                .Select(l => l.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(max)
                .ToList();
        }

        /// <summary>
        /// Watches the state folder for the life of the process: reports each new deploy status and,
        /// on a shutdown request, stops every other service and confirms it.
        /// </summary>
        public static async Task WatchAsync(OmniService owner, CancellationToken ct)
        {
            string? dir = StateDirectory();
            if (dir == null) return;
            DateTime lastStatusWrite = DateTime.MinValue;
            bool stopped = false;
            DateTime processStartUtc;
            try { processStartUtc = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(); }
            catch { processStartUtc = DateTime.UtcNow; }

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    string statusPath = Path.Combine(dir, StatusFile);
                    if (File.Exists(statusPath))
                    {
                        DateTime written = File.GetLastWriteTimeUtc(statusPath);
                        if (written != lastStatusWrite)
                        {
                            await ReadAndReportAsync(owner, dir, statusPath, written);
                            lastStatusWrite = written;
                        }
                    }

                    string requestPath = Path.Combine(dir, RequestFile);
                    if (!stopped && File.Exists(requestPath) && File.GetLastWriteTimeUtc(requestPath) < processStartUtc)
                    {
                        // Left behind by a script that was closed mid-run: it is not addressed to this process.
                        try { File.Delete(requestPath); } catch { }
                    }
                    else if (!stopped && File.Exists(requestPath))
                    {
                        stopped = true;
                        string commit = string.Empty;
                        try { commit = File.ReadAllText(requestPath).Trim(); File.Delete(requestPath); } catch { }
                        await owner.ServiceLog($"Deploy{(commit.Length > 0 ? " of " + commit : "")} asked for a clean stop: stopping the services so their pending writes are saved.");
                        var unfinished = await StopForDeployAsync(ServicesToStop(owner.GetActiveServices().ToArray(), owner));
                        string summary = unfinished.Count == 0
                            ? "all stopped"
                            : "still stopping: " + string.Join(", ", unfinished);
                        try { await owner.ServiceLog($"Clean stop for the deploy finished ({summary})."); } catch { }
                        string temp = Path.Combine(dir, DoneFile + ".tmp");
                        File.WriteAllText(temp, summary);
                        File.Move(temp, Path.Combine(dir, DoneFile), overwrite: true);
                    }
                }
                catch (Exception ex)
                {
                    try { await owner.ServiceLogError(ex, "Deploy state could not be read or answered."); } catch { }
                }

                try { await Task.Delay(TimeSpan.FromSeconds(1), ct); } catch { return; }
            }
        }

        private static async Task ReadAndReportAsync(OmniService owner, string dir, string statusPath, DateTime writtenUtc)
        {
            var status = Parse(File.ReadAllText(statusPath), writtenUtc);
            if (status == null) return;
            if (status.Result == "failed" && status.Step.Contains("publish", StringComparison.OrdinalIgnoreCase))
            {
                try { status.BuildErrors = BuildErrors(File.ReadLines(Path.Combine(dir, BuildLogFile))); } catch { }
            }
            if (status.Result == "refused" && status.Step.Contains("working tree", StringComparison.OrdinalIgnoreCase))
            {
                try { status.LocalChanges = File.ReadLines(Path.Combine(dir, TreeChangesFile)).Where(l => l.Trim().Length > 0).Take(10).ToList(); } catch { }
            }
            LastStatus = status;
            if (status.Result == "running") return;

            // Each recorded outcome is reported once, not again on every later start.
            string stamp = writtenUtc.Ticks.ToString();
            string reportedPath = Path.Combine(dir, ReportedFile);
            try { if (File.Exists(reportedPath) && File.ReadAllText(reportedPath).Trim() == stamp) return; } catch { }

            string commit = string.IsNullOrEmpty(status.Commit) ? "" : $" ({status.Commit[..Math.Min(7, status.Commit.Length)]})";
            if (status.Result == "ok")
            {
                await owner.ServiceLog($"Deploy{commit} finished: pulled, built and restarted.");
                MarkReported(reportedPath, stamp);
                return;
            }

            string body = $"**Step:** {status.Step}\n**Why:** {status.Detail}";
            if (status.BuildErrors.Count > 0)
                body += "\n**Build errors:**\n" + string.Join("\n", status.BuildErrors.Select(e => "`" + (e.Length > 300 ? e[..300] + "..." : e) + "`"));
            if (status.LocalChanges.Count > 0)
                body += "\n**Local changes:**\n" + string.Join("\n", status.LocalChanges.Select(c => "`" + c + "`"));
            await owner.ServiceLogError($"Deploy{commit} {status.Result} at '{status.Step}': {status.Detail}");
            _ = SendNoticeAsync(owner, status.Result == "refused" ? "Deploy refused" : "Deploy failed", body, reportedPath, stamp);
        }

        /// <summary>The bot may still be connecting just after a start, so an unsent notice is tried again.</summary>
        private static async Task SendNoticeAsync(OmniService owner, string title, string body, string reportedPath, string stamp)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    var embed = KliveBotDiscord.MakeSimpleEmbed(title, body, DiscordColor.Red);
                    // Null means the bot could not send it.
                    if (await owner.ExecuteServiceMethod<KliveBotDiscord>("SendMessageToKlives", embed) != null)
                    {
                        MarkReported(reportedPath, stamp);
                        return;
                    }
                }
                catch { }
                await Task.Delay(TimeSpan.FromSeconds(30));
            }
        }

        private static void MarkReported(string reportedPath, string stamp)
        {
            try { File.WriteAllText(reportedPath, stamp); } catch { }
        }
    }
}
