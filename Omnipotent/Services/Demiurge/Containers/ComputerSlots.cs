namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>
    /// Who has a computer, for how long, and who is waiting for one.
    ///
    /// A host runs a handful of computers and has more agents than that. Until now a computer counted as free
    /// three minutes after its last use, a time that was itself only written down every five minutes, and
    /// terminal commands did not count at all. So computers were stopped in the middle of work, and whoever
    /// asked when nothing was free was turned away and asked again, and again.
    ///
    /// Now an agent keeps its computer from its first use until its work period ends. When others wait, a turn
    /// lasts <see cref="Times.TurnLength"/>; the agent is told before it ends. Whoever finds nothing free gets a place
    /// in line, and the computer is started for it when its place comes up.
    ///
    /// No Docker and no clock of its own in here: every method takes the time, so all of it can be tested.
    /// </summary>
    public sealed class ComputerSlots
    {
        /// <summary>The lengths of time all of this goes by.</summary>
        public sealed record Times
        {
            /// <summary>How long an agent keeps a computer while others wait. Without anyone waiting there is no limit.</summary>
            public TimeSpan TurnLength { get; init; } = TimeSpan.FromMinutes(30);
            /// <summary>A computer held but not touched for this long is asked back when others wait.</summary>
            public TimeSpan UnusedWhileOthersWait { get; init; } = TimeSpan.FromMinutes(10);
            /// <summary>How long before its computer sleeps an agent is told.</summary>
            public TimeSpan Notice { get; init; } = TimeSpan.FromMinutes(5);
            /// <summary>A computer whose turn is over is stopped at a pause in the work this long...</summary>
            public TimeSpan QuietMoment { get; init; } = TimeSpan.FromSeconds(15);
            /// <summary>...and between any two actions once the pause has not come for this long.</summary>
            public TimeSpan QuietMomentWithin { get; init; } = TimeSpan.FromMinutes(10);
            /// <summary>A program its agent started in the background keeps a computer this long past its turn.</summary>
            public TimeSpan BackgroundWorkWithin { get; init; } = TimeSpan.FromHours(1);
            /// <summary>A work period often follows the one before within a minute, so the computer waits this long.</summary>
            public TimeSpan AfterTurn { get; init; } = TimeSpan.FromSeconds(90);
            /// <summary>How long a computer started for an agent that was waiting is kept for it.</summary>
            public TimeSpan OfferLasts { get; init; } = TimeSpan.FromMinutes(10);
            /// <summary>KliveAgent and Klives have no work periods; theirs ends this long after the last use.</summary>
            public TimeSpan WithoutTurnsAfter { get; init; } = TimeSpan.FromMinutes(5);
            /// <summary>The end of a work period that was never reported, after a crash for example.</summary>
            public TimeSpan ForgottenAfter { get; init; } = TimeSpan.FromHours(1);
            /// <summary>A place in line nobody asked about again.</summary>
            public TimeSpan PlaceLasts { get; init; } = TimeSpan.FromHours(6);
        }

        public static readonly Times Usual = new();
        private readonly Times times;

        private sealed class Hold
        {
            public required string ContainerID;
            public required string Owner;
            public DateTime TurnStarted, LastUsed;
            public int Running;
            public DateTime? Ended;
            public DateTime? Offered;
            public DateTime? Warned;
            public bool WarnedUnused;
            public bool WithoutTurns;
            public readonly HashSet<string> Agents = new(StringComparer.Ordinal);
        }

        private sealed class Waiter
        {
            public required string Owner;
            public required Steward Steward;
            public required string AgentID;
            public bool First;
            public DateTime Since, LastAsked;
            public int Asking;
        }

        /// <summary>Why a computer may be stopped to make room.</summary>
        public enum Stoppable
        {
            No,
            /// <summary>Its agent's work period is over, or nobody is known to have it.</summary>
            Free,
            /// <summary>Its agent was told and the time is up.</summary>
            TurnOver,
        }

        public enum TurnChange { TurnEndsSoon, UnusedEndsSoon, MayStay }

        /// <summary>Something the agent holding a computer should be told.</summary>
        public sealed record TurnNote(string ContainerID, TurnChange Change, TimeSpan Left);

        /// <summary>An agent with a place in line that is not standing there right now.</summary>
        public sealed record NextInLine(string Owner, Steward Steward, string AgentID);

        private readonly object gate = new();
        private readonly Dictionary<string, Hold> holds = new(StringComparer.Ordinal);
        private readonly List<Waiter> line = new();
        private readonly DateTime bornUtc;

        public ComputerSlots(DateTime bornUtc, Times? times = null)
        {
            this.bornUtc = bornUtc;
            this.times = times ?? Usual;
        }

        internal Times Lengths => times;

        // ── using a computer ────────────────────────────────────────────────

        /// <summary>An agent uses its computer: its turn starts, or goes on.</summary>
        public void Touch(string containerID, string owner, string agentID, DateTime now, bool withoutTurns = false)
        {
            lock (gate) TouchLocked(containerID, owner, agentID, now, withoutTurns);
        }

        private Hold TouchLocked(string containerID, string owner, string agentID, DateTime now, bool withoutTurns)
        {
            if (!holds.TryGetValue(containerID, out var hold))
                holds[containerID] = hold = new Hold { ContainerID = containerID, Owner = owner, TurnStarted = now, WithoutTurns = withoutTurns };
            else if (hold.Offered != null || !SomeoneWaitedSince(hold)
                && (hold.Ended is { } ended && now - ended > times.AfterTurn
                    || !hold.WithoutTurns && now - hold.LastUsed > times.ForgottenAfter && hold.Running == 0))
            {
                hold.TurnStarted = now;
                hold.Warned = null;
            }
            hold.Owner = owner;
            hold.Ended = null;
            hold.Offered = null;
            // Klives looking in does not turn an agent's work period into something that ends by itself.
            if (!withoutTurns) { hold.WithoutTurns = false; hold.Agents.Add(agentID); }
            hold.LastUsed = now;
            // It was asked back because nobody used it, and now somebody does.
            if (hold.Warned != null && hold.WarnedUnused && now - hold.TurnStarted < times.TurnLength) hold.Warned = null;
            return hold;
        }

        /// <summary>Whether another agent was already in line when this computer was last put down. Coming back to it then
        /// goes on with the old turn: many short work periods would otherwise keep a computer from the others for good.</summary>
        private bool SomeoneWaitedSince(Hold hold) =>
            line.Any(w => w.Owner != hold.Owner && w.Since <= Later(hold.Ended ?? hold.LastUsed, hold.LastUsed));

        /// <summary>For as long as one action runs. The time of use is noted at its end too: a command that ran for
        /// ten minutes was use for ten minutes.</summary>
        public IDisposable Use(string containerID, string owner, string agentID, Func<DateTime> now, bool withoutTurns = false)
        {
            Hold hold;
            lock (gate)
            {
                hold = TouchLocked(containerID, owner, agentID, now(), withoutTurns);
                hold.Running++;
            }
            return new InUse(() =>
            {
                lock (gate)
                {
                    hold.Running--;
                    hold.LastUsed = now();
                }
            });
        }

        private sealed class InUse(Action end) : IDisposable
        {
            private Action? end = end;
            public void Dispose() => Interlocked.Exchange(ref end, null)?.Invoke();
        }

        /// <summary>A computer was started for an agent that is not there yet; it is kept for it a while.</summary>
        public void Offer(string containerID, string owner, string agentID, DateTime now)
        {
            lock (gate)
            {
                var hold = TouchLocked(containerID, owner, agentID, now, withoutTurns: false);
                hold.Offered = now;
            }
        }

        /// <summary>An agent's work period is over, so its computer can go to someone else.</summary>
        public void EndTurn(string owner, string agentID, DateTime now)
        {
            lock (gate)
                foreach (var hold in holds.Values.Where(h => h.Owner == owner && h.Ended == null && h.Offered == null))
                {
                    hold.Agents.Remove(agentID);
                    // A computer several agents share is free when the last of them is done.
                    if (hold.Agents.Count > 0 || hold.WithoutTurns) continue;
                    hold.Ended = now;
                    hold.Warned = null;
                }
        }

        /// <summary>The computer was stopped or removed.</summary>
        public void Gone(string containerID) { lock (gate) holds.Remove(containerID); }

        /// <summary>When the computer was last used, as known in memory.</summary>
        public DateTime? LastUsed(string containerID) { lock (gate) return holds.TryGetValue(containerID, out var h) ? h.LastUsed : null; }

        /// <summary>Whether an agent has it for its current work period.</summary>
        public bool IsHeld(string containerID, DateTime now)
        {
            lock (gate) return holds.TryGetValue(containerID, out var hold) && (hold.Running > 0 || !IsFree(hold, now));
        }

        private bool IsFree(Hold hold, DateTime now)
        {
            if (hold.Offered is { } offered) return now - offered >= times.OfferLasts;
            if (hold.Ended is { } ended) return now - Later(ended, hold.LastUsed) >= times.AfterTurn;
            return now - hold.LastUsed >= (hold.WithoutTurns ? times.WithoutTurnsAfter : times.ForgottenAfter);
        }

        private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;

        /// <summary>Whether this computer may be stopped so that another can run.</summary>
        /// <param name="hasBackgroundWork">Whether a program its agent started in the background still runs.</param>
        public Stoppable MayStop(DesktopContainerRecord record, DateTime now, Func<string, bool>? hasBackgroundWork = null)
        {
            lock (gate)
            {
                if (!holds.TryGetValue(record.ContainerID, out var hold))
                    // Not used since this program started: whoever had it before has not come back for it.
                    return now - Later(record.LastUsedAt, bornUtc) >= DesktopCapacityPolicy.MinIdleBeforeEviction ? Stoppable.Free : Stoppable.No;
                if (hold.Running > 0) return Stoppable.No;
                bool works = hasBackgroundWork?.Invoke(record.ContainerID) == true;
                if (IsFree(hold, now)) return works && now - hold.LastUsed < times.BackgroundWorkWithin ? Stoppable.No : Stoppable.Free;
                if (hold.Warned is not { } warned || now - warned < times.Notice) return Stoppable.No;
                var over = now - warned - times.Notice;
                if (works && over < times.BackgroundWorkWithin) return Stoppable.No;
                var quiet = over < times.QuietMomentWithin ? times.QuietMoment : TimeSpan.FromSeconds(3);
                return now - hold.LastUsed >= quiet ? Stoppable.TurnOver : Stoppable.No;
            }
        }

        // ── waiting for one ─────────────────────────────────────────────────

        /// <summary>Takes a place in line, or keeps the one it has. Dispose it when the call no longer waits; the
        /// place stays until <see cref="Leave"/>.</summary>
        /// <param name="first">Klives and KliveAgent, who answers him, go before the Stewards.</param>
        public IDisposable Ask(string owner, Steward steward, string agentID, DateTime now, bool first = false)
        {
            Waiter waiter;
            lock (gate)
            {
                waiter = line.FirstOrDefault(w => w.Owner == owner)!;
                if (waiter == null) line.Add(waiter = new Waiter { Owner = owner, Steward = steward, AgentID = agentID, Since = now });
                waiter.Steward = steward;
                waiter.First |= first;
                waiter.LastAsked = now;
                waiter.Asking++;
            }
            return new InUse(() => { lock (gate) waiter.Asking--; });
        }

        /// <summary>Gives up the place: the computer runs, or it is no longer wanted.</summary>
        public void Leave(string owner) { lock (gate) line.RemoveAll(w => w.Owner == owner); }

        /// <summary>Everyone with a place who is not asking right now.</summary>
        public IReadOnlyList<NextInLine> Absent(DateTime now)
        {
            lock (gate)
            {
                line.RemoveAll(w => w.Asking == 0 && now - w.LastAsked > times.PlaceLasts);
                return InOrder().Where(w => w.Asking == 0).Select(w => new NextInLine(w.Owner, w.Steward, w.AgentID)).ToList();
            }
        }

        private IEnumerable<Waiter> InOrder() => line.OrderByDescending(w => w.First).ThenBy(w => w.Since);

        public int Waiting { get { lock (gate) return line.Count; } }

        /// <summary>How many are served before this one; with no place yet, everyone who has one.</summary>
        public int Before(string owner, bool first = false)
        {
            lock (gate)
            {
                int at = InOrder().ToList().FindIndex(w => w.Owner == owner);
                return at >= 0 ? at : line.Count(w => w.First || !first);
            }
        }

        /// <summary>The first in line that is not asking right now, so that its computer has to be started for it.
        /// Null while someone before it is asking: that one takes the room itself.</summary>
        public NextInLine? NextAbsent(DateTime now)
        {
            lock (gate)
            {
                var next = InOrder().FirstOrDefault();
                return next is { Asking: 0 } ? new NextInLine(next.Owner, next.Steward, next.AgentID) : null;
            }
        }

        /// <summary>
        /// Looks at who waits and who has a computer, and returns what the holders should be told. With enough room
        /// for everyone waiting, nobody has to give anything back.
        /// </summary>
        /// <param name="running">The computers that run now.</param>
        /// <param name="free">How many can be had without taking one from anybody.</param>
        public IReadOnlyList<TurnNote> Review(IReadOnlyCollection<string> running, int free, DateTime now)
        {
            var notes = new List<TurnNote>();
            lock (gate)
            {
                int needed = line.Count - Math.Max(0, free);
                var held = holds.Values.Where(h => running.Contains(h.ContainerID) && !IsFree(h, now)).ToList();
                var warned = held.Where(h => h.Warned != null).OrderBy(h => h.Warned).ToList();
                foreach (var hold in warned.Skip(Math.Max(0, needed)))
                {
                    hold.Warned = null;
                    notes.Add(new TurnNote(hold.ContainerID, TurnChange.MayStay, TimeSpan.Zero));
                }
                var askable = held.Where(h => h.Warned == null && !h.WithoutTurns && h.Offered == null
                        && !notes.Any(n => n.ContainerID == h.ContainerID))
                    .Select(h => (Hold: h, Unused: h.Running == 0 && now - h.LastUsed >= times.UnusedWhileOthersWait, Long: now - h.TurnStarted >= times.TurnLength))
                    .Where(h => h.Unused || h.Long)
                    // One nobody touches first, then whoever has had one longest.
                    .OrderByDescending(h => h.Unused).ThenBy(h => h.Unused ? h.Hold.LastUsed : h.Hold.TurnStarted);
                foreach (var (hold, unused, _) in askable.Take(Math.Max(0, needed - warned.Count)))
                {
                    hold.Warned = now;
                    hold.WarnedUnused = unused;
                    notes.Add(new TurnNote(hold.ContainerID, unused ? TurnChange.UnusedEndsSoon : TurnChange.TurnEndsSoon, times.Notice));
                }
            }
            return notes;
        }

        /// <summary>About how long until this place is served, if everyone uses their whole turn; null when not even
        /// that can be said.</summary>
        public TimeSpan? ExpectedWait(string owner, IReadOnlyCollection<string> running, DateTime now)
        {
            lock (gate)
            {
                int before = InOrder().TakeWhile(w => w.Owner != owner).Count();
                var ends = holds.Values.Where(h => running.Contains(h.ContainerID) && !h.WithoutTurns)
                    .Select(h => h.Warned is { } warned ? warned + times.Notice
                        : h.Ended is { } ended ? ended + times.AfterTurn
                        : Later(now, h.TurnStarted + times.TurnLength) + times.Notice)
                    .OrderBy(t => t).ToList();
                if (before >= ends.Count) return null;
                return ends[before] > now ? ends[before] - now : TimeSpan.Zero;
            }
        }

        /// <summary>Who holds and who waits, for the computers page.</summary>
        public (IReadOnlyList<(string ContainerID, DateTime Since, DateTime? EndsAt)> Held, IReadOnlyList<(string StewardID, string AgentID, DateTime Since)> Line) Snapshot(DateTime now)
        {
            lock (gate)
                return (holds.Values.Where(h => h.Running > 0 || !IsFree(h, now)).Select(h => (h.ContainerID, h.TurnStarted, h.Warned + times.Notice)).ToList(),
                    InOrder().Select(w => (w.Steward.StewardID, w.AgentID, w.Since)).ToList());
        }
    }
}
