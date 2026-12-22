using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>
    /// Council store: adversarial deliberation transcripts, one file per Steward. Councils count
    /// against per-wake and per-day caps, read from CountForWake/CountToday.
    /// </summary>
    [Collection("DemiurgeSerial")]
    public class StewardCouncilStoreTests
    {
        private static StewardCouncilStore NewStore() => new(_ => { });
        private static string NewStewardId() => "test_" + Guid.NewGuid().ToString("N");

        private static CouncilSession NewSession(string pid, string? wakeID = "w1") => new()
        {
            StewardID = pid,
            WakeID = wakeID,
            Topic = "Should we pivot?",
            Briefing = "context",
            Roles = new List<string> { "Strategist", "Skeptic" },
            Model = "test/model",
        };

        [Fact]
        public void Create_AssignsId_AndRoundTrips()
        {
            var store = NewStore();
            string pid = NewStewardId();
            var created = store.Create(NewSession(pid));
            Assert.NotEmpty(created.CouncilID);

            var fetched = store.Get(pid, created.CouncilID)!;
            Assert.Equal("Should we pivot?", fetched.Topic);
            Assert.Equal(CouncilStatus.Running, fetched.Status);
            Assert.Equal(2, fetched.Roles.Count);
        }

        [Fact]
        public void Update_OverwritesSameId()
        {
            var store = NewStore();
            string pid = NewStewardId();
            var s = store.Create(NewSession(pid));
            s.Status = CouncilStatus.Completed;
            s.VerdictText = "Do it.";
            s.Statements.Add(new CouncilStatement { Role = "Chair", Round = 3, Text = "Do it." });
            store.Update(s);

            var fetched = store.Get(pid, s.CouncilID)!;
            Assert.Equal(CouncilStatus.Completed, fetched.Status);
            Assert.Equal("Do it.", fetched.VerdictText);
            Assert.Single(fetched.Statements);
            Assert.Single(store.List(pid)); // update, not append
        }

        [Fact]
        public void CountForWake_And_CountToday()
        {
            var store = NewStore();
            string pid;
            int today;
            DateTime day;
            do   // again if UTC midnight passed in between: the first sessions are then yesterday's
            {
                day = DateTime.UtcNow.Date;
                pid = NewStewardId();
                store.Create(NewSession(pid, "wakeA"));
                store.Create(NewSession(pid, "wakeA"));
                store.Create(NewSession(pid, "wakeB"));
                var yesterdays = NewSession(pid, "wakeOld");
                yesterdays.CreatedAt = day.AddSeconds(-1);
                store.Create(yesterdays);
                today = store.CountToday(pid);
            }
            while (DateTime.UtcNow.Date != day);

            Assert.Equal(2, store.CountForWake(pid, "wakeA"));
            Assert.Equal(1, store.CountForWake(pid, "wakeB"));
            Assert.Equal(0, store.CountForWake(pid, null));
            Assert.Equal(3, today);
        }

        [Fact]
        public void List_NewestFirst()
        {
            var store = NewStore();
            string pid = NewStewardId();
            var older = NewSession(pid);
            older.CreatedAt = DateTime.UtcNow.AddMinutes(-1);
            var a = store.Create(older);
            var b = store.Create(NewSession(pid));
            var list = store.List(pid);
            Assert.Equal(b.CouncilID, list[0].CouncilID);
            Assert.Equal(a.CouncilID, list[1].CouncilID);
        }

        [Fact]
        public void SurvivesNewStoreInstance()
        {
            string pid = NewStewardId();
            var created = NewStore().Create(NewSession(pid));
            Assert.NotNull(NewStore().Get(pid, created.CouncilID));
        }

        [Fact]
        public async Task ConcurrentCreates_AllPersisted()
        {
            var store = NewStore();
            string pid = NewStewardId();
            const int n = 20;
            var tasks = Enumerable.Range(0, n).Select(i => Task.Run(() => store.Create(NewSession(pid, $"w{i}")))).ToArray();
            await Task.WhenAll(tasks);
            Assert.Equal(n, store.List(pid).Count);
        }
    }
}
