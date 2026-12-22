using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Tests.OmniBlox;

namespace Omnipotent.Tests.AuditFixes.P076OmniBlox;

public class StoreAndCacheTests
{
    private static OmniBloxStore Loaded(string root)
    {
        var store = new OmniBloxStore(root);
        store.Load();
        return store;
    }

    private static void AddTask(OmniBloxStore store, string title) =>
        store.Mutate(s => { s.FileOwnerTask(default, "k-" + title, title, "", null, DateTime.UtcNow); });

    private static void AddGame(OmniBloxStore store, string id, string title) =>
        store.Mutate(s => { s.Games[id] = new GameDossier { GameId = id, WorkingTitle = title }; s.MarkGame(id); });

    // ─────────────── I0452 ───────────────

    [Theory]
    [InlineData("studio.json")]
    [InlineData("games/g1/dossier.json")]
    public async Task AFileThatStaysLocked_FailsTheLoad_AndIsLeftAsItWas(string file)
    {
        using var dir = new TempDir();
        var store = Loaded(dir.Path);
        AddTask(store, "keep me");
        AddGame(store, "g1", "A");
        await store.FlushAsync();
        string path = Path.Combine(dir.Path, file), before = File.ReadAllText(path);

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var starting = new OmniBloxStore(dir.Path) { LoadRetryFor = TimeSpan.FromMilliseconds(200) };
            Assert.Throws<IOException>(starting.Load);
        }
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.corrupt-*", SearchOption.AllDirectories));
        var again = Loaded(dir.Path);
        Assert.Equal("keep me", again.Read(s => s.Studio.OwnerTasks.Single().Title));
        Assert.Equal("A", again.Read(s => s.Game("g1")!.WorkingTitle));
    }

    [Fact]
    public async Task AFileLockedForAMoment_IsWaitedFor()
    {
        using var dir = new TempDir();
        var store = Loaded(dir.Path);
        AddTask(store, "keep me");
        await store.FlushAsync();

        var held = new FileStream(Path.Combine(dir.Path, "studio.json"), FileMode.Open, FileAccess.Read, FileShare.None);
        var loading = Task.Run(() => Loaded(dir.Path));
        await Task.Delay(300);
        Assert.False(loading.IsCompleted);
        held.Dispose();
        Assert.Equal("keep me", (await loading).Read(s => s.Studio.OwnerTasks.Single().Title));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("")]
    public void AnUnreadableStudioFile_IsKeptAside(string text)
    {
        using var dir = new TempDir();
        File.WriteAllText(Path.Combine(dir.Path, "studio.json"), text);
        Assert.Empty(Loaded(dir.Path).Read(s => s.Studio.OwnerTasks.ToList()));
        Assert.Equal(text, File.ReadAllText(Assert.Single(Directory.GetFiles(dir.Path, "studio.json.corrupt-*"))));
    }

    [Fact]
    public void AnUnreadableStudioFileThatCannotBeMovedAside_FailsTheLoad()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "studio.json");
        File.WriteAllText(path, "{ not json");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(new OmniBloxStore(dir.Path) { LoadRetryFor = TimeSpan.FromMilliseconds(100) }.Load);
        Assert.Equal("{ not json", File.ReadAllText(path));
    }

    // ─────────────── I0453, I0776 ───────────────

    [Fact]
    public async Task AFailedWrite_StaysDueForTheNextFlush_AndTheOtherFilesAreWritten()
    {
        using var dir = new TempDir();
        var store = Loaded(dir.Path);
        AddGame(store, "g1", "one");
        AddGame(store, "g2", "two");
        store.Mutate(s => { s.AddEvent(EventLevel.Info, "test", "first"); });
        string blocked = Path.Combine(dir.Path, "games", "g1", "dossier.json.tmp");
        Directory.CreateDirectory(Path.GetDirectoryName(blocked)!);
        using (new FileStream(blocked, FileMode.Create, FileAccess.Write, FileShare.None))
            await Assert.ThrowsAsync<IOException>(store.FlushAsync);

        var meanwhile = Loaded(dir.Path);
        Assert.Null(meanwhile.Read(s => s.Game("g1")));
        Assert.Equal("two", meanwhile.Read(s => s.Game("g2")!.WorkingTitle));
        Assert.Equal("first", Assert.Single(meanwhile.Read(s => s.Events.ToList())).Message);

        await store.FlushAsync(); // nothing changed since
        var after = Loaded(dir.Path);
        Assert.Equal("one", after.Read(s => s.Game("g1")!.WorkingTitle));
        Assert.Single(after.Read(s => s.Events.ToList()));
    }

    [Fact]
    public async Task EventsThatCouldNotBeAppended_AreKeptInOrder()
    {
        using var dir = new TempDir();
        var store = Loaded(dir.Path);
        store.Mutate(s => { s.AddEvent(EventLevel.Info, "test", "one"); s.AddEvent(EventLevel.Info, "test", "two"); });
        using (new FileStream(Path.Combine(dir.Path, "events.jsonl"), FileMode.Create, FileAccess.Write, FileShare.None))
            await Assert.ThrowsAsync<IOException>(store.FlushAsync);
        store.Mutate(s => { s.AddEvent(EventLevel.Info, "test", "three"); });
        await store.FlushAsync();
        Assert.Equal(new[] { "one", "two", "three" }, Loaded(dir.Path).Read(s => s.Events.Select(e => e.Message).ToArray()));
    }

    [Fact]
    public async Task TheFlusher_TriesAFailedWriteAgain_WithoutANewChange()
    {
        using var dir = new TempDir();
        int failures = 0;
        var store = new OmniBloxStore(dir.Path, m => { if (m.Contains("flush failed")) Interlocked.Increment(ref failures); }) { RetryFlushAfter = TimeSpan.FromMilliseconds(100) };
        store.Load();
        var held = new FileStream(Path.Combine(dir.Path, "studio.json.tmp"), FileMode.Create, FileAccess.Write, FileShare.None);
        store.StartFlusher();
        AddTask(store, "written late");
        await Until(() => Volatile.Read(ref failures) > 0);
        held.Dispose();
        await Until(() => File.Exists(Path.Combine(dir.Path, "studio.json")));
        await store.StopAsync();
        Assert.Equal("written late", Loaded(dir.Path).Read(s => s.Studio.OwnerTasks.Single().Title));
    }

    private static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 200 && !done(); i++) await Task.Delay(50);
        Assert.True(done());
    }

    // ─────────────── I0777 ───────────────

    [Fact]
    public async Task PastTheQueueLimit_NewComputationsAreRefused_AndWaitingOnesStillShared()
    {
        var cache = new SingleFlightCache(TimeSpan.FromMinutes(10), 48, 1, maxQueued: 2);
        using var gate = new ManualResetEventSlim();
        int builds = 0;
        object Build() { Interlocked.Increment(ref builds); gate.Wait(); return new object(); }

        var running = cache.GetAsync("a", Build);
        var queued = new[] { cache.GetAsync("b", Build), cache.GetAsync("c", Build) };
        for (int i = 0; i < 100; i++)
            await Assert.ThrowsAsync<SingleFlightBusyException>(() => cache.GetAsync("camera " + i, Build));
        var joined = cache.GetAsync("b", Build);
        gate.Set();
        await running;
        Assert.Same(await queued[0], await joined);
        await queued[1];
        Assert.Equal(3, builds);
        // A refusal is not kept: the same request is served once there is room.
        Assert.NotNull(await cache.GetAsync("camera 1", Build));
    }

    [Fact]
    public async Task AComputationThatWaitedTooLong_NeverRuns()
    {
        var cache = new SingleFlightCache(TimeSpan.FromMinutes(10), 48, 1, queueFor: TimeSpan.FromMilliseconds(100));
        using var gate = new ManualResetEventSlim();
        var running = cache.GetAsync("a", () => { gate.Wait(); return new object(); });
        int late = 0;
        await Assert.ThrowsAsync<SingleFlightBusyException>(() => cache.GetAsync("b", () => { late++; return new object(); }));
        gate.Set();
        await running;
        Assert.Equal(0, late);
        Assert.NotNull(await cache.GetAsync("b", () => { late++; return new object(); }));
        Assert.Equal(1, late);
    }
}
