using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    public class StewardTimingLogTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "steward-timing-tests", Guid.NewGuid().ToString("N"));
        public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

        private StewardTimingLog NewLog() => new(dir, _ => { });

        private static async Task InnerLayer()
        {
            await Task.Delay(30);
            StewardTimingRun.Mark("start container");
            await Task.Delay(60);
            StewardTimingRun.Mark("first screen");
        }

        [Fact]
        public async Task StagesMarkedDeepInTheCallChain_AddUpToTheTotal_AndSurviveARestart()
        {
            var log = NewLog();
            using (var run = log.Begin(StewardTimingKinds.ComputerStart, "s1", "w1"))
            {
                await InnerLayer();
                run.Case = "created";
                run.Finish(true);
                run.Finish(false, "a second end does not count");
            }
            Assert.Null(StewardTimingRun.Current);

            var timing = Assert.Single(NewLog().Read(DateTime.UtcNow.AddMinutes(-1), "s1", StewardTimingKinds.ComputerStart));
            Assert.True(timing.Ok);
            Assert.Equal(new[] { "start container", "first screen" }, timing.Stages.Select(s => s.Name).Take(2));
            Assert.InRange(timing.Stages.Sum(s => s.Ms), timing.TotalMs - 3, timing.TotalMs + 3);
            Assert.StartsWith(timing.Stages.MaxBy(s => s.Ms)!.Name, timing.DescribeStages()); // longest first; a busy machine decides which
        }

        [Fact]
        public async Task ARunThatStartedNothing_IsNotRecorded_AndItsLateMarksAreIgnored()
        {
            var log = NewLog();
            using (var run = log.Begin(StewardTimingKinds.ComputerStart, "s1", null)) { await InnerLayer(); run.Finish(true); }
            using (var dropped = log.Begin(StewardTimingKinds.ComputerStart, "s1", null)) dropped.Case = "created";
            StewardTimingRun.Mark("nobody listens");
            Assert.Empty(log.Read(DateTime.MinValue));
        }

        [Fact]
        public async Task AWaitMeasuredElsewhere_IsSplitOff_AndAnEarlierWaitCountsInTheTotal()
        {
            var log = NewLog();
            var run = log.BeginDetached(StewardTimingKinds.AgentStart, "s1", "commander");
            Assert.Null(StewardTimingRun.Current); // handed over, not ambient
            run.Case = "Commander, by itself";
            run.AddEarlier("waiting to be let in", TimeSpan.FromSeconds(20));
            await Task.Delay(80);
            run.MarkWithin("waiting for an LLM slot", 50);
            run.MarkWithin("impossible", -5);
            run.Finish(true, restStage: "model");

            var timing = Assert.Single(log.Read(DateTime.MinValue));
            Assert.Equal(new[] { "waiting to be let in", "waiting for an LLM slot", "model" }, timing.Stages.Select(s => s.Name));
            Assert.Equal(50, timing.Stages[1].Ms, 1.0);
            Assert.InRange(timing.TotalMs, 20_070, 25_000);
            Assert.InRange(timing.StartedAt, DateTime.UtcNow.AddSeconds(-26), DateTime.UtcNow.AddSeconds(-19));
        }

        [Fact]
        public void TheSummary_GivesUsualAndSlowTimes_AndKeepsFailuresOut()
        {
            StewardTiming T(double total, double screen, bool ok = true) => new()
            {
                Kind = StewardTimingKinds.ComputerStart, Case = "woken", TotalMs = total, Ok = ok,
                Stages = screen > 0 ? new() { new("first screen", screen), new("start container", total - screen) } : new() { new("start container", total) },
            };
            var timings = Enumerable.Range(1, 19).Select(i => T(i * 1000, i * 500)).Append(T(100_000, 0)).Append(T(45_000, 0, ok: false));
            var summary = Assert.Single(StewardTimingLog.Summarise(timings));
            Assert.Equal((20, 1), (summary.Count, summary.Failed));
            Assert.Equal((10_000, 19_000, 100_000), (summary.MedianMs, summary.P95Ms, summary.MaxMs));
            Assert.Equal("start container", summary.Stages[0].Name);
            Assert.Empty(StewardTimingLog.Summarise(Array.Empty<StewardTiming>()));
        }

        [Fact]
        public void AnAnswer_IsTimedFromTheFirstUnansweredMessage_Once()
        {
            var log = NewLog();
            var t0 = DateTime.UtcNow;
            log.NoteAsked("s1", t0);
            log.NoteAsked("s1", t0.AddSeconds(30));
            log.NoteAnswered("s1", t0.AddSeconds(31), t0.AddSeconds(42));
            log.NoteAnswered("s1", t0.AddSeconds(59), t0.AddSeconds(60));
            Assert.Equal(42_000, Assert.Single(log.Read(DateTime.MinValue)).TotalMs);
        }

        [Fact]
        public void AnAnswer_SaysWhatItsWaitWasSpentOn()
        {
            var log = NewLog();
            var t0 = DateTime.UtcNow;
            DateTime At(double s) => t0.AddSeconds(s);
            log.NoteWork("s1", "a tool", At(-60), At(-50)); // nobody waited then
            log.NoteAsked("s1", t0);
            log.NoteModelTurn("s1", readUpToUtc: At(-30), askedAtUtc: At(-30), queuedMs: 100_000, answeredAtUtc: At(80)); // 70 s of its queue after he wrote
            log.NoteWork("s1", "a tool", At(80), At(115));
            log.NoteAsked("s1", At(118));
            log.NoteModelTurn("s1", At(116), At(116), 4_000, At(130));
            log.NoteWork("s2", "a tool", At(0), At(100));
            log.NoteAnswered("s1", At(116), At(131));

            var first = Assert.Single(log.Read(DateTime.MinValue));
            Assert.Equal(new (string, double)[]
            {
                ("waiting for an LLM slot", 74_000), ("the turn in progress", 10_000), ("a tool", 35_000), ("model", 10_000), ("other", 2_000),
            }, first.Stages.Select(s => (s.Name, s.Ms)));
            Assert.Equal(first.TotalMs, first.Stages.Sum(s => s.Ms));

            // The second message came while that turn was in the queue.
            log.NoteModelTurn("s1", At(131), At(131), 0, At(141));
            log.NoteAnswered("s1", At(131), At(141));
            var second = log.Read(DateTime.MinValue).Last();
            Assert.Equal(new (string, double)[]
            {
                ("waiting for an LLM slot", 2_000), ("the turn in progress", 10_000), ("model", 10_000), ("other", 1_000),
            }, second.Stages.Select(s => (s.Name, s.Ms)));
        }

        [Fact]
        public void ClosingProseWrittenBeforeTheMessageWasRead_IsNotItsAnswer()
        {
            var log = NewLog();
            var t0 = DateTime.UtcNow;
            log.NoteAsked("s1", t0);
            log.NoteAnswered("s1", t0.AddSeconds(-5), t0.AddSeconds(1));
            Assert.Empty(log.Read(DateTime.MinValue));
            log.NoteAnswered("s1", t0.AddSeconds(2), t0.AddSeconds(20), "The provider failed.");
            var timing = Assert.Single(log.Read(DateTime.MinValue));
            Assert.Equal((20_000, false, "The provider failed."), (timing.TotalMs, timing.Ok, timing.Error));
        }

        [Fact]
        public async Task APause_IsNoWaitingTime()
        {
            var log = NewLog();
            log.NoteAsked("s1", DateTime.UtcNow.AddDays(-1));
            log.NoteHeld("s1", "w1");
            await Task.Delay(150);
            log.NoteResumed("s1");
            Assert.InRange(log.TakeHeld("s1", "w1").TotalMilliseconds, 0, 120);
            Assert.Equal(TimeSpan.Zero, log.TakeHeld("s1", "w1"));
            Assert.InRange(log.WaitSince("s1", DateTime.UtcNow.AddDays(-1)).TotalSeconds, 0, 5);
            log.NoteAnswered("s1", DateTime.UtcNow, DateTime.UtcNow);
            Assert.Empty(log.Read(DateTime.MinValue));
        }

        [Fact]
        public void PeopleSeeNames_NotIDs()
        {
            var log = NewLog();
            log.NameOf = (_, agent) => agent == "3f2a9c1b7d4e" ? "Market researcher" : null;
            log.Record(new StewardTiming { Kind = StewardTimingKinds.AgentStart, Case = "worker", StewardID = "s1", AgentID = "3f2a9c1b7d4e",
                Error = "Agent 3f2a9c1b7d4e wake failed: no route for 0f8fad5b-d9cb-469f-a165-70867728950e" });
            var timing = Assert.Single(log.Read(DateTime.MinValue));
            Assert.Equal("Market researcher", timing.AgentName);
            Assert.Equal("Agent wake failed: no route for", timing.Error);
        }

        [Fact]
        public void OldMonthsAreDeleted_AndACutShortLineIsSkipped()
        {
            Directory.CreateDirectory(dir);
            string old = Path.Combine(dir, $"timings-{DateTime.UtcNow.AddMonths(-3):yyyy-MM}.jsonl");
            File.WriteAllText(old, "{}\n");
            File.WriteAllText(Path.Combine(dir, $"timings-{DateTime.UtcNow:yyyy-MM}.jsonl"), "{\"Kind\":\"reply\",\"Case\":\"instant reply\"}\n{\"Kind\":\"rep");
            var log = NewLog();
            Assert.Single(log.Read(DateTime.MinValue));
            Assert.False(File.Exists(old));
            log.Record(new StewardTiming { Kind = "reply", Case = "instant reply" });
            Assert.Equal(2, NewLog().Read(DateTime.MinValue).Count); // not glued to the cut-short line
        }
    }
}
