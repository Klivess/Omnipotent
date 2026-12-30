using Docker.DotNet;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>More agents than computers: whoever has one keeps it, whoever needs one gets it in turn, and
    /// nobody's work is cut off without a word.</summary>
    public class ComputerSlotsTests
    {
        private static readonly DateTime Start = new(2026, 12, 30, 9, 0, 0, DateTimeKind.Utc);
        private DateTime now = Start;
        private readonly ComputerSlots slots = new(Start);
        private readonly string[] running = { "A", "B" };

        private void Pass(double minutes) => now += TimeSpan.FromMinutes(minutes);
        private DesktopContainerRecord Record(string id, double usedMinutesAgo = 600) => new() { ContainerID = id, LastUsedAt = now.AddMinutes(-usedMinutesAgo) };
        private readonly Dictionary<string, List<DateTime>> commands = new();
        private IReadOnlyList<DateTime> Commands(string id) => commands.GetValueOrDefault(id) ?? new();
        private void Run(string id) { if (!commands.TryAdd(id, new() { now })) commands[id].Add(now); }
        private ComputerSlots.Stoppable MayStop(string id) => slots.MayStop(Record(id), now, Commands);
        private void Use(string id, string agent) => slots.Touch(id, "s/" + agent, agent, now);
        private IDisposable Ask(string agent, bool first = false) => slots.Ask("s/" + agent, new Steward { StewardID = "s" }, agent, now, first);
        private IReadOnlyList<ComputerSlots.TurnNote> Review(int free = 0) => slots.Review(running, free, now, Commands);

        [Fact]
        public void AComputerStaysWithItsAgentUntilItsWorkPeriodEnds()
        {
            Use("A", "ann");
            Pass(25); // thinking, reading, writing: no computer tool for longer than the old three minutes
            Assert.True(slots.IsHeld("A", now));
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));

            slots.EndTurn("s/ann", "ann", now);
            Pass(1); // the next work period often starts within a minute
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));
            Pass(1);
            Assert.Equal(ComputerSlots.Stoppable.Free, MayStop("A"));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void ComingBackStartsANewTurn_UnlessSomeoneWaitedAllAlong(bool othersWaited)
        {
            Use("A", "ann");
            Use("B", "bea");
            Pass(20);
            if (othersWaited) Ask("cat").Dispose();
            slots.EndTurn("s/ann", "ann", now);
            Pass(2);
            Use("A", "ann"); // free for half a minute, but nobody had taken it yet
            if (!othersWaited) Ask("cat").Dispose();
            Pass(11);
            Use("A", "ann");
            Use("B", "bea");
            Assert.Equal(othersWaited, Review().Any(note => note.ContainerID == "A"));
        }

        [Fact]
        public void ALongCommandIsUseForAsLongAsItRuns()
        {
            var use = slots.Use("A", "s/ann", "ann", () => now);
            Pass(90);
            slots.EndTurn("s/ann", "ann", now);
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));
            use.Dispose();
            Pass(1);
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A")); // counted from its end, not its start
            Pass(1);
            Assert.Equal(ComputerSlots.Stoppable.Free, MayStop("A"));
        }

        [Fact]
        public void AfterARestartNobodyIsCutOffForWhatIsNotKnownYet()
        {
            Pass(1);
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));
            Pass(3);
            Assert.Equal(ComputerSlots.Stoppable.Free, MayStop("A"));
            Assert.Equal(ComputerSlots.Stoppable.No, slots.MayStop(Record("A", usedMinutesAgo: 1), now));
        }

        [Fact]
        public void ALongTurnEndsOnlyWhenOthersWait_AfterANotice_AtAQuietMoment()
        {
            Use("A", "ann"); Pass(5); Use("B", "bob");
            Pass(40); Use("A", "ann"); Use("B", "bob");
            Assert.Empty(Review()); // nobody waits: no limit

            using var asking = Ask("cat");
            var note = Assert.Single(Review()); // one waits, so one is asked: whoever has had it longest
            Assert.Equal(("A", ComputerSlots.TurnChange.TurnEndsSoon), (note.ContainerID, note.Change));
            Assert.Empty(Review()); // told once

            Pass(4.9); Use("A", "ann");
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));
            Pass(0.15);
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A")); // nine seconds since its last action
            Pass(0.2);
            Assert.Equal(ComputerSlots.Stoppable.TurnOver, MayStop("A"));
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("B"));
        }

        [Fact]
        public void AnAgentThatNeverPausesStillHandsOver()
        {
            Use("A", "ann"); Pass(31); Use("A", "ann");
            using var asking = Ask("cat");
            Review();
            Pass(14.9); Use("A", "ann");
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));
            Pass(0.2); // five minutes of notice and ten of waiting for a pause are over
            Assert.Equal(ComputerSlots.Stoppable.TurnOver, MayStop("A"));
            using var use = slots.Use("A", "s/ann", "ann", () => now);
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A")); // but never in the middle of an action
        }

        [Fact]
        public void UsingAComputerThatWasAskedBackForIdlenessKeepsIt()
        {
            Use("A", "ann"); Use("B", "bob"); Pass(11); Use("B", "bob");
            using var asking = Ask("cat");
            var note = Assert.Single(Review());
            Assert.Equal(("A", ComputerSlots.TurnChange.UnusedEndsSoon), (note.ContainerID, note.Change));
            Pass(4); Use("A", "ann"); Pass(3);
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));
        }

        [Fact]
        public void WhoeverWasAskedToFinishMayStayWhenNobodyWaitsAnyMore()
        {
            Use("A", "ann"); Pass(31); Use("A", "ann");
            var asking = Ask("cat");
            Review();
            asking.Dispose(); slots.Leave("s/cat");
            var note = Assert.Single(Review());
            Assert.Equal(("A", ComputerSlots.TurnChange.MayStay), (note.ContainerID, note.Change));
            Pass(30);
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));
        }

        [Fact]
        public void RoomThatIsThereAnywayTakesAComputerFromNobody()
        {
            Use("A", "ann"); Pass(40); Use("A", "ann");
            using var asking = Ask("cat");
            Assert.Empty(Review(free: 1));
        }

        [Fact]
        public void TheLineIsServedInOrder_KlivesFirst()
        {
            using var one = Ask("one"); Pass(1);
            var two = Ask("two"); Pass(1);
            Assert.Equal(0, slots.Before("s/one"));
            Assert.Equal(1, slots.Before("s/two"));
            Assert.Equal(2, slots.Before("s/new")); // no place yet: behind everyone who has one
            Assert.Equal(0, slots.Before("s/klives", first: true));
            using var klives = Ask("klives", first: true);
            Assert.Equal(1, slots.Before("s/one"));
            klives.Dispose(); slots.Leave("s/klives");

            two.Dispose(); // told its place; it goes on with other work
            Assert.Equal(1, slots.Before("s/two"));
            Assert.Equal("two", Assert.Single(slots.Absent(now)).AgentID);
            Assert.Null(slots.NextAbsent(now)); // the first in line is asking and takes the room itself
            slots.Leave("s/one");
            Assert.Equal("two", slots.NextAbsent(now)!.AgentID);
            Pass(7 * 60);
            Assert.Empty(slots.Absent(now)); // nobody asked again for hours
            Assert.Null(slots.NextAbsent(now));
        }

        [Fact]
        public void AComputerStartedForAnAgentWaitsForItAWhile()
        {
            slots.Offer("A", "s/ann", "ann", now);
            slots.EndTurn("s/ann", "ann", now); // the work period it asked in ends now, not the one it is for
            Pass(9);
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));
            Pass(1);
            Assert.Equal(ComputerSlots.Stoppable.Free, MayStop("A"));
            slots.Offer("B", "s/bob", "bob", now); Pass(9); Use("B", "bob"); Pass(25);
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("B")); // it came, so the turn began then
        }

        [Fact]
        public void KliveAgentsComputerIsFreeOnceItIsNotUsed_AndASharedOneWhenTheLastIsDone()
        {
            slots.Touch("A", "kliveagent/x", "x", now, withoutTurns: true);
            Pass(4.9);
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));
            Pass(0.2);
            Assert.Equal(ComputerSlots.Stoppable.Free, MayStop("A"));

            slots.Touch("B", "s/shared", "ann", now); slots.Touch("B", "s/shared", "bob", now);
            slots.EndTurn("s/shared", "ann", now); Pass(5);
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("B"));
            slots.EndTurn("s/shared", "bob", now); Pass(2);
            Assert.Equal(ComputerSlots.Stoppable.Free, MayStop("B"));
        }

        [Fact]
        public void AWarningOutlivesABreak_AndAnOverdueTurnEndsAtTheNextOne()
        {
            Use("A", "ann"); Pass(1); Use("B", "bob"); Pass(28); Use("A", "ann"); Use("B", "bob");
            using var asking = Ask("cat");
            Pass(2); Use("A", "ann"); Use("B", "bob");
            Assert.Equal("A", Assert.Single(Review()).ContainerID);
            slots.EndTurn("s/ann", "ann", now); Pass(0.1); Use("A", "ann"); // the next work period, seconds later
            Pass(5); Use("A", "ann"); Pass(0.3);
            Assert.Equal(ComputerSlots.Stoppable.TurnOver, MayStop("A"));

            slots.EndTurn("s/bob", "bob", now); // his thirty minutes are over too: no wait for a next work period
            Assert.Equal(ComputerSlots.Stoppable.Free, MayStop("B"));
        }

        /// <summary>Five computers in the hands of agents that work in short periods with breaks shorter than what a
        /// computer is kept for. Each used to keep its own for as long as it went on.</summary>
        [Theory]
        [InlineData(240, 60, 1)] [InlineData(240, 60, 3)] [InlineData(180, 45, 1)] [InlineData(180, 45, 3)] [InlineData(120, 30, 1)]
        [InlineData(120, 30, 3)] [InlineData(270, 20, 1)] [InlineData(270, 20, 3)] [InlineData(600, 60, 1)] [InlineData(600, 60, 3)]
        public void ShortWorkPeriodsKeepNoComputerFromTheOthers(int work, int gap, int more)
        {
            const int step = 5, computers = 5;
            var agents = Enumerable.Range(0, computers + more).Select(i => "agent" + i).ToArray();
            var has = new HashSet<string>(agents.Take(computers));
            var working = new HashSet<string>();
            var asked = new Dictionary<string, DateTime>();
            var told = new Dictionary<string, DateTime>();
            var turns = agents.ToDictionary(a => a, _ => 0);
            var longest = TimeSpan.Zero;
            for (int second = 0; second < 12 * 3600; second += step)
            {
                now = Start.AddSeconds(second);
                for (int i = 0; i < agents.Length; i++)
                {
                    string agent = agents[i];
                    int at = (second + i * 37) % (work + gap);
                    if (at < work)
                    {
                        working.Add(agent);
                        if (at % 20 / step > 0) continue; // it acts every twenty seconds and thinks in between
                        if (has.Contains(agent)) Use(agent, agent);
                        else if (asked.TryAdd(agent, now)) Ask(agent).Dispose();
                    }
                    else if (working.Remove(agent) && has.Contains(agent)) slots.EndTurn("s/" + agent, agent, now);
                }
                foreach (var note in slots.Review(has, computers - has.Count + has.Count(a => MayStop(a) == ComputerSlots.Stoppable.Free), now))
                    if (note.Change == ComputerSlots.TurnChange.MayStay) told.Remove(note.ContainerID); else told[note.ContainerID] = now;
                while (slots.NextAbsent(now) is { } next)
                {
                    if (has.Count >= computers)
                    {
                        if (has.FirstOrDefault(a => MayStop(a) != ComputerSlots.Stoppable.No) is not { } victim) break;
                        Assert.True(!working.Contains(victim) || told.TryGetValue(victim, out var at) && now - at >= TimeSpan.FromMinutes(5), $"{victim} was stopped at work without notice");
                        has.Remove(victim); slots.Gone(victim); told.Remove(victim);
                    }
                    has.Add(next.AgentID); slots.Leave(next.Owner); slots.Offer(next.AgentID, next.Owner, next.AgentID, now);
                    turns[next.AgentID]++;
                    longest = longest > now - asked[next.AgentID] ? longest : now - asked[next.AgentID];
                    asked.Remove(next.AgentID);
                }
            }
            foreach (var since in asked.Values) longest = longest > now - since ? longest : now - since;
            Assert.All(agents.Skip(computers), a => Assert.True(turns[a] >= 5, $"{a} had {turns[a]} turns in twelve hours"));
            Assert.True(longest < TimeSpan.FromMinutes(42), $"somebody waited {longest.TotalMinutes:0} minutes");
        }

        [Fact]
        public void ACommandLeftRunningKeepsItsComputerForThreeHours_ThenItsAgentIsAsked()
        {
            Use("A", "ann"); Use("B", "bob"); Pass(10); Run("A");
            slots.EndTurn("s/ann", "ann", now);
            using var asking = Ask("cat");
            for (int i = 0; i < 170; i++)
            {
                Pass(1); Use("B", "bob");
                Assert.DoesNotContain(Review(), note => note.ContainerID == "A");
                Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));
                if (MayStop("B") == ComputerSlots.Stoppable.TurnOver) slots.Gone("B");
            }
            slots.Gone("B"); Use("B", "bob"); Pass(11);
            var note = Review().Single(n => n.ContainerID == "A");
            Assert.True(note.Works);
            Assert.Equal((ComputerSlots.TurnChange.TurnEndsSoon, "ann"), (note.Change, Assert.Single(note.Agents)));
            Pass(4.9);
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));
            Pass(0.2);
            Assert.Equal(ComputerSlots.Stoppable.TurnOver, MayStop("A"));
        }

        [Fact]
        public void WithNobodyWaitingACommandIsNeverCutOff_AndOneStartedAfterTheTurnKeepsNothing()
        {
            Use("A", "ann"); Run("A"); slots.EndTurn("s/ann", "ann", now);
            Pass(11 * 60);
            Assert.Empty(Review());
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));

            Use("B", "bob"); Pass(35); Use("B", "bob");
            using var asking = Ask("cat");
            Pass(1); Use("B", "bob"); Run("B");
            Assert.Contains(slots.Review(new[] { "B" }, 0, now, Commands), note => note.ContainerID == "B");
        }

        [Fact]
        public void AfterARestartACommandStillKeepsItsComputer_AndCanBeAskedBack()
        {
            commands["A"] = new() { Start.AddHours(-2) }; // started before this program was
            Pass(20);
            slots.Adopt("A", "s/ann", now);
            using var asking = Ask("cat");
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));
            Assert.Empty(Review());
            Pass(41);
            Assert.True(Assert.Single(Review()).Works);
            Pass(5);
            Assert.Equal(ComputerSlots.Stoppable.TurnOver, MayStop("A"));
        }

        [Fact]
        public void KlivesLookingInChangesNothingAboutATurn()
        {
            Use("A", "ann"); Pass(5);
            slots.EndTurn("s/ann", "ann", now);
            slots.Touch("A", "s/ann", "klives", now, withoutTurns: true);
            Pass(1.6);
            Assert.Equal(ComputerSlots.Stoppable.Free, MayStop("A")); // it used to be hers again, with nobody to end it

            slots.Touch("B", "s/bob", "klives", now, withoutTurns: true);
            Pass(40); Use("B", "bob"); Pass(20); Use("B", "bob");
            using var asking = Ask("cat");
            Assert.DoesNotContain(Review(), note => note.ContainerID == "B"); // his turn began when he came
        }

        [Fact]
        public void AStartedComputerKnowsNothingOfTheTurnBefore()
        {
            Use("A", "ann"); Pass(31); Use("A", "ann");
            using (Ask("cat")) Assert.Single(Review());
            slots.Gone("A");
            slots.Offer("A", "s/ann", "ann", now);
            Pass(6);
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A"));

            Use("B", "bob"); Pass(1);
            slots.Offer("B", "s/bob", "eve", now); // two share it, and he was there first
            Pass(11); Use("B", "bob"); Pass(1);
            Assert.True(slots.IsHeld("B", now));
        }

        [Fact]
        public void EachAgentOfASharedComputerHasItsOwnPartInThePlace()
        {
            IDisposable AskShared(string agent) => slots.Ask("s/shared", new Steward { StewardID = "s" }, agent, now);
            var ann = AskShared("ann"); slots.Promise("s/shared", "ann"); ann.Dispose(); slots.Withdraw("s/shared", "ann");
            var bob = AskShared("bob");
            bob.Dispose(); slots.Withdraw("s/shared", "bob"); // his call was cancelled
            Assert.Equal(new[] { "ann" }, Assert.Single(slots.Absent(now)).Agents);

            var again = AskShared("ann"); again.Dispose(); slots.Withdraw("s/shared", "ann"); // so was her second one
            Assert.Equal(1, slots.Waiting);
            bob = AskShared("bob"); slots.Promise("s/shared", "bob"); bob.Dispose();
            Assert.Equal(new[] { "ann", "bob" }, slots.NextAbsent(now)!.Agents);
            Assert.Equal(new[] { "ann" }, slots.Leave("s/shared", gotIt: "bob"));
            Assert.Equal(0, slots.Waiting);
        }

        [Fact]
        public void APromisedPlaceOutlivesARestart_WithItsTimeInLine()
        {
            Ask("new").Dispose();
            using var early = Ask("cat"); slots.Promise("s/cat", "cat");
            var kept = Assert.Single(slots.Promised());
            Pass(30);
            var after = new ComputerSlots(now);
            after.Ask("s/dan", new Steward { StewardID = "s" }, "dan", now).Dispose();
            after.Restore(kept, new Steward { StewardID = "s" }, now.AddMinutes(1));
            Assert.Equal("cat", after.NextAbsent(now)!.AgentID);
        }

        /// <summary>A day of eight agents on three computers, minute by minute, each working and pausing as it likes.</summary>
        [Theory]
        [InlineData(1)] [InlineData(2)] [InlineData(3)]
        public void OverADayEveryoneGetsATurnAndNobodyIsStoppedWithoutNotice(int seed)
        {
            var random = new Random(seed);
            var agents = Enumerable.Range(0, 8).Select(i => "agent" + i).ToArray();
            var worksUntil = agents.ToDictionary(a => a, a => now.AddMinutes(random.Next(5, 180)));
            var has = new HashSet<string>();
            var asked = new Dictionary<string, DateTime>();
            var told = new Dictionary<string, DateTime>();
            var turns = agents.ToDictionary(a => a, _ => 0);
            var longest = TimeSpan.Zero;
            for (int minute = 0; minute < 24 * 60; minute++)
            {
                Pass(1);
                foreach (var agent in agents)
                {
                    if (now > worksUntil[agent])
                    {
                        if (has.Contains(agent)) slots.EndTurn("s/" + agent, agent, now);
                        worksUntil[agent] = now.AddMinutes(random.Next(5, 180));
                    }
                    else if (has.Contains(agent)) { if (random.Next(4) > 0) Use(agent, agent); }
                    else if (!asked.ContainsKey(agent)) { Ask(agent).Dispose(); asked[agent] = now; }
                }
                foreach (var note in slots.Review(has, 3 - has.Count + has.Count(a => MayStop(a) == ComputerSlots.Stoppable.Free), now))
                    if (note.Change == ComputerSlots.TurnChange.MayStay) told.Remove(note.ContainerID); else told[note.ContainerID] = now;
                now += TimeSpan.FromSeconds(20);
                while (slots.NextAbsent(now) is { } next)
                {
                    if (has.Count >= 3)
                    {
                        var victim = has.FirstOrDefault(a => MayStop(a) != ComputerSlots.Stoppable.No);
                        if (victim == null) break;
                        if (MayStop(victim) == ComputerSlots.Stoppable.TurnOver)
                            Assert.True(told.TryGetValue(victim, out var at) && now - at >= TimeSpan.FromMinutes(5), $"{victim} was stopped without notice");
                        has.Remove(victim); slots.Gone(victim); told.Remove(victim);
                    }
                    has.Add(next.AgentID); slots.Leave(next.Owner); Use(next.AgentID, next.AgentID);
                    turns[next.AgentID]++;
                    longest = longest > now - asked[next.AgentID] ? longest : now - asked[next.AgentID];
                    asked.Remove(next.AgentID);
                }
                now -= TimeSpan.FromSeconds(20);
            }
            Assert.All(turns, t => Assert.True(t.Value >= 5, $"{t.Key} had {t.Value} turns in a day"));
            Assert.True(longest < TimeSpan.FromMinutes(120), $"somebody waited {longest.TotalMinutes:0} minutes");
        }
    }

    /// <summary>The same through the manager, over a stand-in for Docker that holds two computers.</summary>
    [Collection("DemiurgeSerial")]
    public sealed class ComputerSharingTests : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "computer-sharing-" + Guid.NewGuid().ToString("N"));
        private readonly ComputerSupervisionTests.FakeDocker docker = new() { MemoryBytes = 4L << 30 };
        private readonly DockerClient client;
        private readonly ContainerRegistry registry;
        private readonly ContainerDesktopManager manager;
        private readonly Steward steward = new() { StewardID = "sharing" };
        private readonly List<(string Agent, string Text)> ready = new();
        private readonly List<string> told = new();
        private bool listening = true;

        public ComputerSharingTests()
        {
            client = new DockerClientConfiguration(new Uri("http://localhost"), new ComputerSupervisionTests.FakeCredentials(docker)).CreateClient();
            registry = new ContainerRegistry(_ => { }, Path.Combine(folder, "registry.json"));
            manager = new ContainerDesktopManager(registry, new ContainerOrchestrator(registry, client, StewardContainerConfig.DockerUriDefault),
                new DockerRecoveryTests.FakeHost { Engine = DockerEngineState.Answering },
                times: new ComputerSlots.Times
                {
                    TurnLength = TimeSpan.FromSeconds(1), Notice = TimeSpan.FromSeconds(0.6), QuietMoment = TimeSpan.FromSeconds(0.2),
                    AfterTurn = TimeSpan.FromSeconds(0.3), UnusedWhileOthersWait = TimeSpan.FromSeconds(30),
                })
            {
                SlotPoll = TimeSpan.FromMilliseconds(40), SlotWait = TimeSpan.FromMilliseconds(300), Usage = new ComputerUsage(null),
                CallAgent = (_, agent, text) => { lock (ready) ready.Add((agent, text)); },
                TellAgent = (_, agent, text) => { lock (told) told.Add(agent + ": " + text); return listening; },
            };
            foreach (var (agent, i) in new[] { "ann", "bob", "cat" }.Select((a, i) => (a, i)))
            {
                string id = new((char)('a' + i), 64);
                docker.States[id] = "exited";
                registry.Add(new DesktopContainerRecord
                {
                    ContainerID = id, StewardID = steward.StewardID, AgentID = agent, Suspended = true,
                    CreatedAt = DateTime.UtcNow.AddDays(-1), LastUsedAt = DateTime.UtcNow.AddHours(-1),
                });
            }
        }

        public void Dispose()
        {
            manager.StopSupervision();
            client.Dispose();
            docker.Dispose();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }

        private Task<DesktopContainerRecord> Get(string agent) => manager.EnsureDesktopAsync(steward, agent, requireVisualReady: false);
        private bool Runs(string agent) => !registry.ForSteward(steward.StewardID).Single(r => r.AgentID == agent).Suspended;
        private ComputerUsage.Day Today => manager.Usage!.Days(1).SingleOrDefault() ?? new();

        private static async Task Until(Func<bool> condition, string what)
        {
            for (int i = 0; i < 400; i++) { if (condition()) return; await Task.Delay(25); }
            Assert.Fail("Did not happen: " + what);
        }

        [Fact]
        public async Task WhoeverFindsNothingFreeGetsAPlace_AndItsComputerWhenOneIsDone()
        {
            await Get("ann"); await Get("bob");
            manager.SlotWait = TimeSpan.FromMilliseconds(100);
            var refused = await Assert.ThrowsAsync<DesktopCapacityException>(() => Get("cat"));
            Assert.Contains("You are next", refused.Message);
            Assert.True(Runs("ann") && Runs("bob") && !Runs("cat"));
            Assert.Equal(1, Today.WaitedInVain);

            manager.AgentTurnEnded(steward.StewardID, "bob");
            await Until(() => { lock (ready) return ready.Count > 0; }, "cat is told");
            Assert.True(Runs("ann") && !Runs("bob") && Runs("cat"));
            Assert.Equal("cat", Assert.Single(ready).Agent);
            Assert.Equal(0, Today.StoppedMidWork);
            Assert.Equal(0, manager.Slots.Waiting);
        }

        [Fact]
        public async Task AWaitingCallGetsTheComputerItself()
        {
            await Get("ann"); await Get("bob");
            manager.SlotWait = TimeSpan.FromSeconds(20);
            var waiting = Get("cat");
            await Task.Delay(100);
            Assert.False(waiting.IsCompleted);
            manager.AgentTurnEnded(steward.StewardID, "ann");
            await waiting.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(!Runs("ann") && Runs("bob") && Runs("cat"));
            Assert.Empty(ready);
            Assert.Equal((1, 0, 0), (Today.Waited, Today.WaitedInVain, Today.StoppedMidWork));
        }

        [Fact]
        public async Task ALongTurnIsHandedOverAfterItsAgentWasTold()
        {
            await Get("ann"); await Task.Delay(300); await Get("bob");
            manager.SlotWait = TimeSpan.FromSeconds(20);
            var waiting = Get("cat");
            await Until(() => { lock (told) return told.Count > 0; }, "ann is told");
            Assert.StartsWith("ann: OTHER AGENTS ARE WAITING", told[0]);
            Assert.True(Runs("ann")); // told, not stopped
            await waiting.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(!Runs("ann") && Runs("bob"));
            Assert.Equal((1, 0), (Today.HandedOver, Today.StoppedMidWork));
        }

        [Fact]
        public async Task WhatAnAgentCouldNotBeToldWaitsForItsNextResult()
        {
            listening = false;
            var record = await Get("ann"); await Get("bob");
            Assert.Contains("YOUR COMPUTER WAS ASLEEP", manager.TakeNotes(record.ContainerID)); // it was asleep before this test
            manager.SlotWait = TimeSpan.FromMilliseconds(100);
            await Assert.ThrowsAsync<DesktopCapacityException>(() => Get("cat"));
            await Until(() => { lock (told) return told.Count > 0; }, "somebody is told");
            Assert.Contains("OTHER AGENTS ARE WAITING", manager.TakeNotes(record.ContainerID) + manager.TakeNotes(registry.ForSteward(steward.StewardID).Single(r => r.AgentID == "bob").ContainerID));
            Assert.Equal("", manager.TakeNotes(record.ContainerID));
        }

        [Fact]
        public async Task APausedAgentLosesItsPlace_AndACancelledCallHasNone()
        {
            await Get("ann"); await Get("bob");
            await Assert.ThrowsAsync<DesktopCapacityException>(() => Get("cat"));
            manager.StillWanted = (_, agent) => agent != "cat";
            await Until(() => manager.Slots.Waiting == 0, "the place is given up");

            using var cancelled = new CancellationTokenSource(80);
            manager.SlotWait = TimeSpan.FromSeconds(20);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.EnsureDesktopAsync(steward, "cat", false, cancelled.Token));
            Assert.Equal(0, manager.Slots.Waiting);
        }

        [Fact]
        public async Task KlivesWakesOneBeforeAnyoneInLine_AndIsAnsweredInTime()
        {
            var ann = await Get("ann"); await Get("bob");
            manager.ResumeWait = TimeSpan.FromMilliseconds(100);
            string cat = registry.ForSteward(steward.StewardID).Single(r => r.AgentID == "cat").ContainerID;
            var busy = await Assert.ThrowsAsync<DesktopCapacityException>(() => manager.ResumeDesktopAsync(cat));
            Assert.Contains("All 2 computers", busy.Message);
            Assert.Equal(0, manager.Slots.Waiting);
            Assert.True(Runs("ann") && Runs("bob"));
        }

        private DesktopContainerRecord RecordOf(string agent) => registry.ForSteward(steward.StewardID).Single(r => r.AgentID == agent);
        private int Stops => docker.Requests.Count(r => r.EndsWith("/stop"));

        [Fact]
        public async Task ASlowStopTakesNoSecondComputer_AndIsRoomOnceItIsDone()
        {
            await Get("ann"); await Get("bob");
            var orchestrator = manager.Orchestrator;
            orchestrator.StopBudget = TimeSpan.FromMilliseconds(200);
            docker.HoldStop = new TaskCompletionSource();
            manager.SlotWait = TimeSpan.FromSeconds(30);
            manager.AgentTurnEnded(steward.StewardID, "ann"); manager.AgentTurnEnded(steward.StewardID, "bob");
            await Task.Delay(400); // both may go now
            var waiting = Get("cat");
            await Until(() => Stops > 0, "one is told to stop");
            await Task.Delay(1500);
            Assert.Equal(1, Stops);
            Assert.False(waiting.IsCompleted); // Docker still has both running
            Assert.Equal(1, new[] { "ann", "bob" }.Count(Runs));
            string going = new[] { "ann", "bob" }.Single(a => !Runs(a));
            Assert.False(manager.Slots.IsHeld(RecordOf(going).ContainerID, DateTime.UtcNow));
            await manager.MatchRecordsAsync(CancellationToken.None);
            Assert.False(Runs(going)); // on its way down, not awake again

            docker.States[RecordOf(going).ContainerID] = "exited";
            await waiting.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(1, Stops);
            Assert.True(Runs("cat"));
        }

        [Fact]
        public async Task AComputerIsNotStartedWhileItsStopIsStillUnderWay()
        {
            var ann = await Get("ann");
            manager.Orchestrator.StopBudget = TimeSpan.FromMilliseconds(200);
            docker.HoldStop = new TaskCompletionSource();
            manager.AgentTurnEnded(steward.StewardID, "ann");
            await Task.Delay(400);
            ann.LastUsedAt = DateTime.UtcNow.AddHours(-1);
            Assert.True(await manager.SuspendDesktopAsync(ann.ContainerID));
            var waking = Get("ann");
            await Task.Delay(500);
            Assert.False(waking.IsCompleted);
            docker.States[ann.ContainerID] = "exited";
            await waking.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("running", docker.States[ann.ContainerID]);
        }

        [Fact]
        public async Task AnAgentRestartingItsSleepingComputerWaitsLikeTheOthers()
        {
            await Get("ann"); await Get("bob");
            manager.SlotWait = TimeSpan.FromMilliseconds(100);
            var refused = await Assert.ThrowsAsync<DesktopCapacityException>(() =>
                manager.RepairComputerAsync(RecordOf("cat").ContainerID, "restart-computer", by: "cat", steward: steward));
            Assert.Contains("You are next", refused.Message);
            Assert.Equal(("sharing/cat", 1), (Assert.Single(manager.Slots.Promised()).Owner, manager.Slots.Waiting));
        }

        [Fact]
        public async Task EveryAgentThatWasPromisedASharedComputerIsCalled()
        {
            await Get("ann"); await Get("bob");
            steward.DesktopAllocation = DesktopAllocationMode.SharedDesktopWithInputLock;
            string shared = new('d', 64);
            docker.States[shared] = "exited";
            registry.Add(new DesktopContainerRecord { ContainerID = shared, StewardID = steward.StewardID, Suspended = true, CreatedAt = DateTime.UtcNow.AddDays(-1), LastUsedAt = DateTime.UtcNow.AddHours(-1) });
            manager.SlotWait = TimeSpan.FromMilliseconds(100);
            await Assert.ThrowsAsync<DesktopCapacityException>(() => Get("eve"));
            await Assert.ThrowsAsync<DesktopCapacityException>(() => Get("dan"));
            manager.AgentTurnEnded(steward.StewardID, "ann");
            await Until(() => { lock (ready) return ready.Count > 1; }, "both are called");
            Assert.Equal(new[] { "dan", "eve" }, ready.Select(r => r.Agent).Order());
        }

        [Fact]
        public async Task WhoWasPromisedAComputerGetsItAfterARestartOfThisProgram()
        {
            string file = Path.Combine(folder, "line.json");
            await Get("ann"); await Get("bob");
            manager.KeepLineIn(file, _ => steward);
            manager.SlotWait = TimeSpan.FromMilliseconds(100);
            await Assert.ThrowsAsync<DesktopCapacityException>(() => Get("cat"));
            manager.StopSupervision();
            var called = new List<string>();
            var next = new ContainerDesktopManager(registry, new ContainerOrchestrator(registry, client, StewardContainerConfig.DockerUriDefault),
                new DockerRecoveryTests.FakeHost { Engine = DockerEngineState.Answering })
            { SlotPoll = TimeSpan.FromMilliseconds(40), CallAgent = (_, agent, _) => { lock (called) called.Add(agent); } };
            try
            {
                docker.States[RecordOf("ann").ContainerID] = "exited";
                RecordOf("ann").Suspended = true;
                next.KeepLineIn(file, id => id == steward.StewardID ? steward : null);
                await Until(() => { lock (called) return called.Count > 0; }, "cat is called");
                Assert.Equal("cat", Assert.Single(called));
                Assert.True(Runs("cat"));
                await Until(() => File.ReadAllText(file) == "[]", "the place is given up");
            }
            finally { next.StopSupervision(); }
        }

        [Fact]
        public async Task LookingAtAComputerThatRunsIsNoWaking()
        {
            var ann = await Get("ann");
            manager.TakeNotes(ann.ContainerID);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3)); // nothing shows a screen here
            await Assert.ThrowsAnyAsync<Exception>(() => manager.ResumeDesktopAsync(ann.ContainerID, limit.Token));
            Assert.Equal("", manager.TakeNotes(ann.ContainerID));
        }

        /// <summary>The computer was started for an agent in line, and the agent comes for it while it still boots.</summary>
        [Fact]
        public async Task AComputerThatIsStillStartingIsNotRestartedForBeingSlow()
        {
            docker.ImageHash = ContainerOrchestrator.ComputeContextHash(ContainerDesktopManager.ResolveBuildContextDirectory());
            var second = TimeSpan.FromSeconds(1);
            manager.WatchAwake = new(second, second, second, second * 9);
            manager.WatchStart = new(second * 60, second * 3, second * 3, second * 9); // nothing shows a screen here
            await Get("ann"); // started, with nobody watching
            var ready = await manager.EnsureDesktopReadyAsync(steward, "ann", "img:latest");
            Assert.False(ready.Ok);
            Assert.Equal(0, Stops);

            manager.WatchStart = manager.WatchAwake; // long enough ago, and still nothing: now a restart is right
            await manager.EnsureDesktopReadyAsync(steward, "ann", "img:latest");
            Assert.Equal(1, Stops);
        }

        [Fact]
        public async Task ACommandAboutToBeCutOffIsWorthWakingItsAgentFor()
        {
            listening = false;
            await Get("ann");
            var since = DateTime.UtcNow.AddHours(-4);
            string ann = RecordOf("ann").ContainerID;
            manager.BackgroundCommands = id => id == ann ? new[] { since } : Array.Empty<DateTime>();
            manager.AgentTurnEnded(steward.StewardID, "ann");
            await Get("bob");
            manager.SlotWait = TimeSpan.FromSeconds(30);
            var waiting = Get("cat");
            await Until(() => { lock (ready) return ready.Count > 0; }, "ann is woken");
            var (agent, text) = ready[0];
            Assert.Equal("ann", agent);
            Assert.StartsWith("The command you left running in the background of your computer ENDS WHEN IT SLEEPS", text);
            Assert.True(Runs("ann"));
            await waiting.WaitAsync(TimeSpan.FromSeconds(20));
        }

        [Fact]
        public async Task SleepingComputersOfAWorkingAgentAreLeftAloneByTheIdleClock()
        {
            var ann = await Get("ann");
            manager.IdleSuspendAfter = TimeSpan.FromMinutes(20);
            ann.LastUsedAt = DateTime.UtcNow.AddMinutes(-40);
            Assert.Equal(0, await manager.SuspendIdleDesktopsAsync(CancellationToken.None));
            Assert.True(Runs("ann"));
        }
    }

    public class ComputerUsageTests
    {
        [Fact]
        public void TheNumbersOutliveARestart()
        {
            string path = Path.Combine(Path.GetTempPath(), "computer-use-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var usage = new ComputerUsage(path);
                usage.Waited(TimeSpan.FromSeconds(12)); usage.Waited(TimeSpan.FromSeconds(3)); usage.WaitedInVain(); usage.HandedOver();
                var day = Assert.Single(new ComputerUsage(path).Days(7));
                Assert.Equal((2, 15.0, 1, 1, 0), (day.Waited, day.WaitedSeconds, day.WaitedInVain, day.HandedOver, day.StoppedMidWork));
            }
            finally { File.Delete(path); }
        }
    }
}
