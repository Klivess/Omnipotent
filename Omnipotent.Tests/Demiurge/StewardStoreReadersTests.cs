using System.Reflection;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>Asking for a Steward does not wait for another one's record to reach the disk, and never shows an older one.</summary>
    public sealed class StewardStoreReadersTests : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "steward-store-readers", Guid.NewGuid().ToString("N"));
        private string Index => Path.Combine(folder, "stewards.json");
        private StewardStore NewStore() => new(_ => { }, Index);
        private static Steward Create(StewardStore store, string name) => store.CreateSteward(name, "goal", 10, 0, 0, 3);

        public void Dispose() { try { Directory.Delete(folder, recursive: true); } catch { } }

        [Fact]
        public async Task ReadersDoNotWaitWhileASaveHoldsTheStore()
        {
            var store = NewStore();
            var steward = Create(store, "one");
            object gate = typeof(StewardStore).GetField("gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var saving = Task.Run(() => { lock (gate) { held.Set(); release.Wait(TimeSpan.FromSeconds(30)); } });
            Assert.True(held.Wait(TimeSpan.FromSeconds(10)));
            try
            {
                var read = Task.Run(() => (store.GetSteward(steward.StewardID), store.ListStewards().Count));
                var (found, count) = await read.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Same(steward, found);
                Assert.Equal(1, count);
            }
            finally { release.Set(); await saving; }
        }

        [Fact]
        public void EveryChangeIsVisibleWhenItsCallReturns()
        {
            var store = NewStore();
            var one = Create(store, "one");
            var two = Create(store, "two");
            Assert.Same(two, store.GetSteward(two.StewardID));

            var replaced = JsonConvert.DeserializeObject<Steward>(JsonConvert.SerializeObject(one))!;
            replaced.Name = "one, changed";
            store.SaveSteward(replaced);
            Assert.Same(replaced, store.GetSteward(one.StewardID));

            store.ListStewards().Clear(); // the caller's own list
            Assert.Equal(2, store.ListStewards().Count);

            Assert.True(store.RemoveSteward(two.StewardID));
            Assert.Null(store.GetSteward(two.StewardID));
            Assert.Equal("one, changed", Assert.Single(NewStore().ListStewards()).Name);
        }

        [Fact]
        public void ASaveThatFailsLeavesReadersWithWhatWasSaved()
        {
            var store = NewStore();
            var one = Create(store, "one");
            using (new FileStream(Index, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.ThrowsAny<Exception>(() => Create(store, "two"));
            Assert.Equal(new[] { one.StewardID }, store.ListStewards().Select(s => s.StewardID));
        }

        [Fact]
        public void AnIndexRepairedByHandIsSeenAgain()
        {
            var one = Create(NewStore(), "one");
            string good = File.ReadAllText(Index);
            foreach (string file in Directory.GetFiles(folder)) File.WriteAllText(file, "{ not an index");
            var store = NewStore();
            Assert.NotNull(store.LoadError);
            Assert.Empty(store.ListStewards());

            File.WriteAllText(Index, good);
            var two = Create(store, "two");
            Assert.Equal(new[] { one.StewardID, two.StewardID }, store.ListStewards().Select(s => s.StewardID));
        }
    }
}
