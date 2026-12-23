using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

public sealed class StewardFileStoreTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-steward-files-" + Guid.NewGuid().ToString("N"));
    private readonly MutableTimeProvider clock = new(DateTimeOffset.Parse("2026-07-11T10:00:00Z"));
    private readonly StewardFileStore store;
    private readonly StewardFileActor klives = new(StewardFileActorType.User, "user-1", "Klives");
    private const string StewardID = "steward-test";

    public StewardFileStoreTests()
    {
        store = new StewardFileStore(new StewardFileStoreOptions
        {
            VolumesRoot = Path.Combine(root, "volumes"),
            MetadataRoot = Path.Combine(root, "metadata"),
            MaxFileBytes = 1024 * 1024,
            MaxChunkBytes = 4,
            MinimumFreeDiskBytes = 0,
            UploadTimeToLive = TimeSpan.FromHours(24),
            TimeProvider = clock,
        });
        store.EnsureStewardScaffold(StewardID);
    }

    [Fact]
    public async Task InitialUpload_CommitsUnderInputs_WithHashAndProvenance()
    {
        byte[] bytes = "brandkit"u8.ToArray();
        var session = store.CreateUploadSession(StewardUploadPurpose.Initial, null, klives);
        await store.AppendUploadChunkAsync(session.SessionID, "brand/logo.txt", 0, bytes.Length,
            "text/plain", new MemoryStream(bytes[..4]), klives);
        await store.AppendUploadChunkAsync(session.SessionID, "brand/logo.txt", 4, bytes.Length,
            "text/plain", new MemoryStream(bytes[4..]), klives);

        var result = store.CommitUploadSession(session.SessionID, StewardID, klives);

        var entry = Assert.Single(result.Items).Entry!;
        Assert.Equal("inputs/brand/logo.txt", entry.Path);
        Assert.Equal(StewardFileOrigin.InitialUpload, entry.Origin);
        Assert.Equal(klives, entry.CreatedBy);
        Assert.Equal(klives, store.Stat(StewardID, "inputs/brand", reconcile: false)!.CreatedBy);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), entry.Sha256);
        Assert.Equal("brandkit", await store.ReadTextAsync(StewardID, entry.Path));
        Assert.True(File.Exists(Path.Combine(root, "volumes", StewardID, ".klive", "manifest.json")));
        Assert.Contains(store.ListAudit(StewardID), x => x.Operation == StewardFileOperation.Upload && x.Actor == klives);
    }

    [Fact]
    public async Task Listing_IsPagedSearchableAndGlobFiltered()
    {
        var actor = new StewardFileActor(StewardFileActorType.Commander, "commander", "Commander");
        for (int i = 0; i < 13; i++)
            await store.WriteTextAsync(StewardID, $"shared/item-{i:00}.md", $"item {i}", actor);
        await store.WriteTextAsync(StewardID, "shared/image.png", "not-really-an-image", actor);

        var first = store.List(StewardID, new StewardFileListRequest
        {
            Directory = "shared", Limit = 5, Recursive = false,
        });
        var second = store.List(StewardID, new StewardFileListRequest
        {
            Directory = "shared", Limit = 5, Offset = 5, Recursive = false,
        });
        var filtered = store.List(StewardID, new StewardFileListRequest
        {
            Directory = "shared", Recursive = true, Search = "item-1", Glob = "**/*.md", Limit = 100,
        });

        Assert.Equal(14, first.Total);
        Assert.Equal(5, first.Entries.Count);
        Assert.Empty(first.Entries.Select(x => x.Path).Intersect(second.Entries.Select(x => x.Path)));
        Assert.All(filtered.Entries, x => Assert.EndsWith(".md", x.Path));
        Assert.Contains(filtered.Entries, x => x.Path.EndsWith("item-10.md"));
    }

    [Fact]
    public async Task Commit_RequiresExplicitConflictPolicy_AndKeepBothIsNonDestructive()
    {
        await store.WriteTextAsync(StewardID, "shared/brief.txt", "original", klives);
        var session = store.CreateUploadSession(StewardUploadPurpose.ExistingSteward, StewardID, klives);
        await store.AppendUploadChunkAsync(session.SessionID, "shared/brief.txt", 0, 3,
            "text/plain", new MemoryStream("new"u8.ToArray()), klives);

        Assert.Throws<StewardFileConflictException>(() =>
            store.CommitUploadSession(session.SessionID, StewardID, klives));
        Assert.Equal("original", await store.ReadTextAsync(StewardID, "shared/brief.txt"));

        var result = store.CommitUploadSession(session.SessionID, StewardID, klives,
            new StewardFileCommitOptions { ConflictPolicy = StewardFileConflictPolicy.KeepBoth });
        Assert.Equal("shared/brief (2).txt", Assert.Single(result.Items).CommittedPath);
        Assert.Equal("new", await store.ReadTextAsync(StewardID, "shared/brief (2).txt"));
        Assert.Equal("original", await store.ReadTextAsync(StewardID, "shared/brief.txt"));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("/absolute.txt")]
    [InlineData("C:/drive.txt")]
    [InlineData(".klive/manifest.json")]
    [InlineData("shared//empty.txt")]
    public async Task ManagedPaths_RejectTraversalAbsoluteAndReservedMetadata(string path)
    {
        await Assert.ThrowsAsync<StewardFileException>(() =>
            store.WriteTextAsync(StewardID, path, "blocked", klives));
    }

    [Fact]
    public async Task ContainerAndLegacyStewardPaths_MapToOneWorkspace_AndScriptsUseLf()
    {
        await store.WriteTextAsync(StewardID, "/project/work/job.py", "#!/usr/bin/env python3\r\nprint('ok')\r\n", klives);

        Assert.Equal("#!/usr/bin/env python3\nprint('ok')\n",
            await store.ReadTextAsync(StewardID, "D:/project/work/job.py"));
        string exactHostPath = Path.Combine(root, "volumes", StewardID, "work", "job.py");
        Assert.Equal("#!/usr/bin/env python3\nprint('ok')\n",
            await store.ReadTextAsync(StewardID, exactHostPath));
        Assert.Equal("work/job.py", store.Stat(StewardID, exactHostPath)!.Path);
        Assert.Contains(store.List(StewardID, new StewardFileListRequest
        {
            Directory = Path.GetDirectoryName(exactHostPath),
        }).Entries, entry => entry.Path == "work/job.py");
        Assert.Equal("work/job.py", store.NormalizeRelativePath("/project/work/job.py"));
    }

    [Fact]
    public async Task ManagedMetadata_IsVisibleAndReadable_ButRemainsImmutable()
    {
        var rootListing = store.List(StewardID, new StewardFileListRequest { Recursive = true });
        var listed = store.List(StewardID, new StewardFileListRequest { Directory = ".klive", Recursive = true });

        Assert.DoesNotContain(rootListing.Entries, x => x.Path.StartsWith(".klive", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(listed.Entries, x => x.Path == ".klive/manifest.json");
        Assert.Contains("Derived metadata", await store.ReadTextAsync(StewardID, "/project/.klive/manifest.json"));
        await Assert.ThrowsAsync<StewardFileException>(() =>
            store.WriteTextAsync(StewardID, "/project/.klive/manifest.json", "tampered", klives));
    }

    [Fact]
    public async Task ManagedOperations_PreserveAudit_AndDirectWritesBecomeUnknown()
    {
        var commander = new StewardFileActor(StewardFileActorType.Commander, "commander", "Commander");
        await store.WriteTextAsync(StewardID, "shared/kit/readme.md", "kit", commander);
        var marked = store.SetMetadata(StewardID, "shared/kit/readme.md", true, "Reusable brand kit", commander);
        Assert.True(marked.Important);
        Assert.Equal("Reusable brand kit", marked.Description);

        store.Copy(StewardID, "shared/kit", "work/kit-copy", commander);
        store.Move(StewardID, "work/kit-copy/readme.md", "outputs/readme.md", commander);
        Assert.True(store.Delete(StewardID, "work/kit-copy", recursive: true, commander));
        var cleanReconcile = store.Reconcile(StewardID);
        Assert.Equal(0, cleanReconcile.Created);
        Assert.Equal(0, cleanReconcile.Modified);
        Assert.Equal(0, cleanReconcile.Deleted);

        string direct = Path.Combine(root, "volumes", StewardID, "shared", "from-cli.txt");
        await File.WriteAllTextAsync(direct, "direct");
        var reconciled = store.Stat(StewardID, "shared/from-cli.txt")!;
        Assert.Equal(StewardFileActorType.Unknown, reconciled.CreatedBy.Type);
        Assert.Equal(StewardFileOrigin.Filesystem, reconciled.Origin);

        var operations = store.ListAudit(StewardID, 100).Select(x => x.Operation).ToHashSet();
        Assert.Contains(StewardFileOperation.Write, operations);
        Assert.Contains(StewardFileOperation.Metadata, operations);
        Assert.Contains(StewardFileOperation.Copy, operations);
        Assert.Contains(StewardFileOperation.Move, operations);
        Assert.Contains(StewardFileOperation.Delete, operations);
        Assert.Contains(StewardFileOperation.ReconcileCreate, operations);

        var firstAuditPage = store.ListAudit(StewardID, 3);
        var secondAuditPage = store.ListAudit(StewardID, 3, firstAuditPage[^1].EventID);
        Assert.Equal(3, firstAuditPage.Count);
        Assert.DoesNotContain(secondAuditPage, later => firstAuditPage.Any(first => first.EventID == later.EventID));
    }

    private string Volume(params string[] parts) => Path.Combine([root, "volumes", StewardID, .. parts]);

    private static string Row(StewardFileEntry e) => JsonConvert.SerializeObject(e);

    [Fact]
    public void LargeVolume_ReconcilesEveryFile_AndOutsideChangesShowInTheNextRead()
    {
        const int files = 700;
        for (int i = 0; i < files; i++) File.WriteAllText(Volume("work", $"f{i:0000}.txt"), new string('x', i % 7));
        Assert.Equal(files, store.Reconcile(StewardID).Created);

        var audit = store.ListAudit(StewardID, 1000).Where(x => x.Operation == StewardFileOperation.ReconcileCreate)
            .OrderBy(x => x.EventID).Select(x => x.Path).ToList();
        var onDisk = Directory.EnumerateFiles(Volume("work")).Select(x => "work/" + Path.GetFileName(x)).ToList();
        Assert.Equal(onDisk, audit); // still recorded in the order of the walk

        var whole = new StewardFileListRequest { Directory = "work", Recursive = true, Limit = 500 };
        var page = store.List(StewardID, whole);
        Assert.Equal(files, page.Total);
        foreach (var entry in page.Entries)
        {
            var info = new FileInfo(Volume(entry.Path.Split('/')));
            Assert.Equal(info.Length, entry.Size);
            Assert.Equal(info.LastWriteTimeUtc, entry.FileSystemModifiedUtc);
        }

        File.WriteAllText(Volume("work", "f0003.txt"), "changed outside");
        File.Delete(Volume("work", "f0004.txt"));
        File.WriteAllText(Volume("work", "new.txt"), "new");
        var after = store.List(StewardID, new StewardFileListRequest { Directory = "work", Recursive = true, Glob = "f000*", Limit = 500 });
        Assert.Equal(15, after.Entries.Single(x => x.Path == "work/f0003.txt").Size);
        Assert.DoesNotContain(after.Entries, x => x.Path == "work/f0004.txt");
        Assert.NotNull(store.Stat(StewardID, "work/new.txt"));
    }

    [Fact]
    public async Task ListingAfterAnUnchangedWalk_EqualsTheStoredEntries()
    {
        await store.WriteTextAsync(StewardID, "work/B.md", "b", klives);
        await store.WriteTextAsync(StewardID, "work/a.md", "a", klives);
        store.SetMetadata(StewardID, "work/a.md", true, "kept", klives);
        store.Reconcile(StewardID);

        var walked = store.List(StewardID, new StewardFileListRequest { Recursive = true, Limit = 500 });
        var stored = store.List(StewardID, new StewardFileListRequest { Recursive = true, Limit = 500, Reconcile = false });
        Assert.Equal(stored.Total, walked.Total);
        Assert.Equal(stored.Entries.Select(Row), walked.Entries.Select(Row));

        // The entries of the walk are not kept: a managed listing in between leaves nothing behind.
        store.List(StewardID, new StewardFileListRequest { Directory = ".klive", Recursive = true });
        Assert.Equal(stored.Entries.Select(Row),
            store.List(StewardID, new StewardFileListRequest { Recursive = true, Limit = 500 }).Entries.Select(Row));
    }

    [Fact]
    public async Task ReadsWaitingTogether_ShareOneWalk_ThatStartedAfterTheyAsked()
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var ticket = typeof(StewardFileStore).GetField("walkTicket", hidden)!;
        long Ticket() => (long)ticket.GetValue(store)!;
        var gates = (ConcurrentDictionary<string, SemaphoreSlim>)typeof(StewardFileStore)
            .GetField("operationGates", hidden)!.GetValue(store)!;
        var gate = gates["steward:" + StewardID];
        const int readers = 6;

        await gate.WaitAsync();
        long before = Ticket();
        Task<StewardFileEntry?>[] reads;
        try
        {
            File.WriteAllText(Volume("work", "outside.txt"), "x");
            reads = Enumerable.Range(0, readers).Select(_ => Task.Factory.StartNew(
                () => store.Stat(StewardID, "work/outside.txt"), TaskCreationOptions.LongRunning)).ToArray();
            Assert.True(SpinWait.SpinUntil(() => Ticket() == before + readers, TimeSpan.FromSeconds(20)));
        }
        finally { gate.Release(); }

        Assert.All(await Task.WhenAll(reads), x => Assert.NotNull(x));
        Assert.Equal(before + readers + 1, Ticket()); // each arrival, and one walk

        // A read that arrives later walks again.
        File.WriteAllText(Volume("work", "later.txt"), "x");
        Assert.NotNull(store.Stat(StewardID, "work/later.txt"));
        Assert.Equal(before + readers + 3, Ticket());
    }

    [Fact]
    public async Task ConcurrentReadsAndWrites_EachSeeWhatWasThereWhenTheyAsked()
    {
        await Task.WhenAll(Enumerable.Range(0, 6).Select(worker => Task.Factory.StartNew(() =>
        {
            for (int i = 0; i < 12; i++)
            {
                string name = $"w{worker}-{i}.txt";
                if (worker % 3 == 0) store.WriteTextAsync(StewardID, "work/" + name, "managed", klives).GetAwaiter().GetResult();
                else File.WriteAllText(Volume("work", name), "outside");
                Assert.NotNull(store.Stat(StewardID, "work/" + name));
                Assert.Contains(store.List(StewardID, new StewardFileListRequest { Directory = "work", Limit = 500 }).Entries,
                    x => x.Path == "work/" + name);
                File.Delete(Volume("work", name));
                Assert.Null(store.Stat(StewardID, "work/" + name));
            }
        }, TaskCreationOptions.LongRunning)));
    }

    [Fact]
    public async Task Manifest_IsTheSameDocumentAsBefore()
    {
        await store.WriteTextAsync(StewardID, "work/naïve \u2028 name.md", "é", klives);
        string path = Volume(".klive", "manifest.json");
        var entries = store.List(StewardID, new StewardFileListRequest { Recursive = true, Limit = 500, Reconcile = false }).Entries
            .OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToList();
        string expected = JsonConvert.SerializeObject(new
        {
            generatedUtc = clock.GetUtcNow().UtcDateTime,
            note = "Derived metadata. Use Steward file tools/API to make managed changes.",
            entries,
        }, Formatting.Indented);
        Assert.Equal(new UTF8Encoding(false).GetBytes(expected), File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(Volume(".klive"), "*.tmp"));
    }

    [Fact]
    public void EntryThatVanishesBetweenBeingListedAndRead_IsAbsent()
    {
        string directory = Volume("work", "short-lived");
        string file = Volume("work", "short-lived.txt");
        Directory.CreateDirectory(directory);
        File.WriteAllText(file, "abc");
        Assert.Equal((StewardFileKind.Directory, 0L, Directory.GetLastWriteTimeUtc(directory)),
            StewardFileStore.ReadState(directory, directory: true)!.Value);
        Assert.Equal((StewardFileKind.File, 3L, File.GetLastWriteTimeUtc(file)),
            StewardFileStore.ReadState(file, directory: false)!.Value);

        Directory.Delete(directory);
        File.Delete(file);
        Assert.Null(StewardFileStore.ReadState(directory, directory: true));
        Assert.Null(StewardFileStore.ReadState(file, directory: false));
        Assert.Null(StewardFileStore.ReadState(Path.Combine(directory, "child"), directory: true));
    }

    [Fact]
    public async Task FailedManifestWrite_LeavesThePreviousManifest_AndTheNextReconcileCatchesUp()
    {
        await store.WriteTextAsync(StewardID, "work/first.md", "1", klives);
        string manifest = Volume(".klive", "manifest.json");
        byte[] before = File.ReadAllBytes(manifest);

        // Readable by others but not replaceable, as when a container or a scanner has it open.
        using (new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await store.WriteTextAsync(StewardID, "work/second.md", "2", klives);
            Assert.Equal(before, File.ReadAllBytes(manifest));
            Assert.Empty(Directory.GetFiles(Volume(".klive"), "*.tmp"));
        }

        Assert.Equal("2", await store.ReadTextAsync(StewardID, "work/second.md"));
        store.Reconcile(StewardID);
        Assert.Contains("work/second.md", File.ReadAllText(manifest));
    }

    [Fact]
    public async Task ChunkFailures_RollBackStagedLength_AndRemainResumable()
    {
        var session = store.CreateUploadSession(StewardUploadPurpose.ExistingSteward, StewardID, klives);
        await Assert.ThrowsAsync<StewardFileException>(() => store.AppendUploadChunkAsync(
            session.SessionID, "shared/data.bin", 0, 6, "application/octet-stream",
            new MemoryStream([1, 2, 3, 4, 5]), klives));
        Assert.Empty(store.ListUploadItems(session.SessionID));

        var first = await store.AppendUploadChunkAsync(session.SessionID, "shared/data.bin", 0, 6,
            "application/octet-stream", new MemoryStream([1, 2, 3, 4]), klives);
        Assert.Equal(4, first.ReceivedSize);
        await Assert.ThrowsAsync<StewardFileException>(() => store.AppendUploadChunkAsync(
            session.SessionID, "shared/data.bin", 3, 6, "application/octet-stream",
            new MemoryStream([5, 6]), klives));
        var complete = await store.AppendUploadChunkAsync(session.SessionID, "shared/data.bin", 4, 6,
            "application/octet-stream", new MemoryStream([5, 6]), klives);
        Assert.Equal(6, complete.ReceivedSize);
    }

    [Fact]
    public async Task OneSession_AcceptsThreeDifferentFilesConcurrently()
    {
        var session = store.CreateUploadSession(StewardUploadPurpose.ExistingSteward, StewardID, klives);
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int entered = 0;
        void Signal()
        {
            if (Interlocked.Increment(ref entered) == 3) allEntered.TrySetResult();
        }
        Task[] uploads = Enumerable.Range(0, 3).Select(i => store.AppendUploadChunkAsync(
            session.SessionID, $"shared/parallel-{i}.bin", 0, 1, "application/octet-stream",
            new CoordinatedByteStream((byte)i, Signal, release.Task), klives)).ToArray();

        Task first = await Task.WhenAny(allEntered.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        release.TrySetResult();
        await Task.WhenAll(uploads);

        Assert.Same(allEntered.Task, first);
        Assert.Equal(3, store.ListUploadItems(session.SessionID).Count);
        Assert.True(store.CancelUploadSession(session.SessionID, klives));
    }

    [Fact]
    public void ExpiredSessions_AreClosedAndStagedItemsRemoved()
    {
        var session = store.CreateUploadSession(StewardUploadPurpose.Initial, null, klives);
        clock.Advance(TimeSpan.FromHours(25));

        Assert.Equal(1, store.CleanupExpiredUploads());
        Assert.Equal(StewardUploadStatus.Expired, store.GetUploadSession(session.SessionID)!.Status);
        Assert.Empty(store.ListUploadItems(session.SessionID));
    }

    [Fact]
    public void ToolAudit_OmitsWriteContentsButRetainsHashAndSize()
    {
        string payload = StewardCommanderTools.AuditPayload("write_file", "{\"path\":\"shared/a.txt\",\"content\":\"secret contents\"}")!;
        Assert.DoesNotContain("secret contents", payload);
        Assert.Contains("sha256=", payload);
        Assert.Contains("15 chars", payload);
        Assert.Contains("shared/a.txt", payload);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset utcNow;
        public MutableTimeProvider(DateTimeOffset utcNow) => this.utcNow = utcNow;
        public override DateTimeOffset GetUtcNow() => utcNow;
        public void Advance(TimeSpan by) => utcNow += by;
    }

    private sealed class CoordinatedByteStream : Stream
    {
        private readonly byte value;
        private readonly Action signal;
        private readonly Task release;
        private bool sent;

        public CoordinatedByteStream(byte value, Action signal, Task release)
        {
            this.value = value;
            this.signal = signal;
            this.release = release;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (sent) return 0;
            sent = true;
            signal();
            await release.WaitAsync(cancellationToken);
            buffer.Span[0] = value;
            return 1;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 1;
        public override long Position { get => sent ? 1 : 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
