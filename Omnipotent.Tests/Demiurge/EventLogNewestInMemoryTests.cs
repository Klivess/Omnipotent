using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>The newest events of a log answered from memory: the same answers as the file, whatever happens to it.</summary>
    public class EventLogNewestInMemoryTests
    {
        private static string NewId() => "newest_" + Guid.NewGuid().ToString("N");
        private static string PathOf(string id) => Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeEventLogDirectory), id + ".log.jsonl");
        private static string Text(IEnumerable<StewardEvent> events) => string.Join("\n", events.Select(JsonConvert.SerializeObject));

        private static StewardEvent Event(string id, int i, int payload = 0) => new()
        {
            StewardID = id, Type = i % 5 == 0 ? StewardEventTypes.ExternalAction : StewardEventTypes.ToolResult, Text = "event " + i + " é — 😀",
            PayloadJson = payload == 0 ? null : JsonConvert.SerializeObject(new string('é', payload)), ArtifactIDs = { "a" + i },
        };

        [Fact]
        public void EveryReadGivesWhatTheFileGives()
        {
            var random = new Random(7);
            string id = NewId();
            // Most of the log is there already (each append waits for the disk); the rest takes it past the events kept.
            new StewardEventLogStore(_ => { }).Append(Event(id, 1));
            File.AppendAllLines(PathOf(id), Enumerable.Range(2, 1849).Select(i =>
            {
                var written = Event(id, i);
                written.Sequence = i;
                return JsonConvert.SerializeObject(written);
            }));
            var memory = new StewardEventLogStore(_ => { });
            var file = new StewardEventLogStore(_ => { }) { NewestInMemoryEnabled = false };
            for (int i = 1851; i <= 2350; i++)
            {
                if (i == 1950) File.AppendAllText(PathOf(id), "{\"Sequence\":9999,\"torn"); // a hard stop mid-record
                memory.Append(Event(id, i, random.Next(12) == 0 ? random.Next(9000) : 0));
                if (random.Next(15) != 0) continue;
                int count = random.Next(1, 700);
                long since = random.Next(-5, i + 3);
                Assert.Equal(Text(file.ReadTail(id, count)), Text(memory.ReadTail(id, count)));
                Assert.Equal(Text(file.ReadRecentSince(id, since, count)), Text(memory.ReadRecentSince(id, since, count)));
            }
            for (long since = 0; since <= 2350; since += 97)
                Assert.Equal(Text(new StewardEventLogStore(_ => { }) { NewestInMemoryEnabled = false }.ReadSince(id, since, 300)), Text(memory.ReadSince(id, since, 300)));
        }

        [Fact]
        public void AChangedEventStaysTheCallersOwn()
        {
            string id = NewId();
            var store = new StewardEventLogStore(_ => { });
            store.Append(Event(id, 1));
            store.ReadTail(id, 5)[0].Text = "changed";
            store.ReadTail(id, 5)[0].ArtifactIDs.Add("changed");
            var read = store.ReadTail(id, 5).Single();
            Assert.Equal("event 1 é — 😀", read.Text);
            Assert.Equal(["a1"], read.ArtifactIDs);
        }

        [Fact]
        public void AnotherWriterAReplacedFileAndADeletedOneAreSeen()
        {
            string id = NewId();
            var store = new StewardEventLogStore(_ => { });
            for (int i = 1; i <= 5; i++) store.Append(Event(id, i));
            Assert.Equal(5, store.ReadTail(id, 10).Count);
            new StewardEventLogStore(_ => { }).Append(Event(id, 6));
            Assert.Equal(6, store.ReadTail(id, 10).Count);
            File.WriteAllLines(PathOf(id), File.ReadAllLines(PathOf(id)).Take(2));
            Assert.Equal(2, store.ReadTail(id, 10).Count);
            File.Delete(PathOf(id));
            Assert.Empty(store.ReadTail(id, 10));
        }

        [Fact]
        public void AnEditThatKeepsTheLengthIsFoundByTheCheck()
        {
            string id = NewId();
            var said = new List<string>();
            var now = DateTime.UtcNow;
            var store = new StewardEventLogStore(line => { lock (said) said.Add(line); }) { UtcNow = () => now };
            for (int i = 1; i <= 5; i++) store.Append(Event(id, i));
            store.ReadTail(id, 10);
            File.WriteAllText(PathOf(id), File.ReadAllText(PathOf(id)).Replace("event 3", "EVENT 3"));
            now += StewardEventLogStore.NewestEvents.CheckEvery;
            store.ReadTail(id, 10);
            Assert.True(SpinWait.SpinUntil(() => { lock (said) return said.Count > 0; }, 10_000));
            Assert.StartsWith("EVENT 3", store.ReadTail(id, 10)[2].Text);
        }

        [Fact]
        public async Task ReadersDoNotWaitForAWriteTheDiskHolds()
        {
            string id = NewId();
            var store = new StewardEventLogStore(_ => { });
            for (int i = 1; i <= 300; i++) store.Append(Event(id, i));
            store.ReadTail(id, 200);
            store.ListExternalActions(id);
            using var reached = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            store.EventAppended += _ => { reached.Set(); release.Wait(); }; // the append lock is held here, as during a slow flush
            var append = Task.Run(() => store.Append(Event(id, 301)));
            Assert.True(reached.Wait(10_000));
            try
            {
                var reads = Task.Run(() => (store.ReadTail(id, 200).Count, store.ReadSince(id, 250).Count, store.ListExternalActions(id).Count));
                Assert.Equal((200, 51, 60), await reads.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            finally { release.Set(); await append; }
        }

        [Fact]
        public void ARecordOnItsWayToTheDiskIsNotShownAndDoesNotSendReadersToIt()
        {
            var newest = new StewardEventLogStore.NewestEvents();
            var first = Event("x", 1); first.Sequence = 1;
            var second = Event("x", 2); second.Sequence = 2;
            newest.Remember([first], 100, true, newest.Version, DateTime.UtcNow);
            newest.BeginAppend();
            // Windows holds the question back until the write is through, so it must not be asked.
            Assert.True(newest.TryRead(0, 10, () => throw new InvalidOperationException("asked the file during a write"), out var during));
            Assert.Single(during);
            newest.EndAppend(second, 100, 200);
            Assert.True(newest.TryRead(0, 10, () => 200, out var after));
            Assert.Equal(2, after.Count);
            // An append that lands while the length is being asked is no reason to forget.
            var third = Event("x", 3); third.Sequence = 3;
            Assert.True(newest.TryRead(0, 10, () => { newest.BeginAppend(); newest.EndAppend(third, 200, 225); return 200; }, out var raced));
            Assert.Equal(3, raced.Count);
            newest.BeginAppend();
            newest.EndAppend(null, 225, 250);
            Assert.False(newest.TryRead(0, 10, () => 250, out _));
        }

        [Fact]
        public void AReadThatRacedAnAppendIsNotRemembered()
        {
            var newest = new StewardEventLogStore.NewestEvents();
            var first = Event("x", 1); first.Sequence = 1;
            long before = newest.Version;
            newest.BeginAppend();
            newest.EndAppend(first, 0, 100);
            newest.Remember([first], 100, true, before, DateTime.UtcNow);
            Assert.False(newest.TryRead(0, 10, () => 100, out _));
        }

        [Fact]
        public async Task ReadersAndWritersTogetherNeverMissOrRepeatAnEvent()
        {
            string id = NewId();
            var store = new StewardEventLogStore(_ => { });
            var writers = Enumerable.Range(0, 4).Select(w => Task.Run(() => { for (int i = 0; i < 150; i++) store.Append(Event(id, i)); })).ToArray();
            var all = Task.WhenAll(writers);
            var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
            {
                long cursor = 0;
                while (true)
                {
                    bool last = all.IsCompleted;
                    foreach (var e in store.ReadSince(id, cursor, 40))
                    {
                        Assert.Equal(cursor + 1, e.Sequence);
                        cursor = e.Sequence;
                    }
                    if (last && cursor == 600) return;
                }
            })).ToArray();
            await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(60));
        }
    }
}
