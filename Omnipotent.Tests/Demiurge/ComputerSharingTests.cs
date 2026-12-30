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
        private ComputerSlots.Stoppable MayStop(string id, bool works = false) => slots.MayStop(Record(id), now, _ => works);
        private void Use(string id, string agent) => slots.Touch(id, "s/" + agent, agent, now);
        private IDisposable Ask(string agent, bool first = false) => slots.Ask("s/" + agent, new Steward { StewardID = "s" }, agent, now, first);
        private IReadOnlyList<ComputerSlots.TurnNote> Review(int free = 0) => slots.Review(running, free, now);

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
            Assert.Equal(ComputerSlots.Stoppable.No, MayStop("A", works: true)); // a render it started still runs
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
                ComputerReady = (_, agent, text) => { lock (ready) ready.Add((agent, text)); },
                TellAgent = (record, text) => { lock (told) told.Add(record.AgentID + ": " + text); return listening; },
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
