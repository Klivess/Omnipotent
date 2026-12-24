using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Services.Demiurge.Stimulus
{
    /// <summary>Runtime arming outcome for a hook (not persisted — recomputed on each ArmAll).</summary>
    public enum HookArmState
    {
        /// <summary>Actively observing its source (a live timer/watcher, or a wired push source).</summary>
        Armed,
        /// <summary>Known source kind, but no standing resource is needed (pure push: webhook/inter-agent/klives).</summary>
        Passive,
        /// <summary>Could not arm — its source is unavailable or misconfigured. The hook will never fire.</summary>
        Error,
    }

    /// <summary>Per-hook arm status surfaced to Klives (UI) and the Commander (list_stimulus_hooks).</summary>
    public sealed record HookArmInfo(HookArmState State, string Detail);

    /// <summary>Lightweight inbound-mail event shape the email adapter matches against (decoupled from KliveMail models).</summary>
    public sealed class InboundMailStimulus
    {
        public string To { get; init; } = "";
        public string From { get; init; } = "";
        public string Subject { get; init; } = "";
        public string BodyPreview { get; init; } = "";
        // Local part of the To address (the mailbox the message belongs to); empty when To has no '@'.
        public string Mailbox { get; init; } = "";
    }

    /// <summary>Lightweight inbound-Discord event shape the discord adapter matches against.</summary>
    public sealed class InboundDiscordStimulus
    {
        public string ChannelId { get; init; } = "";
        public string AuthorId { get; init; } = "";
        public string AuthorName { get; init; } = "";
        public string Content { get; init; } = "";
        public bool IsPrivate { get; init; }
        // Set by the source wiring for KliveBot's own messages, which never wake a hook. Other bots' and webhooks' do.
        public bool IsOwnMessage { get; init; }
    }

    /// <summary>
    /// Built-in stimulus source adapters (§5.2). Each adapter observes a source and calls
    /// <see cref="StimulusBus.IngestAsync"/> for the hook it belongs to.
    ///
    /// Standing-resource sources (timer, file-watch, screen-diff, script, process-exit) get one
    /// live adapter per hook. Push sources fall in two groups:
    ///   * webhook / inter-agent / klives — routed in directly via <see cref="IngestForHookAsync"/>;
    ///     they hold no standing resource (Passive).
    ///   * email / discord — fan out from a single shared subscription to KliveMail / the Discord
    ///     bot, wired by the service through <see cref="MailSource"/> / <see cref="DiscordSource"/>.
    ///
    /// The manager arms one adapter per enabled hook and re-arms on hook CRUD, tracking a per-hook
    /// <see cref="HookArmInfo"/> so an inert hook (source unavailable, bad path) is visible rather
    /// than silently doing nothing.
    /// </summary>
    public class StimulusAdapterManager : IDisposable
    {
        /// <summary>What a hook's own loop counts as. Otherwise it stays the work of the web request that switched it on.</summary>
        internal static readonly WorkTag WatchWork = WorkMeter.TagFor(nameof(Demiurge), "Watching for changes");

        private readonly StimulusBus bus;
        private readonly StimulusHookStore hooks;
        private readonly Action<string> log;

        // Live per-hook resources so re-arming can tear the old one down.
        private readonly ConcurrentDictionary<string, IDisposable> live = new(StringComparer.Ordinal);
        // Per-hook arm outcome, surfaced to the UI / Commander.
        private readonly ConcurrentDictionary<string, HookArmInfo> armInfo = new(StringComparer.Ordinal);
        private readonly CancellationTokenSource cts = new();
        private readonly object armLock = new();

        // Shared push-source subscriptions (one per source, fanned out to all matching hooks).
        private IDisposable? mailSubscription;
        private IDisposable? discordSubscription;

        // Enabled email/discord hooks with their specs parsed, refreshed by every ArmAll.
        private sealed record PushHook(StimulusHookRecord Hook, JObject Spec);
        private volatile IReadOnlyList<PushHook> pushHooks = Array.Empty<PushHook>();
        // Per-hook burst limiter for inbound mail/Discord, so a flood becomes a few summarised stimuli.
        private readonly ConcurrentDictionary<string, HookEventCoalescer> pushCoalescers = new(StringComparer.Ordinal);

        /// <summary>
        /// Largest batched payload. StimulusAgent shows triage the first 2,000 characters only, and
        /// a match beyond that would be rejected unseen.
        /// </summary>
        internal const int MaxBatchPayloadChars = 1900;
        /// <summary>Overrides the pause between batches of one hook (tests only).</summary>
        internal TimeSpan? BatchGapOverride { get; set; }
        /// <summary>Whether Klives lets this Steward run host code. Script hooks run C# in this process, so
        /// they stop while it is off and start again when it is back on. Null means the setting cannot be read
        /// just now: a running script goes on, and <see cref="RecheckScriptHooks"/> settles it later. Unset
        /// means allowed.</summary>
        public Func<string, bool?>? HostShellAllowed { get; set; }
        // Stewards with a script hook whose last answer was not "allowed", with that answer.
        private readonly ConcurrentDictionary<string, HeldAnswer> heldScripts = new(StringComparer.Ordinal);
        private readonly record struct HeldAnswer(bool? Allowed);

        /// <summary>Clock the event batching runs on (replaced in tests only).</summary>
        internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        private TimerFireLedger? timerLedger;
        /// <summary>Where timer hooks record the last occurrence they delivered (null = the Stimulus directory).</summary>
        public string? TimerLedgerPath { get; set; }

        // Screen-diff dependencies (set by the service when the desktop subsystem is up).
        public ContainerDesktopManager? Desktops { get; set; }
        public StewardStore? Stewards { get; set; }
        public StewardArtifactStore? Artifacts { get; set; }

        /// <summary>Subscribe-to-inbound-mail factory (set by the service when KliveMail is up). Returns an unsubscribe token.</summary>
        public Func<Func<InboundMailStimulus, Task>, IDisposable>? MailSource { get; set; }
        /// <summary>Subscribe-to-inbound-Discord factory (set by the service when the Discord bot is up). Returns an unsubscribe token.</summary>
        public Func<Func<InboundDiscordStimulus, Task>, IDisposable>? DiscordSource { get; set; }

        public StimulusAdapterManager(StimulusBus bus, StimulusHookStore hooks, Action<string> log)
        {
            this.bus = bus;
            this.hooks = hooks;
            this.log = log ?? (_ => { });
        }

        /// <summary>Runtime arm status for a hook, or null if it isn't currently armed (disabled/removed).</summary>
        public HookArmInfo? GetArmInfo(string hookID) => armInfo.TryGetValue(hookID, out var info) ? info : null;

        /// <summary>Arms adapters for every currently-enabled hook (called on boot and after CRUD).</summary>
        public void ArmAll()
        {
            // Boot, hook CRUD and the mail/Discord/desktop wiring all call this, possibly at once.
            lock (armLock)
            {
                var wanted = new Dictionary<string, StimulusHookRecord>(StringComparer.Ordinal);
                foreach (var h in hooks.AllHooks().Where(h => h.Enabled))
                    if (!wanted.TryAdd(h.HookID, h))
                        log($"Hook {h.HookID} (Steward {h.StewardID}) duplicates another hook's ID — only the first is armed.");

                // Disarm hooks that no longer exist / were disabled.
                foreach (var id in live.Keys.ToList())
                    if (!wanted.ContainsKey(id) && live.TryRemove(id, out var d))
                    {
                        try { d.Dispose(); } catch { }
                        armInfo.TryRemove(id, out _);
                    }

                // One answer per Steward for this pass, so its script hooks are all judged alike.
                heldScripts.Clear();
                foreach (var stewardID in wanted.Values.Where(h => h.SourceKind == "script").Select(h => h.StewardID).Distinct())
                    if ((HostShellAllowed == null ? true : HostShellAllowed(stewardID)) is var allowed && allowed != true)
                        heldScripts[stewardID] = new HeldAnswer(allowed);

                // Arm newly-seen hooks, and retry the ones that could not arm last time: their
                // source (KliveMail, Discord, the desktop subsystem) may have come up since. A running
                // script whose Steward lost the host shell goes through Arm too, which stops it.
                foreach (var hook in wanted.Values)
                    if (!live.ContainsKey(hook.HookID)
                        || (hook.SourceKind == "script" && heldScripts.TryGetValue(hook.StewardID, out var held) && held.Allowed == false)
                        || (armInfo.TryGetValue(hook.HookID, out var info) && info.State == HookArmState.Error))
                        Arm(hook);

                // Inbound mail/Discord fan out from this snapshot instead of re-reading every hook file per event.
                pushHooks = wanted.Values
                    .Where(h => h.SourceKind is "email" or "discord")
                    .Select(h => new PushHook(h, ParseSpec(h.SourceSpecJson)))
                    .ToList();
                foreach (var id in pushCoalescers.Keys.ToList())
                    if (!pushHooks.Any(p => p.Hook.HookID == id) && pushCoalescers.TryRemove(id, out var c))
                        c.Dispose();

                // Attach/detach the shared push-source subscriptions to match demand.
                EnsureSharedSubscriptions(wanted.Values);
            }
        }

        /// <summary>Asks again about the script hooks the host-shell answer holds, and re-arms when it has
        /// changed: a settings file that was only locked, or repaired by hand, raises no event of its own.
        /// Costs nothing while no hook is held.</summary>
        public void RecheckScriptHooks()
        {
            if (cts.IsCancellationRequested) return;
            foreach (var (stewardID, held) in heldScripts)
                if (HostShellAllowed?.Invoke(stewardID) != held.Allowed)
                {
                    ArmAll();
                    return;
                }
        }

        private void Arm(StimulusHookRecord hook)
        {
            if (live.TryRemove(hook.HookID, out var previous))
                try { previous.Dispose(); } catch { }
            try
            {
                IDisposable resource = hook.SourceKind switch
                {
                    "timer" => ArmTimer(hook),
                    "file-watch" => ArmFileWatch(hook),
                    "script" => ArmScript(hook),
                    "screen-diff" => ArmScreenDiff(hook),
                    "process-exit" => ArmProcessExit(hook),
                    // Fan-out push sources: no per-hook resource; the shared subscription dispatches
                    // to every matching hook. Arm-state reflects whether the source is wired.
                    "email" => SetArm(hook, MailSource != null ? HookArmState.Armed : HookArmState.Error,
                        MailSource != null ? "Observing inbound mail (KliveMail)." : "KliveMail unavailable — email hook will never fire."),
                    "discord" => SetArm(hook, DiscordSource != null ? HookArmState.Armed : HookArmState.Error,
                        DiscordSource != null ? "Observing Discord messages." : "Discord bot unavailable — discord hook will never fire."),
                    // Direct-route push sources: the service/routes call IngestForHookAsync.
                    "webhook" or "inter-agent" or "klives" => SetArm(hook, HookArmState.Passive, "Push source — delivered directly when the event arrives."),
                    _ => SetArm(hook, HookArmState.Error, $"Unknown source kind '{hook.SourceKind}' — nothing observes it."),
                };
                live[hook.HookID] = resource;
            }
            catch (Exception ex)
            {
                log($"Failed to arm hook {hook.HookID} ({hook.SourceKind}): {ex.Message}");
                armInfo[hook.HookID] = new HookArmInfo(HookArmState.Error, $"Arm failed: {ex.Message}");
                live[hook.HookID] = new NoopToken();
            }
        }

        /// <summary>Records arm status and returns a no-op resource (used by sources with no standing handle).</summary>
        private NoopToken SetArm(StimulusHookRecord hook, HookArmState state, string detail)
        {
            var info = new HookArmInfo(state, detail);
            // ArmAll retries inert hooks every time it runs: say so once, not on every retry.
            bool known = armInfo.TryGetValue(hook.HookID, out var before) && before == info;
            armInfo[hook.HookID] = info;
            if (state == HookArmState.Error && !known) log($"Hook {hook.HookID} ({hook.SourceKind}) inert: {detail}");
            return new NoopToken();
        }

        // ── timer ──
        private IDisposable ArmTimer(StimulusHookRecord hook)
        {
            var spec = ParseSpec(hook.SourceSpecJson);
            int seconds = spec["intervalSeconds"]?.Value<int?>() ?? 3600;
            seconds = Math.Clamp(seconds, 5, 365 * 24 * 60 * 60);
            DateTime firstRunUtc = hook.CreatedAt.ToUniversalTime().AddSeconds(seconds);
            if (spec["firstRunUtc"] is JToken firstToken)
            {
                if (firstToken.Type != JTokenType.String
                    || !DateTimeOffset.TryParse(firstToken.Value<string>(), System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                        out var parsed))
                    return SetArm(hook, HookArmState.Error,
                        "timer firstRunUtc must be an ISO-8601 timestamp, e.g. 2026-07-14T09:00:00Z.");
                firstRunUtc = parsed.UtcDateTime;
            }

            var ledger = timerLedger ??= new TimerFireLedger(TimerLedgerPath ?? Path.Combine(
                OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeStimulusDirectory), "timer-last-fired.json"), log);
            var timer = new RecurringTimerToken(hook, firstRunUtc, TimeSpan.FromSeconds(seconds),
                payload => bus.IngestAsync(hook, payload), ledger, log, cts.Token);
            armInfo[hook.HookID] = new HookArmInfo(HookArmState.Armed,
                $"Fires every {seconds}s, anchored at {firstRunUtc:O}; an occurrence missed while the server was down emits one catch-up event after restart.");
            return timer;
        }

        // ── file-watch ──
        private IDisposable ArmFileWatch(StimulusHookRecord hook)
        {
            var spec = ParseSpec(hook.SourceSpecJson);
            string requestedPath = spec["path"]?.Value<string>() ?? "";
            if (string.IsNullOrWhiteSpace(requestedPath))
                return SetArm(hook, HookArmState.Error, "No 'path' in spec — nothing to watch.");
            string path;
            try { path = ResolveStewardWatchPath(hook.StewardID, requestedPath); }
            catch (Exception ex) { return SetArm(hook, HookArmState.Error, ex.Message); }
            bool isFile = File.Exists(path);
            if (!isFile && !Directory.Exists(path))
                return SetArm(hook, HookArmState.Error, $"Watched Steward path does not exist: {requestedPath}");
            string watchDirectory = isFile ? Path.GetDirectoryName(path)! : path;
            var watcher = new FileSystemWatcher(watchDirectory)
            {
                Filter = isFile ? Path.GetFileName(path) : "*",
                EnableRaisingEvents = true,
                IncludeSubdirectories = !isFile,
            };
            // An npm install or git checkout raises thousands of events: gather them into one
            // summarised stimulus per burst (and at most one every 30 s) instead of a triage call
            // and a wake per event.
            var coalescer = new HookEventCoalescer(
                gatherDelay: TimeSpan.FromSeconds(3), minGap: BatchGapOverride ?? TimeSpan.FromSeconds(30), maxPerHour: 30,
                maxItems: 25, maxBacklog: 400, fits: batch => FileWatchPayload(requestedPath, batch).Length <= MaxBatchPayloadChars,
                // No supersession key: each batch lists different events, so a later one must not replace it.
                flush: batch => bus.IngestAsync(hook, FileWatchPayload(requestedPath, batch)),
                log: msg => log($"File-watch hook {hook.HookID}: {msg}"), parentToken: cts.Token, utcNow: () => UtcNow());
            string root = StewardWorkspaceLocator.HostRoot(hook.StewardID);
            FileSystemEventHandler handler = (_, e) =>
            {
                try
                {
                    if (!isFile && IsNoisyWorkspacePath(Path.GetRelativePath(watchDirectory, e.FullPath))) return;
                    string relative = Path.GetRelativePath(root, e.FullPath).Replace('\\', '/');
                    _ = coalescer.AddAsync($"File {e.ChangeType}: /project/{relative}");
                }
                catch (Exception ex) { log($"File-watch hook {hook.HookID} ingest failed: {ex.Message}"); }
            };
            watcher.Created += handler; watcher.Changed += handler; watcher.Deleted += handler;
            armInfo[hook.HookID] = new HookArmInfo(HookArmState.Armed,
                $"Watching {requestedPath}{(isFile ? "" : " recursively")} in the shared Steward workspace; bursts are summarised into one event (node_modules, .git and .klive are ignored).");
            return new ActionDisposable(() =>
            {
                try { watcher.Dispose(); } catch { }
                coalescer.Dispose();
            });
        }

        // Dependency, VCS and runtime-state folders churn constantly and are never what a hook watches for
        // (unless the hook watches inside one, in which case they are not below the watched folder).
        private static readonly string[] NoisyWorkspaceFolders = { "node_modules", ".git", ".klive" };

        internal static bool IsNoisyWorkspacePath(string relativeToWatchedFolder)
        {
            foreach (var segment in relativeToWatchedFolder.Split('/', '\\'))
                if (NoisyWorkspaceFolders.Contains(segment, StringComparer.OrdinalIgnoreCase)) return true;
            return false;
        }

        internal static string FileWatchPayload(string watchedPath, CoalescedBatch batch)
        {
            if (batch.Total == 1 && batch.Items.Count == 1) return LateNote(batch) + batch.Items[0];
            var sb = new System.Text.StringBuilder(OmittedNote(batch, "file events", "the folder")).Append(LateNote(batch));
            sb.Append($"{batch.Total} file events under {watchedPath}:");
            foreach (var item in batch.Items) sb.Append("\n- ").Append(item);
            return sb.ToString();
        }

        // Leads the payload, so triage neither misses it nor rejects the batch on the listed events alone.
        private static string OmittedNote(CoalescedBatch batch, string what, string source) => batch.Omitted == 0 ? "" :
            $"INCOMPLETE LIST: {batch.Omitted} more {what} arrived than could be listed. The unlisted ones may match the criterion, "
            + $"so confirm if it could apply to them; whoever handles this should check {source} directly.\n";

        // The envelope is stamped when the batch goes out, so a batch the limits held back would
        // otherwise be read as having just happened.
        private static string LateNote(CoalescedBatch batch)
        {
            if (batch.TakenUtc - batch.OldestUtc <= TimeSpan.FromMinutes(1)) return "";
            string from = Minute(batch.OldestUtc), to = Minute(batch.NewestUtc);
            string when = from == to ? $"at {from}"
                : $"between {from} and {(batch.OldestUtc.Date == batch.NewestUtc.Date ? to[11..] : to)}";
            return $"Arrived {when} UTC; delivered late because of the hook's rate limit.\n";

            static string Minute(DateTime utc) => utc.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }

        private static string ResolveStewardWatchPath(string stewardID, string requestedPath)
        {
            string root = Path.GetFullPath(StewardWorkspaceLocator.HostRoot(stewardID));
            string relative = requestedPath.Replace('\\', '/').Trim();
            if (relative.Equals("/project", StringComparison.Ordinal)) relative = "";
            else if (relative.StartsWith("/project/", StringComparison.Ordinal)) relative = relative[9..];
            else if (Path.IsPathRooted(requestedPath))
                throw new InvalidOperationException("file-watch paths must be relative to /project, not an arbitrary host path.");
            string full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
            string rel = Path.GetRelativePath(root, full);
            if (Path.IsPathRooted(rel) || rel == ".."
                || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException("file-watch path escapes the shared Steward workspace.");
            return full;
        }

        internal static DateTime NextTimerOccurrence(DateTime anchorUtc, TimeSpan period, DateTime nowUtc)
        {
            if (period <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(period));
            anchorUtc = anchorUtc.ToUniversalTime();
            nowUtc = nowUtc.ToUniversalTime();
            if (nowUtc < anchorUtc) return anchorUtc;
            long periodsElapsed = (nowUtc.Ticks - anchorUtc.Ticks) / period.Ticks + 1;
            return anchorUtc.AddTicks(checked(period.Ticks * periodsElapsed));
        }

        /// <summary>
        /// The occurrence a timer should catch up on at arm time, or null. That is the latest
        /// occurrence at or before now, unless the ledger shows it (or a later one) was already
        /// delivered, or the hook did not exist yet when it was due. With no ledger entry the
        /// occurrence may have been missed, so it is delivered (at least once).
        /// </summary>
        internal static DateTime? TimerCatchUpOccurrence(DateTime anchorUtc, TimeSpan period, DateTime nowUtc,
            DateTime? lastFiredUtc, DateTime createdAtUtc)
        {
            anchorUtc = anchorUtc.ToUniversalTime();
            nowUtc = nowUtc.ToUniversalTime();
            if (nowUtc < anchorUtc) return null;
            DateTime latest = NextTimerOccurrence(anchorUtc, period, nowUtc) - period;
            if (lastFiredUtc is DateTime last) return last.ToUniversalTime() >= latest ? null : latest;
            return latest < createdAtUtc.ToUniversalTime() ? null : latest;
        }

        // Task.Delay rejects anything over ~49.7 days, and timers may be a year apart.
        private static readonly TimeSpan MaxTimerWait = TimeSpan.FromDays(1);

        internal static async Task DelayUntilAsync(DateTime dueUtc, CancellationToken ct)
        {
            while (true)
            {
                TimeSpan remaining = dueUtc - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) return;
                await Task.Delay(remaining > MaxTimerWait ? MaxTimerWait : remaining, ct);
            }
        }

        /// <summary>Non-overlapping, wall-clock-anchored recurring timer with one catch-up delivery
        /// for an occurrence missed during downtime. The last delivered occurrence is recorded so a
        /// restart does not deliver it again.</summary>
        private sealed class RecurringTimerToken : IDisposable
        {
            private readonly CancellationTokenSource cancellation;
            private readonly Task loop;

            public RecurringTimerToken(StimulusHookRecord hook, DateTime firstRunUtc, TimeSpan period,
                Func<string, Task> emit, TimerFireLedger ledger, Action<string> log, CancellationToken parentToken)
            {
                cancellation = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
                loop = Task.Run(() => RunAsync(hook, firstRunUtc, period, emit, ledger, log, cancellation.Token));
            }

            private static async Task RunAsync(StimulusHookRecord hook, DateTime anchorUtc, TimeSpan period,
                Func<string, Task> emit, TimerFireLedger ledger, Action<string> log, CancellationToken ct)
            {
                WorkMeter.Enter(WatchWork);
                try
                {
                    async Task EmitSafely(DateTime occurrence, string payload)
                    {
                        try
                        {
                            await emit(payload);
                            ledger.Record(hook.HookID, occurrence);
                        }
                        catch (Exception ex) { log($"Timer hook {hook.HookID} ingest failed: {ex.Message}"); }
                    }

                    DateTime now = DateTime.UtcNow;
                    DateTime next = now >= anchorUtc ? NextTimerOccurrence(anchorUtc, period, now) : anchorUtc;
                    if (TimerCatchUpOccurrence(anchorUtc, period, now, ledger.Get(hook.HookID), hook.CreatedAt) is DateTime missedOccurrence)
                        await EmitSafely(missedOccurrence, $"Timer catch-up fired for scheduled occurrence {missedOccurrence:O} after startup/downtime (schedule anchor {anchorUtc:O}, interval {period.TotalSeconds:0}s).");

                    while (!ct.IsCancellationRequested)
                    {
                        await DelayUntilAsync(next, ct);
                        DateTime scheduled = next;
                        await EmitSafely(scheduled, $"Timer fired for scheduled occurrence {scheduled:O} ({period.TotalSeconds:0}s interval).");
                        next = scheduled.Add(period);
                        while (next <= DateTime.UtcNow) next = next.Add(period);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) { log($"Timer hook {hook.HookID} ingest failed: {ex.Message}"); }
            }

            public void Dispose()
            {
                cancellation.Cancel();
                cancellation.Dispose();
                _ = loop.Exception;
            }
        }

        // ── screen-diff (pixel-diff gate over a container desktop, §5.3) ──
        private IDisposable ArmScreenDiff(StimulusHookRecord hook)
        {
            if (Desktops == null || Stewards == null || Artifacts == null || !OperatingSystem.IsWindows())
                return SetArm(hook, HookArmState.Error, "Desktop subsystem unavailable — screen-diff cannot observe.");
            if (!ScreenDiffAdapter.TryParseSpec(hook.SourceSpecJson, out var settings, out var specError))
                return SetArm(hook, HookArmState.Error, "Invalid screen-diff spec: " + specError);
            armInfo[hook.HookID] = new HookArmInfo(HookArmState.Armed,
                $"Watching a container desktop for changes (every {settings.IntervalSeconds}s, at most one event per {settings.CooldownSeconds}s).");
            return new ScreenDiffAdapter(hook, settings, bus, Desktops, Stewards, Artifacts, log,
                onFault: error => armInfo[hook.HookID] = new HookArmInfo(HookArmState.Error,
                    "The screen watcher stopped, so this hook never fires: " + FirstLine(error)));
        }

        // ── Commander-authored C# script adapter (§5.2) ──
        private IDisposable ArmScript(StimulusHookRecord hook)
        {
            if (heldScripts.TryGetValue(hook.StewardID, out var held))
                return SetArm(hook, HookArmState.Error, held.Allowed == false
                    ? "Host code is off for this Steward (AllowHostShell is off, or its settings file is damaged), so this script hook does not run. It starts by itself when that changes."
                    : "This Steward's settings could not be read, so it is not known whether it may run host code. The script hook starts by itself once they can be read.");
            var spec = ParseSpec(hook.SourceSpecJson);
            string script = spec["script"]?.Value<string>() ?? "";
            int poll = spec["pollSeconds"]?.Value<int?>() ?? 30;
            if (string.IsNullOrWhiteSpace(script))
                return SetArm(hook, HookArmState.Error, "No 'script' in spec — nothing to poll.");
            armInfo[hook.HookID] = new HookArmInfo(HookArmState.Armed, $"Polling a C# script every {poll}s.");
            return new StimulusScriptAdapter(hook, script, poll,
                emit: payload => bus.IngestAsync(hook, payload),
                log: log,
                // The script compiles in the background; one that does not compile will never poll.
                onCompileFailed: error => armInfo[hook.HookID] = new HookArmInfo(HookArmState.Error,
                    "The script does not compile, so this hook never fires: " + FirstLine(error)));
        }

        // ── process-exit (poll a named process / pid; emit on the running→exited edge) ──
        private IDisposable ArmProcessExit(StimulusHookRecord hook)
        {
            var spec = ParseSpec(hook.SourceSpecJson);
            string processName = spec["processName"]?.Value<string>() ?? "";
            int? pid = spec["pid"]?.Value<int?>();
            int poll = Math.Max(2, spec["pollSeconds"]?.Value<int?>() ?? 10);
            if (string.IsNullOrWhiteSpace(processName) && pid == null)
                return SetArm(hook, HookArmState.Error, "Provide 'processName' or 'pid' to watch.");

            string label = pid != null ? $"pid {pid}" : $"process '{processName}'";
            bool wasRunning = IsProcessRunning(processName, pid);
            int polling = 0;
            var timer = new System.Threading.Timer(async _ =>
            {
                WorkMeter.Enter(WatchWork);
                // Triage can outlast the poll interval; an overlapping tick would see the old
                // wasRunning and report the same exit again.
                if (Interlocked.Exchange(ref polling, 1) == 1) return;
                try
                {
                    bool running = IsProcessRunning(processName, pid);
                    bool exited = wasRunning && !running;
                    wasRunning = running;
                    if (exited)
                        await bus.IngestAsync(hook, $"Process exited: {label}.", supersessionKey: hook.HookID);
                }
                catch (Exception ex) { log($"Process-exit hook {hook.HookID} poll failed: {ex.Message}"); }
                finally { Volatile.Write(ref polling, 0); }
            }, null, TimeSpan.FromSeconds(poll), TimeSpan.FromSeconds(poll));
            armInfo[hook.HookID] = new HookArmInfo(HookArmState.Armed, $"Watching {label} for exit (every {poll}s).");
            return timer;
        }

        private static bool IsProcessRunning(string processName, int? pid)
        {
            try
            {
                if (pid != null)
                {
                    try { Process.GetProcessById(pid.Value); return true; }
                    catch (ArgumentException) { return false; }
                }
                return Process.GetProcessesByName(processName).Length > 0;
            }
            catch { return false; }
        }

        // ── shared push-source subscriptions (email / discord) ──
        private void EnsureSharedSubscriptions(IEnumerable<StimulusHookRecord> enabledHooks)
        {
            bool wantMail = MailSource != null && enabledHooks.Any(h => h.SourceKind == "email");
            bool wantDiscord = DiscordSource != null && enabledHooks.Any(h => h.SourceKind == "discord");

            if (wantMail && mailSubscription == null)
                mailSubscription = MailSource!(OnMailAsync);
            else if (!wantMail && mailSubscription != null) { try { mailSubscription.Dispose(); } catch { } mailSubscription = null; }

            if (wantDiscord && discordSubscription == null)
                discordSubscription = DiscordSource!(OnDiscordAsync);
            else if (!wantDiscord && discordSubscription != null) { try { discordSubscription.Dispose(); } catch { } discordSubscription = null; }
        }

        private const string MailOmittedNote = "Subject/body omitted from durable history; inspect the canonical mailbox with klivemail op:list_messages or op:wait_for_code.";

        private async Task OnMailAsync(InboundMailStimulus mail)
        {
            foreach (var push in pushHooks)
            {
                var hook = push.Hook;
                if (hook.SourceKind != "email") continue;
                try
                {
                    if (!MailMatches(push.Spec, mail)) continue;
                    // The durable stimulus exists only to wake the owner. Verification codes and
                    // reset links stay in KliveMail and are fetched through the live native tools;
                    // putting a body/subject into the event journal would leak short-lived secrets
                    // into CSV exports, digests and RAG. Triage gets a masked excerpt beside it, which
                    // is kept nowhere: To and a forgeable From alone say nothing about the content.
                    // Anyone can mail a watched address, so a flood is limited per hook: the first
                    // mail goes straight through and later ones are summarised together.
                    await PushCoalescer(hook.HookID, PushCoalescerKind.Mail).AddAsync($"To: {mail.To}\nFrom: {mail.From}", MailExcerpt(mail));
                }
                catch (Exception ex) { log($"Email hook {hook.HookID} ingest failed: {ex.Message}"); }
            }
        }

        private async Task OnDiscordAsync(InboundDiscordStimulus msg)
        {
            // The bot's own posts (a Commander reporting progress) must not wake a hook, or the
            // hook can feed itself. Other bots and webhooks count: a hook may watch for exactly those.
            if (msg.IsOwnMessage) return;
            foreach (var push in pushHooks)
            {
                var hook = push.Hook;
                if (hook.SourceKind != "discord") continue;
                try
                {
                    if (!DiscordRouteMatches(push.Spec, msg)) continue;
                    string where = msg.IsPrivate ? "DM" : $"channel {msg.ChannelId}";
                    await PushCoalescer(hook.HookID, PushCoalescerKind.Discord)
                        .AddAsync($"Discord message in {where} from {msg.AuthorName} ({msg.AuthorId}):\n{Truncate(msg.Content, 800)}");
                }
                catch (Exception ex) { log($"Discord hook {hook.HookID} ingest failed: {ex.Message}"); }
            }
        }

        private enum PushCoalescerKind { Mail, Discord }

        private HookEventCoalescer PushCoalescer(string hookID, PushCoalescerKind kind) =>
            pushCoalescers.GetOrAdd(hookID, id => kind == PushCoalescerKind.Mail
                ? new HookEventCoalescer(TimeSpan.Zero, minGap: BatchGapOverride ?? TimeSpan.FromSeconds(30), maxPerHour: 20,
                    maxItems: 20, maxBacklog: 200, fits: batch => MailPayload(batch).Length <= MaxBatchPayloadChars,
                    flush: batch => FlushPushAsync(id, batch, MailPayload, MailTriageContext(batch)),
                    log: m => log($"Email hook {id}: {m}"), parentToken: cts.Token, utcNow: () => UtcNow())
                : new HookEventCoalescer(TimeSpan.Zero, minGap: BatchGapOverride ?? TimeSpan.FromSeconds(10), maxPerHour: 60,
                    maxItems: 25, maxBacklog: 200, fits: batch => DiscordPayload(batch).Length <= MaxBatchPayloadChars,
                    flush: batch => FlushPushAsync(id, batch, DiscordPayload),
                    log: m => log($"Discord hook {id}: {m}"), parentToken: cts.Token, utcNow: () => UtcNow()));

        private Task FlushPushAsync(string hookID, CoalescedBatch batch, Func<CoalescedBatch, string> payload, string? triageContext = null)
        {
            // Read the hook from the current snapshot: it may have been deleted or disabled meanwhile.
            var hook = pushHooks.FirstOrDefault(p => p.Hook.HookID == hookID)?.Hook;
            // No supersession key: each batch holds different messages, so a later one must not replace it.
            return hook == null ? Task.CompletedTask : bus.IngestAsync(hook, payload(batch), triageContext: triageContext);
        }

        // A link's path and query can sign someone in, so only its host is shown. An amount keeps its
        // number, because a criterion may ask about it; other numbers may be one-time codes.
        private static readonly Regex LinkPath = new(@"(?<host>\bhttps?://[^\s/?#<>""']+)[/?#][^\s<>""']*",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex CodeLike = new(@"(?<![\p{Sc}\w.,-])(?:\d{2,4}(?:[ -]\d{2,4})+|(?=[\w-]*\d)\w[\w-]{3,})(?!\w)",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // Newsletter-style mail pads its first line with these; they would use up the excerpt, or split a code.
        private static readonly Regex Invisible = new(@"[\p{Cf}\u034F]+", RegexOptions.CultureInvariant | RegexOptions.Compiled);

        // The triage prompt explains both marks, so missing text is never read as "does not match".
        internal const string CutMark = "… [cut]";
        internal const string NoTextMark = "[no readable text]";

        private static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - CutMark.Length)] + CutMark;

        /// <summary>One mail as triage sees it: one line, with anything that could be a code or a sign-in link masked.</summary>
        internal static string MailExcerpt(InboundMailStimulus mail)
        {
            static string Masked(string? text, int max)
            {
                const int most = 4000;
                text ??= "";
                bool partial = text.Length > most;
                if (partial) text = text[..most];
                text = Regex.Replace(Invisible.Replace(text, ""), @"\s+", " ").Trim();
                text = CodeLike.Replace(LinkPath.Replace(text, "${host}/[link]"), "[code]");
                return Cut(partial ? text + CutMark : text, max);
            }
            string body = Masked(mail.BodyPreview, StimulusAgent.MaxEmailContextLength);
            return $"Subject: {Masked(mail.Subject, 200)} | From: {Truncate(mail.From ?? "", 100)} | Body: {(body.Length > 0 ? body : NoTextMark)}";
        }

        /// <summary>The batch's mails share the room evenly, so one late in a burst is judged on its content too.</summary>
        internal static string? MailTriageContext(CoalescedBatch batch)
        {
            if (batch.Contexts.Count == 0) return null;
            const int room = StimulusAgent.MaxEmailContextLength - 200, least = 90;
            var shown = batch.Contexts.Take(room / least).ToList();
            int unshown = batch.Total - shown.Count;
            // First, so the cap can never cut it off.
            string note = unshown > 0 ? $"({unshown} more mails are not shown here; confirm if the criterion could apply to them)\n" : "";
            return note + string.Join("\n", shown.Select(c => Cut(c, room / shown.Count - 2)));
        }

        internal static string MailPayload(CoalescedBatch batch)
        {
            if (batch.Total == 1 && batch.Items.Count == 1) return $"{LateNote(batch)}Email received.\n{batch.Items[0]}\n{MailOmittedNote}";
            var sb = new System.Text.StringBuilder(OmittedNote(batch, "emails", "the mailbox")).Append(LateNote(batch));
            sb.Append($"{batch.Total} emails received.");
            foreach (var item in batch.Items) sb.Append("\n---\n").Append(item);
            return sb.Append('\n').Append(MailOmittedNote).ToString();
        }

        internal static string DiscordPayload(CoalescedBatch batch)
        {
            if (batch.Total == 1 && batch.Items.Count == 1) return LateNote(batch) + batch.Items[0];
            var sb = new System.Text.StringBuilder(OmittedNote(batch, "Discord messages", "the channel")).Append(LateNote(batch));
            sb.Append($"{batch.Total} Discord messages:");
            foreach (var item in batch.Items) sb.Append("\n---\n").Append(item);
            return sb.ToString();
        }

        // Optional spec filters — empty spec matches everything (the criterion still triages).
        private static bool MailMatches(JObject spec, InboundMailStimulus mail)
        {
            string? to = spec["to"]?.Value<string>();
            string? from = spec["from"]?.Value<string>();
            string? subj = spec["subjectContains"]?.Value<string>();
            if (!string.IsNullOrWhiteSpace(to) && mail.To.IndexOf(to, StringComparison.OrdinalIgnoreCase) < 0) return false;
            if (!string.IsNullOrWhiteSpace(from) && mail.From.IndexOf(from, StringComparison.OrdinalIgnoreCase) < 0) return false;
            if (!string.IsNullOrWhiteSpace(subj) && mail.Subject.IndexOf(subj, StringComparison.OrdinalIgnoreCase) < 0) return false;
            string? mailbox = spec["mailbox"]?.Value<string>();
            // Live mail sources populate Mailbox from the To address; derive it as a fallback so
            // mailbox filters keep working even for sources that only carry To.
            string effectiveMailbox = string.IsNullOrEmpty(mail.Mailbox) ? MailboxOf(mail.To) : mail.Mailbox;
            if (!string.IsNullOrWhiteSpace(mailbox) && effectiveMailbox.IndexOf(mailbox, StringComparison.OrdinalIgnoreCase) < 0) return false;
            string? body = spec["bodyContains"]?.Value<string>();
            // bodyContains matches the body/preview the mail source already delivers (KliveMail
            // BodyText, falling back to stripped HTML); the full message body is not fetched here.
            if (!string.IsNullOrWhiteSpace(body) && mail.BodyPreview.IndexOf(body, StringComparison.OrdinalIgnoreCase) < 0) return false;
            return true;
        }

        /// <summary>Local part of a To address — the mailbox the message belongs to (empty when there is no '@').</summary>
        internal static string MailboxOf(string? toAddress)
        {
            string to = toAddress ?? "";
            int at = to.IndexOf('@');
            return at > 0 ? to[..at] : to;
        }

        // Channel and author are routing scope. Content recognition belongs in StimulusAgent so
        // rejection is observable and the hook's natural-language criterion is actually reached.
        private static bool DiscordRouteMatches(JObject spec, InboundDiscordStimulus msg)
        {
            string? channelId = spec["channelId"]?.Value<string>();
            string? authorId = spec["authorId"]?.Value<string>();
            if (!string.IsNullOrWhiteSpace(channelId) && msg.ChannelId != channelId) return false;
            if (!string.IsNullOrWhiteSpace(authorId) && msg.AuthorId != authorId) return false;
            return true;
        }

        /// <summary>
        /// Push-source entry point: a webhook body, an inter-agent message, or a Klives message
        /// routed to a specific hook. The service's routes/hooks call this.
        /// </summary>
        public Task IngestForHookAsync(string stewardID, string hookID, string payload, List<string>? artifactIDs = null)
        {
            var hook = hooks.Get(stewardID, hookID);
            if (hook == null) return Task.CompletedTask;
            return bus.IngestAsync(hook, payload, artifactIDs);
        }

        private static JObject ParseSpec(string json)
        {
            try
            {
                // JObject.Parse would turn ISO-8601 strings such as firstRunUtc into date tokens.
                using var reader = new JsonTextReader(new StringReader(string.IsNullOrWhiteSpace(json) ? "{}" : json))
                    { DateParseHandling = DateParseHandling.None };
                var spec = JObject.Load(reader);
                while (reader.Read()) { } // like JObject.Parse, reject trailing content
                return spec;
            }
            catch { return new JObject(); }
        }

        private static string Truncate(string s, int max) => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max] + "…");

        private static string FirstLine(string s) => Truncate((s ?? "").Split('\n')[0].Trim(), 300);

        private sealed class NoopToken : IDisposable { public void Dispose() { } }

        public void Dispose()
        {
            cts.Cancel();
            try { mailSubscription?.Dispose(); } catch { }
            try { discordSubscription?.Dispose(); } catch { }
            foreach (var c in pushCoalescers.Values) c.Dispose();
            pushCoalescers.Clear();
            foreach (var d in live.Values) { try { d.Dispose(); } catch { } }
            live.Clear();
            armInfo.Clear();
        }
    }

    /// <summary>A batch of raw events gathered by <see cref="HookEventCoalescer"/>: the distinct
    /// events listed, how many events it stands for in all, how many of those are not listed
    /// because the backlog was full, when the oldest and newest listed events arrived, and when
    /// the batch was put together.</summary>
    internal sealed record CoalescedBatch(IReadOnlyList<string> Items, int Total, int Omitted,
        DateTime OldestUtc, DateTime NewestUtc, DateTime TakenUtc)
    {
        /// <summary>What triage may see about the listed events but no record may keep, one entry per event.</summary>
        public IReadOnlyList<string> Contexts { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Turns a burst of raw events for one hook into a few summarised ingests. Pending events go
    /// out oldest first after an optional gather delay; a batch takes at most <c>maxItems</c> and
    /// only what <c>fits</c>, and the rest waits for the next batch. Only one batch is in flight,
    /// batches are at least <c>minGap</c> apart and at most <c>maxPerHour</c> an hour, and repeats
    /// of a pending event are listed once. Events beyond <c>maxBacklog</c> distinct pending ones
    /// are only counted, and the next batch reports them as omitted. When nothing is pending or
    /// throttled the first event goes out on the caller's await, so a quiet source behaves as if
    /// it were unbatched.
    /// </summary>
    internal sealed class HookEventCoalescer : IDisposable
    {
        private readonly TimeSpan gatherDelay, minGap;
        private readonly int maxPerHour, maxItems, maxBacklog;
        private readonly Func<CoalescedBatch, bool> fits;
        private readonly Func<CoalescedBatch, Task> flush;
        private readonly Action<string> log;
        private readonly Func<DateTime> utcNow;
        private readonly CancellationTokenSource cts;

        private readonly object gate = new();
        private readonly List<string> pending = new();
        // How often each pending event occurred, and when it first and last did.
        private readonly Dictionary<string, (int Count, DateTime FirstUtc, DateTime LastUtc)> arrivals = new(StringComparer.Ordinal);
        // Repeats of a pending event are listed once, but each brings its own context.
        private readonly Dictionary<string, List<string>> contexts = new(StringComparer.Ordinal);
        private const int MaxContextsPerItem = 20;
        private readonly Queue<DateTime> recentFlushes = new();
        private int pendingOmitted;
        private DateTime firstPendingUtc, lastFlushUtc = DateTime.MinValue;
        private bool pumping, disposed;

        public HookEventCoalescer(TimeSpan gatherDelay, TimeSpan minGap, int maxPerHour, int maxItems, int maxBacklog,
            Func<CoalescedBatch, bool> fits, Func<CoalescedBatch, Task> flush, Action<string> log, CancellationToken parentToken,
            Func<DateTime>? utcNow = null)
        {
            this.gatherDelay = gatherDelay;
            this.minGap = minGap;
            this.maxPerHour = Math.Max(1, maxPerHour);
            this.maxItems = Math.Max(1, maxItems);
            this.maxBacklog = Math.Max(this.maxItems, maxBacklog);
            this.fits = fits;
            this.flush = flush;
            this.log = log ?? (_ => { });
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
            cts = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
        }

        public Task AddAsync(string item, string? context = null)
        {
            TimeSpan wait;
            lock (gate)
            {
                if (disposed) return Task.CompletedTask;
                DateTime now = utcNow();
                if (pending.Count == 0) firstPendingUtc = now;
                if (arrivals.TryGetValue(item, out var seen)) arrivals[item] = (seen.Count + 1, seen.FirstUtc, now);
                else if (pending.Count < maxBacklog) { pending.Add(item); arrivals[item] = (1, now, now); }
                else pendingOmitted++;
                if (context != null && arrivals.ContainsKey(item))
                {
                    if (!contexts.TryGetValue(item, out var kept)) contexts[item] = kept = new();
                    if (kept.Count < MaxContextsPerItem) kept.Add(context);
                }
                if (pumping) return Task.CompletedTask;
                pumping = true;
                wait = WaitLocked(now);
            }
            if (wait > TimeSpan.Zero)
            {
                _ = Task.Run(() => PumpAsync(inline: false));
                return Task.CompletedTask;
            }
            return PumpAsync(inline: true);
        }

        // How long until the pending batch may go out.
        private TimeSpan WaitLocked(DateTime now)
        {
            while (recentFlushes.Count > 0 && now - recentFlushes.Peek() >= TimeSpan.FromHours(1)) recentFlushes.Dequeue();
            TimeSpan wait = gatherDelay - (now - firstPendingUtc);
            TimeSpan sinceLast = now - lastFlushUtc;
            if (minGap - sinceLast > wait) wait = minGap - sinceLast;
            if (recentFlushes.Count >= maxPerHour)
            {
                TimeSpan untilSlot = recentFlushes.Peek().AddHours(1) - now;
                if (untilSlot > wait) wait = untilSlot;
            }
            return wait;
        }

        // Takes the oldest pending events that fit one batch (always at least one) and leaves the rest pending.
        private CoalescedBatch TakeBatchLocked(DateTime now)
        {
            var items = new List<string> { pending[0] };
            // Events are pending in order of arrival, so the first one is the oldest.
            var first = arrivals[pending[0]];
            var batch = new CoalescedBatch(items, pendingOmitted + first.Count, pendingOmitted, first.FirstUtc, first.LastUtc, now);
            while (items.Count < maxItems && items.Count < pending.Count)
            {
                string next = pending[items.Count];
                var arrival = arrivals[next];
                var larger = batch with
                {
                    Total = batch.Total + arrival.Count,
                    NewestUtc = arrival.LastUtc > batch.NewestUtc ? arrival.LastUtc : batch.NewestUtc,
                };
                items.Add(next);
                if (!fits(larger)) { items.RemoveAt(items.Count - 1); break; }
                batch = larger;
            }
            pending.RemoveRange(0, items.Count);
            var batchContexts = new List<string>();
            foreach (var item in items)
            {
                arrivals.Remove(item);
                if (contexts.Remove(item, out var kept)) batchContexts.AddRange(kept);
            }
            pendingOmitted = 0;
            return batch with { Contexts = batchContexts };
        }

        private async Task PumpAsync(bool inline)
        {
            try
            {
                while (true)
                {
                    TimeSpan wait;
                    lock (gate)
                    {
                        if (disposed) { pumping = false; return; }
                        wait = WaitLocked(utcNow());
                    }
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, cts.Token);

                    CoalescedBatch batch;
                    lock (gate)
                    {
                        if (disposed || pending.Count == 0) { pumping = false; return; }
                        lastFlushUtc = utcNow();
                        batch = TakeBatchLocked(lastFlushUtc);
                        recentFlushes.Enqueue(lastFlushUtc);
                    }

                    try { await flush(batch); }
                    catch (Exception ex) { log($"ingest failed: {ex.Message}"); }

                    lock (gate)
                        if (disposed || pending.Count == 0) { pumping = false; return; }
                    // Events that were left over or arrived during the flush wait out the gap in the background, not on the caller.
                    if (inline)
                    {
                        _ = Task.Run(() => PumpAsync(inline: false));
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                lock (gate) pumping = false;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                pending.Clear();
                arrivals.Clear();
                contexts.Clear();
            }
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// The last occurrence each timer hook delivered, kept on disk so a restart catches up only on
    /// an occurrence that was actually missed. Small JSON map, rewritten through a temp file.
    /// </summary>
    internal sealed class TimerFireLedger
    {
        private readonly string path;
        private readonly Action<string> log;
        private readonly object gate = new();
        private readonly Dictionary<string, DateTime> fired = new(StringComparer.Ordinal);
        // Set when an unreadable ledger could not be moved aside: never save over it.
        private readonly bool readOnly;

        public TimerFireLedger(string path, Action<string> log)
        {
            this.path = path;
            this.log = log ?? (_ => { });
            try
            {
                if (File.Exists(path))
                    foreach (var kv in JsonConvert.DeserializeObject<Dictionary<string, DateTime>>(File.ReadAllText(path)) ?? new())
                        fired[kv.Key] = kv.Value.ToUniversalTime();
            }
            catch (Exception ex)
            {
                fired.Clear();
                string bak = path + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + ".bak";
                try { File.Move(path, bak, overwrite: true); }
                catch { readOnly = true; }
                this.log($"Timer ledger could not be read ({ex.Message}); " +
                    (readOnly ? "it is left untouched and catch-ups are not recorded this run." : $"kept as {bak}."));
            }
        }

        public DateTime? Get(string hookID)
        {
            lock (gate) return fired.TryGetValue(hookID, out var at) ? at : null;
        }

        public void Record(string hookID, DateTime occurrenceUtc)
        {
            occurrenceUtc = occurrenceUtc.ToUniversalTime();
            lock (gate)
            {
                if (fired.TryGetValue(hookID, out var previous) && previous >= occurrenceUtc) return;
                fired[hookID] = occurrenceUtc;
                if (readOnly) return;
                string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(tmp, JsonConvert.SerializeObject(fired, Formatting.Indented));
                    File.Move(tmp, path, overwrite: true);
                }
                catch (Exception ex)
                {
                    try { File.Delete(tmp); } catch { }
                    log($"Timer ledger save failed: {ex.Message}");
                }
            }
        }
    }
}
