using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>Several events in one write: numbered, published, read and recovered as if they had been appended one by one.</summary>
    public class EventLogAppendManyTests
    {
        private static string NewId() => "many_" + Guid.NewGuid().ToString("N");
        private static string PathOf(string id) => Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeEventLogDirectory), id + ".log.jsonl");
        private static string Text(IEnumerable<StewardEvent> events) => string.Join("\n", events.Select(JsonConvert.SerializeObject));
        private static StewardEvent Event(string id, int i, string type = StewardEventTypes.ToolResult) =>
            new() { StewardID = id, Type = type, Text = "event " + i + " é" };

        [Fact]
        public void TheyAreNumberedAndPublishedInOrder_AndMemoryAgreesWithTheFile()
        {
            string id = NewId();
            var store = new StewardEventLogStore(_ => { });
            store.Append(Event(id, 1));
            store.ReadTail(id, 10); // from here on the newest events are held in memory
            store.ListExternalActions(id);
            var published = new List<long>();
            store.EventAppended += e => published.Add(e.Sequence);

            store.AppendMany([Event(id, 2), Event(id, 3, StewardEventTypes.ExternalAction), Event(id, 4)]);
            store.Append(Event(id, 5));

            Assert.Equal(new long[] { 2, 3, 4, 5 }, published);
            Assert.Equal(5, store.GetLastSequence(id));
            Assert.Equal(3, Assert.Single(store.ListExternalActions(id)).Sequence);
            var file = new StewardEventLogStore(_ => { }) { NewestInMemoryEnabled = false };
            Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, store.ReadTail(id, 10).Select(e => e.Sequence));
            Assert.Equal(Text(file.ReadTail(id, 10)), Text(store.ReadTail(id, 10)));
        }

        [Fact]
        public void AnOldCursorFindsItsPlaceInsideABatch()
        {
            string id = NewId();
            var store = new StewardEventLogStore(_ => { });
            Assert.Null(store.GetLastOfType(id, StewardEventTypes.ToolResult)); // builds the index, which the append then extends
            store.AppendMany(Enumerable.Range(1, 600).Select(i => Event(id, i)).ToList());
            foreach (long since in new long[] { 0, 126, 127, 128, 129, 300 })
                Assert.Equal(Enumerable.Range(1, 5).Select(i => since + i), store.ReadSince(id, since, 5).Select(e => e.Sequence));
        }

        [Fact]
        public void APowerCutInTheLastRecordKeepsTheFirst_AndTheLogGoesOn()
        {
            string id = NewId();
            new StewardEventLogStore(_ => { }).AppendMany([Event(id, 1), Event(id, 2)]);
            using (var fs = new FileStream(PathOf(id), FileMode.Open)) fs.SetLength(fs.Length - 20);

            var restarted = new StewardEventLogStore(_ => { });
            Assert.Equal("event 1 é", Assert.Single(restarted.ReadTail(id, 10)).Text);
            restarted.AppendMany([Event(id, 3), Event(id, 4)]);
            Assert.Equal(new long[] { 1, 2, 3 }, restarted.ReadTail(id, 10).Select(e => e.Sequence));
            Assert.Equal(new[] { "event 1 é", "event 3 é", "event 4 é" }, new StewardEventLogStore(_ => { }).ReadTail(id, 10).Select(e => e.Text));
        }

        [Fact]
        public void AWriteThatFailsIsNotShown_AndTheNextAsksTheFileForItsNumber()
        {
            string id = NewId();
            var store = new StewardEventLogStore(_ => { });
            store.Append(Event(id, 1));
            store.ReadTail(id, 10);
            int published = 0;
            store.EventAppended += _ => published++;
            using (new FileStream(PathOf(id), FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.ThrowsAny<IOException>(() => store.AppendMany([Event(id, 2), Event(id, 3)]));
            Assert.Equal(0, published);
            Assert.Single(store.ReadTail(id, 10));

            // As if the first record of the failed write had reached the disk after all.
            var written = Event(id, 2);
            written.Sequence = 2;
            File.AppendAllText(PathOf(id), JsonConvert.SerializeObject(written) + Environment.NewLine);
            Assert.Equal(3, store.Append(Event(id, 3)).Sequence);
        }

        [Fact]
        public void EventsOfTwoStewardsAreRefusedTogether()
        {
            string one = NewId(), two = NewId();
            Assert.Throws<ArgumentException>(() => new StewardEventLogStore(_ => { }).AppendMany([Event(one, 1), Event(two, 1)]));
            Assert.False(File.Exists(PathOf(one)));
            Assert.False(File.Exists(PathOf(two)));
        }

        /// <summary>Those who wait while the disk confirms a write are written together by the next, in the order they came.</summary>
        [Fact]
        public async Task WhoeverWaits_IsWrittenByTheNext_AndHearsOfItsOwnFailureOnly()
        {
            string id = NewId();
            var store = new StewardEventLogStore(_ => { });
            using var inside = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var published = new List<long>();
            store.EventAppended += e =>
            {
                published.Add(e.Sequence);
                if (e.Sequence != 1) return;
                inside.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            };
            var first = Task.Factory.StartNew(() => store.Append(Event(id, 1)), TaskCreationOptions.LongRunning);
            Assert.True(inside.Wait(TimeSpan.FromSeconds(30)));

            int writes = 0;
            using var watcher = new FileSystemWatcher(Path.GetDirectoryName(PathOf(id))!, Path.GetFileName(PathOf(id))) { NotifyFilter = NotifyFilters.Size, EnableRaisingEvents = true };
            watcher.Changed += (_, _) => Interlocked.Increment(ref writes);
            var waiting = new List<Task<StewardEvent>>();
            for (int i = 2; i <= 21; i++)
            {
                int number = i;
                waiting.Add(Task.Factory.StartNew(() => store.Append(Event(id, number)), TaskCreationOptions.LongRunning));
                Assert.True(SpinWait.SpinUntil(() => store.WaitingToAppend(id) == number - 1, TimeSpan.FromSeconds(30)));
            }
            release.Set();
            await first;
            var stored = await Task.WhenAll(waiting).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(Enumerable.Range(2, 20).Select(i => (long)i), stored.Select(e => e.Sequence));
            Assert.Equal(Enumerable.Range(1, 21).Select(i => (long)i), published);
            Assert.Equal(stored.Select(e => e.Text), new StewardEventLogStore(_ => { }) { NewestInMemoryEnabled = false }.ReadTail(id, 20).Select(e => e.Text));
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref writes) > 0, TimeSpan.FromSeconds(10)), "the file was not watched");
            Assert.InRange(writes, 1, 5); // twenty events, not twenty writes
            Assert.Equal(22, store.Append(Event(id, 22)).Sequence);
        }

        [Fact]
        public async Task WritersSideBySideNeverShareANumberOrSplitABatch()
        {
            string id = NewId();
            var store = new StewardEventLogStore(_ => { });
            await Task.WhenAll(Enumerable.Range(0, 6).Select(w => Task.Run(() =>
            {
                for (int i = 0; i < 5; i++)
                {
                    var pair = new[] { Event(id, w), Event(id, w) };
                    store.AppendMany(pair);
                    Assert.Equal(pair[0].Sequence + 1, pair[1].Sequence);
                }
            })));
            Assert.Equal(Enumerable.Range(1, 60).Select(i => (long)i), store.ReadTail(id, 100).Select(e => e.Sequence));
        }
    }
}
