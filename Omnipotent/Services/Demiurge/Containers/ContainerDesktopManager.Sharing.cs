using System.Collections.Concurrent;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>
    /// How more agents than computers share them: who may start one, whose is stopped for it, what both are told,
    /// and how a computer goes to sleep and comes back. The rules themselves are in <see cref="ComputerSlots"/>.
    /// </summary>
    public partial class ContainerDesktopManager
    {
        /// <summary>How long a call waits for a free computer before its agent is told to go on with something else.</summary>
        internal TimeSpan SlotWait { get; set; } = TimeSpan.FromMinutes(2);
        /// <summary>The same when Klives wakes one from the website, whose request ends after 90 seconds.</summary>
        internal TimeSpan ResumeWait { get; set; } = TimeSpan.FromSeconds(45);
        internal TimeSpan SlotPoll { get; set; } = TimeSpan.FromSeconds(2);
        /// <summary>A computer that works this hard keeps itself awake, but not for ever: a page with a moving
        /// picture works hard too, and nobody is looking at it.</summary>
        private static readonly TimeSpan BusyWithin = TimeSpan.FromMinutes(30);

        /// <summary>Whether a program an agent started in the background still runs on a computer.</summary>
        internal Func<string, bool>? HasBackgroundWork { get; set; }
        /// <summary>Whether an agent that waits still wants a computer: not when it was paused or let go meanwhile.</summary>
        internal Func<string, string, bool>? StillWanted { get; set; }
        /// <summary>Tells the agent working on a computer something now. False when it is not working at the moment;
        /// it then reads it with its next result from that computer.</summary>
        internal Func<DesktopContainerRecord, string, bool>? TellAgent { get; set; }
        /// <summary>Tells an agent that waited that its computer runs, waking it when it is asleep.</summary>
        internal Action<string, string, string>? ComputerReady { get; set; }
        /// <summary>Counts how the sharing goes; null counts nothing.</summary>
        internal ComputerUsage? Usage { get; set; }

        internal ComputerSlots Slots => slots;
        /// <summary>For tests on a real Docker: as if it had this much memory, and so this many places.</summary>
        internal long? MemoryForSlots { get; init; }
        internal Task SleepForTests(DesktopContainerRecord record, string reason, CancellationToken ct) => PutToSleepAsync(record, reason, ct);

        private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> notesForAgent = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, DateTime> useSavedUtc = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, (DateTime At, double? Cpu)> cpuSeen = new(StringComparer.Ordinal);
        private int lineMoving;

        private static string OwnerKeyFor(Steward steward, string agentID) =>
            steward.DesktopAllocation == DesktopAllocationMode.SharedDesktopWithInputLock ? $"{steward.StewardID}/shared" : $"{steward.StewardID}/{agentID}";

        /// <summary>KliveAgent answers Klives and has no work periods, so its computer is free once it stops using it.</summary>
        private static bool HasNoTurns(string stewardID) => stewardID == ExternalDesktopOwners.KliveAgentOwnerID;

        // ── use ─────────────────────────────────────────────────────────────

        private IDisposable UseComputer(DesktopContainerRecord record, string agentID)
        {
            var use = slots.Use(record.ContainerID, OwnerKey(record), agentID, () => DateTime.UtcNow, HasNoTurns(record.StewardID));
            NoteUse(record);
            return new AfterUse(use, () => NoteUse(record));
        }

        private sealed class AfterUse(IDisposable use, Action after) : IDisposable
        {
            public void Dispose() { use.Dispose(); after(); }
        }

        /// <summary>The time of use is right in memory at once, and in the file, which is written in full each time,
        /// to within five minutes.</summary>
        private void NoteUse(DesktopContainerRecord record)
        {
            var now = DateTime.UtcNow;
            record.LastUsedAt = now;
            if (useSavedUtc.TryGetValue(record.ContainerID, out var saved) && now - saved < TimeSpan.FromMinutes(5)) return;
            useSavedUtc[record.ContainerID] = now;
            try { registry.Update(record); }
            catch (Exception ex) { log($"The last use of computer {Short(record.ContainerID)} could not be saved: {ex.Message}"); }
        }

        /// <summary>An agent's work period ended and none follows at once, so its computer may go to someone else.</summary>
        public void AgentTurnEnded(string stewardID, string agentID)
        {
            var now = DateTime.UtcNow;
            slots.EndTurn($"{stewardID}/{agentID}", agentID, now);
            slots.EndTurn($"{stewardID}/shared", agentID, now);
        }

        /// <summary>What an agent should know about its computer and has not been told yet, or "".</summary>
        public string TakeNotes(string containerID)
        {
            if (!notesForAgent.TryRemove(containerID, out var notes)) return "";
            return string.Join("\n", notes.Distinct());
        }

        private void LeaveNote(string containerID, string text) =>
            notesForAgent.GetOrAdd(containerID, _ => new ConcurrentQueue<string>()).Enqueue(text);

        // ── room ────────────────────────────────────────────────────────────

        private sealed record Room(int Slots, List<DesktopContainerRecord> Running, List<(DesktopContainerRecord Record, ComputerSlots.Stoppable Why)> CanStop);

        /// <summary>What runs, and which of it may be stopped for someone else. Null when Docker cannot say how much
        /// it can hold: that is no evidence that it is full.</summary>
        private async Task<Room?> LookForRoomAsync(string? exceptContainerID, CancellationToken ct)
        {
            long memory = await GetDaemonMemoryTotalAsync(ct);
            if (memory <= 0) return null;
            var running = registry.All().Where(r => !r.Lost && !r.Suspended && r.ContainerID != exceptContainerID).ToList();
            var canStop = new List<(DesktopContainerRecord Record, ComputerSlots.Stoppable Why)>();
            foreach (var record in running)
            {
                var now = DateTime.UtcNow;
                var why = slots.MayStop(record, now, HasBackgroundWork);
                if (why == ComputerSlots.Stoppable.No || IsInAction(record)) continue;
                // Klives watching keeps a computer nobody works on awake for him. It does not make a turn longer.
                if (why == ComputerSlots.Stoppable.Free && (KlivesWatches(record)
                    || now - record.LastUsedAt < BusyWithin && await IsBusyAsync(record.ContainerID, ct))) continue;
                canStop.Add((record, why));
            }
            canStop.Sort((a, b) => a.Why != b.Why ? (a.Why == ComputerSlots.Stoppable.Free ? -1 : 1) : a.Record.LastUsedAt.CompareTo(b.Record.LastUsedAt));
            return new Room(DesktopCapacityPolicy.MaxRunningDesktops(memory), running, canStop);
        }

        /// <summary>A download, a build or a render: work whatever the last tool call says. Not knowing does not count: a
        /// host too slow to say would otherwise protect the computers of agents that are done, and take one from an
        /// agent that is not.</summary>
        private async Task<bool> IsBusyAsync(string containerID, CancellationToken ct)
        {
            if (!cpuSeen.TryGetValue(containerID, out var seen) || DateTime.UtcNow - seen.At > TimeSpan.FromSeconds(20))
                cpuSeen[containerID] = seen = (DateTime.UtcNow, await orchestrator.SampleCpuPercentAsync(containerID, ct));
            return seen.Cpu >= DesktopCapacityPolicy.BusyCpuPercent;
        }

        /// <summary>
        /// Makes room for one more running computer, stopping ones nobody is using. False when there is none, or
        /// when what there is belongs to those before this one in line. Starting anyway is what turned a busy host
        /// into an unreachable Docker for every Steward. The caller holds <see cref="admissionGate"/>.
        /// </summary>
        private async Task<bool> TryMakeRoomLockedAsync(string ownerKey, string? requesterContainerID, bool first, CancellationToken ct)
        {
            if (await LookForRoomAsync(requesterContainerID, ct) is not { } room) return true;
            int before = slots.Before(ownerKey, first);
            int free = room.Slots - room.Running.Count;
            if (free > before) return true;
            if (free + room.CanStop.Count <= before) return false;
            int excess = 1 - free;
            foreach (var (victim, why) in room.CanStop)
            {
                if (excess <= 0) break;
                if (!await TryStopForRoomAsync(victim, ct)) continue;
                excess--;
                log($"Computer {Short(victim.ContainerID)} ({OwnerKey(victim)}) stopped to make room for {ownerKey}: {(why == ComputerSlots.Stoppable.TurnOver ? "its turn was over" : "nobody was using it")}; {room.Slots} can run at once.");
            }
            return excess <= 0;
        }

        private async Task<bool> TryStopForRoomAsync(DesktopContainerRecord record, CancellationToken ct)
        {
            var provisionGate = provisioningGates.GetOrAdd(OwnerKey(record), _ => new SemaphoreSlim(1, 1));
            if (!await provisionGate.WaitAsync(0, ct)) return false; // never wait on another owner: no lock cycles
            try
            {
                var actionGate = actionGates.GetOrAdd(record.ContainerID, _ => new SemaphoreSlim(1, 1));
                if (!await actionGate.WaitAsync(0, ct)) return false;
                try
                {
                    if (record.Suspended) return true;
                    // Its agent may have come back to it since the look.
                    var why = slots.MayStop(record, DateTime.UtcNow, HasBackgroundWork);
                    if (why == ComputerSlots.Stoppable.No) return false;
                    if (why == ComputerSlots.Stoppable.TurnOver) Usage?.HandedOver();
                    await PutToSleepAsync(record, why == ComputerSlots.Stoppable.TurnOver
                        ? "your turn was over and other agents were waiting" : "you were not using it and another agent needed one", ct);
                }
                finally { actionGate.Release(); }
            }
            catch (Exception ex)
            {
                log($"Computer {Short(record.ContainerID)} could not be stopped to make room: {ex.Message}");
                return false;
            }
            finally { provisionGate.Release(); }
            NotifyDesktopChanged(record, "suspended");
            return true;
        }

        private async Task<int> SlotCountAsync(CancellationToken ct) => DesktopCapacityPolicy.MaxRunningDesktops(await GetDaemonMemoryTotalAsync(ct));

        // ── the line ────────────────────────────────────────────────────────

        /// <summary>What an agent reads when it has waited long enough.</summary>
        private string DescribePlace(string ownerKey)
        {
            var running = registry.All().Where(r => !r.Lost && !r.Suspended).Select(r => r.ContainerID).ToHashSet(StringComparer.Ordinal);
            int before = slots.Before(ownerKey);
            string wait = slots.ExpectedWait(ownerKey, running, DateTime.UtcNow) is { } expected
                ? $", in about {Minutes(TimeSpan.FromMinutes(Math.Ceiling(expected.TotalMinutes)))} at the latest" : "";
            if (HasNoTurns(ownerKey.Split('/')[0]))
                return $"All {running.Count} computers this server can run are being used by other agents. This one is started as soon as one of them is done{wait}; try again then. Nothing is broken.";
            return $"IN LINE FOR A COMPUTER: all {running.Count} computers this server can run are being used by other agents. "
                + (before == 0 ? "You are next" : $"{before} agent{(before == 1 ? " is" : "s are")} before you")
                + $". Yours is started for you when your turn comes{wait}, and you are told then, or woken if you are asleep. Nothing is broken and "
                + "nothing of yours is lost. Do not ask again: go on with work that needs no computer, or end this work period.";
        }

        /// <summary>Keeps the line moving for as long as somebody is in it.</summary>
        private void KeepLineMoving()
        {
            if (Interlocked.Exchange(ref lineMoving, 1) == 1) return;
            // Not part of the call that happened to start it, whose timing would otherwise get these stages too.
            using (ExecutionContext.SuppressFlow())
                _ = Task.Run(async () =>
                {
                    try
                    {
                        do
                        {
                            try { await MoveLineOnceAsync(supervisionLifetime.Token); }
                            catch (Exception ex) when (!SupervisionStopped) { log($"The line for computers could not be moved on: {ex.Message}"); }
                            await Task.Delay(SlotPoll, supervisionLifetime.Token);
                        }
                        while (slots.Waiting > 0);
                        await MoveLineOnceAsync(supervisionLifetime.Token); // nobody waits any more: whoever was asked to finish may stay
                    }
                    catch (Exception ex) { if (!SupervisionStopped) log($"The line for computers stopped moving: {ex.Message}"); }
                    finally { Volatile.Write(ref lineMoving, 0); }
                    if (slots.Waiting > 0 && !SupervisionStopped) KeepLineMoving();
                });
        }

        /// <summary>One round: starts the computer of the first in line that is not asking itself, or else asks those
        /// who have had one longest to finish.</summary>
        internal async Task MoveLineOnceAsync(CancellationToken ct)
        {
            foreach (var waiting in slots.Absent(DateTime.UtcNow))
                if (StillWanted?.Invoke(waiting.Steward.StewardID, waiting.AgentID) == false) slots.Leave(waiting.Owner);

            if (slots.NextAbsent(DateTime.UtcNow) is { } next)
            {
                Acquired? got;
                try { got = await TryAcquireAsync(next.Steward, next.AgentID, requireVisualReady: true, HasNoTurns(next.Steward.StewardID), offer: true, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    slots.Leave(next.Owner);
                    log($"The computer {next.Owner} was waiting for could not be started: {ex.Message}");
                    ComputerReady?.Invoke(next.Steward.StewardID, next.AgentID, $"Your turn for a computer came, but it could not be started: {ex.Message.TrimEnd('.')}. Your next computer tool tries again.");
                    return;
                }
                if (got != null)
                {
                    slots.Leave(next.Owner);
                    if (got.Created) NotifyDesktopChanged(got.Record, "created");
                    else if (got.Resumed) { NotifyDesktopChanged(got.Record, "resumed"); WelcomeBack(got.Record); }
                    ComputerReady?.Invoke(next.Steward.StewardID, next.AgentID, "Your computer runs: it was your turn in line. "
                        + $"It is kept for you for {Minutes(slots.Lengths.OfferLasts)} and stays yours from your first use until your work period ends. "
                        + "Go on with what you needed it for. If you no longer need it, leave it and the next agent gets it.");
                    return;
                }
            }

            if (await LookForRoomAsync(null, ct) is not { } room) return;
            int free = room.Slots - room.Running.Count + room.CanStop.Count(c => c.Why == ComputerSlots.Stoppable.Free);
            var running = room.Running.ToDictionary(r => r.ContainerID, StringComparer.Ordinal);
            foreach (var note in slots.Review(running.Keys, free, DateTime.UtcNow))
            {
                var record = running[note.ContainerID];
                string text = note.Change switch
                {
                    ComputerSlots.TurnChange.TurnEndsSoon => $"OTHER AGENTS ARE WAITING FOR A COMPUTER. You have had yours for {Minutes(slots.Lengths.TurnLength)}, so it goes to sleep in "
                        + $"{Minutes(note.Left)}, at the next pause in your work. Save what is open and write down where you are. Your files, sign-ins and "
                        + "open pages are kept, and your next computer tool after that puts you in line for another turn.",
                    ComputerSlots.TurnChange.UnusedEndsSoon => $"OTHER AGENTS ARE WAITING FOR A COMPUTER, and yours has not been used for {Minutes(slots.Lengths.UnusedWhileOthersWait)}. It goes to sleep in "
                        + $"{Minutes(note.Left)} unless you use it. Your files, sign-ins and open pages are kept either way.",
                    _ => "Nobody is waiting for a computer any more, so yours stays awake.",
                };
                bool told = false;
                try { told = TellAgent?.Invoke(record, text) == true; }
                catch (Exception ex) { log($"{OwnerKey(record)} could not be told about its computer: {ex.Message}"); }
                if (!told) LeaveNote(record.ContainerID, text);
            }
        }

        private static string Minutes(TimeSpan time) => Math.Max(1, Math.Round(time.TotalMinutes)) is 1 ? "1 minute" : $"{time.TotalMinutes:0} minutes";

        // ── sleeping and waking ─────────────────────────────────────────────

        /// <summary>Stops a computer in place, noting what it had open. The caller holds its gates.</summary>
        private async Task PutToSleepAsync(DesktopContainerRecord record, string reason, CancellationToken ct)
        {
            if (slots.IsHeld(record.ContainerID, DateTime.UtcNow) && slots.MayStop(record, DateTime.UtcNow) != ComputerSlots.Stoppable.TurnOver)
                Usage?.StoppedMidWork();
            List<OpenPage> pages = new();
            try
            {
                var control = DaemonFor(record.ContainerID);
                // Asked afresh: one question put too early, while the computer was starting, has it avoided for 20 seconds.
                await control.HealthAsync(ct, fresh: true);
                pages = ComputerAwareness.OpenPages(await control.GetJsonAsync("/browser/state", "browser-state", ct, timeoutSeconds: 5));
                if (pages.Count > 0 && !(await orchestrator.ExecuteDesktopShellAsync(record.ContainerID, ContainerOrchestrator.MarkPagesForReopening, "/home/agent", 15, idempotent: true, ct)).Stdout.Contains("marked"))
                    pages.Clear();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                pages.Clear();
                log($"Computer {Short(record.ContainerID)} will not reopen its pages: {ex.Message}");
            }
            record.SleptAt = DateTime.UtcNow;
            record.SleepReason = reason;
            record.SleepPages = pages;
            await orchestrator.SuspendContainerAsync(record, ct); // saves the record
            slots.Gone(record.ContainerID);
            notesForAgent.TryRemove(record.ContainerID, out _);
            cpuSeen.TryRemove(record.ContainerID, out _);
            if (transports.TryRemove(record.ContainerID, out var transport)) transport.Dispose();
        }

        /// <summary>Tells the agent what happened to its computer while it was away, and has its browser open the
        /// pages it had.</summary>
        private void WelcomeBack(DesktopContainerRecord record)
        {
            var pages = record.SleepPages ?? new();
            LeaveNote(record.ContainerID, ComputerAwareness.DescribeSleep(record, DateTime.UtcNow));
            (record.SleptAt, record.SleepReason, record.SleepPages) = (null, null, null);
            try { registry.Update(record); }
            catch (Exception ex) { log($"The waking of computer {Short(record.ContainerID)} could not be saved: {ex.Message}"); }
            if (pages.Count == 0) return;
            using (ExecutionContext.SuppressFlow())
                _ = Task.Run(async () =>
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(supervisionLifetime.Token);
                    limit.CancelAfter(TimeSpan.FromMinutes(4));
                    try
                    {
                        await WatchUntilReadyAsync(record, StartWatch.Starting, frameIsEnough: true, limit.Token);
                        await orchestrator.ExecuteDesktopControlAsync(record.ContainerID, ContainerDesktopControlCommand.LaunchBrowser, null, limit.Token);
                    }
                    catch (Exception ex) { if (!SupervisionStopped) log($"The browser of computer {Short(record.ContainerID)} was not reopened after its sleep: {ex.Message}"); }
                });
        }
    }
}
