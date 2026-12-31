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

    private SemaphoreSlim StewardGate() => ((ConcurrentDictionary<string, SemaphoreSlim>)typeof(StewardFileStore)
        .GetField("operationGates", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!)["steward:" + StewardID];

    private StewardFileListResult All() => store.List(StewardID, new StewardFileListRequest { Recursive = true, Limit = 500 });

    private IEnumerable<string> Recorded() => store.List(StewardID, new StewardFileListRequest { Recursive = true, Limit = 500, Reconcile = false }).Entries.Select(e => e.Path);

    [Fact]
    public async Task ListingsAskedForDuringALook_ShareTheOneAfterIt()
    {
        var gate = StewardGate();
        await gate.WaitAsync();
        Task<StewardFileReconcileResult> first, second;
        try
        {
            File.WriteAllText(Volume("work", "outside.txt"), "x");
            first = store.LookBelowAsync(StewardID, ""); // reads the disk, then waits to record what it found
            Thread.Sleep(200);
            File.WriteAllText(Volume("work", "later.txt"), "x");
            second = store.LookBelowAsync(StewardID, "");
            Assert.NotSame(first, second); // the first may already have passed the folder
            for (int i = 0; i < 5; i++) Assert.Same(second, store.LookBelowAsync(StewardID, ""));
            Assert.False(first.IsCompleted);
        }
        finally { gate.Release(); }
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Contains("work/later.txt", Recorded());
        Assert.NotSame(second, store.LookBelowAsync(StewardID, ""));
    }

    [Fact]
    public async Task AnOperation_ComparesOnlyWhatItTouches()
    {
        Directory.CreateDirectory(Volume("work", "Far", "Deep"));
        File.WriteAllText(Volume("work", "Far", "Deep", "Notes.TXT"), "outside");
        File.WriteAllText(Volume("shared", "near.txt"), "outside");

        await store.WriteTextAsync(StewardID, "outputs/report.md", "1", klives);
        Assert.NotNull(store.Stat(StewardID, "outputs/report.md"));
        store.List(StewardID, new StewardFileListRequest { Directory = "outputs" });
        Assert.DoesNotContain("shared/near.txt", Recorded());

        // One folder is compared with the disk whatever else is in the volume.
        Assert.Contains(store.List(StewardID, new StewardFileListRequest { Directory = "shared" }).Entries, e => e.Path == "shared/near.txt");
        Assert.DoesNotContain(Recorded(), path => path.StartsWith("work/Far", StringComparison.OrdinalIgnoreCase));

        // Found by a name in another case, recorded under the one it has.
        Assert.Equal("work/Far/Deep/Notes.TXT", store.Stat(StewardID, "WORK/far/deep/notes.txt")!.Path);
        Assert.Superset(new HashSet<string> { "work", "work/Far", "work/Far/Deep", "work/Far/Deep/Notes.TXT" }, Recorded().ToHashSet());
        Assert.Equal(1, Recorded().Count(path => path.Equals("work/far", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(StewardFileActorType.Unknown, store.Stat(StewardID, "work/Far")!.CreatedBy.Type);
        Assert.Null(store.Stat(StewardID, "work/Far/Deep/none.txt"));
        Assert.Null(store.Stat(StewardID, "outputs/report.md/below.txt")); // a file has nothing below it
    }

    [Fact]
    public async Task FoldersThatCommandsRemovedOrReplaced_TakeWhatWasInThemAlong()
    {
        foreach (string folder in new[] { "gone", "replaced" })
        {
            await store.WriteTextAsync(StewardID, $"work/{folder}/a/one.txt", "1", klives);
            await store.WriteTextAsync(StewardID, $"work/{folder}/two.txt", "2", klives);
            Directory.Delete(Volume("work", folder), recursive: true);
        }
        File.WriteAllText(Volume("work", "replaced"), "a file now");

        Assert.Null(store.Stat(StewardID, "work/gone/a/one.txt"));
        Assert.DoesNotContain(Recorded(), path => path.StartsWith("work/gone"));
        Assert.Equal(StewardFileKind.File, store.Stat(StewardID, "work/replaced")!.Kind);
        Assert.DoesNotContain(Recorded(), path => path.StartsWith("work/replaced/"));

        await store.WriteTextAsync(StewardID, "work/again/a/one.txt", "1", klives);
        Directory.Delete(Volume("work", "again"), recursive: true);
        Assert.DoesNotContain(All().Entries, e => e.Path.StartsWith("work/again"));
        Assert.Equal(3, store.ListAudit(StewardID).Count(e => e.Operation == StewardFileOperation.ReconcileDelete && e.Path.StartsWith("work/again")));
    }

    [Fact]
    public void CopyingAndMovingAFolder_TakesFilesAlongThatCommandsMade()
    {
        Directory.CreateDirectory(Volume("work", "src", "lib"));
        File.WriteAllText(Volume("work", "src", "lib", "a.py"), "a");
        store.Copy(StewardID, "work/src", "shared/copy", klives);
        Assert.Equal(klives, store.Stat(StewardID, "shared/copy/lib/a.py", reconcile: false)!.CreatedBy);

        File.WriteAllText(Volume("work", "src", "lib", "b.py"), "b");
        store.Move(StewardID, "work/src", "outputs/src", klives);
        var moved = All().Entries.Select(e => e.Path).ToList();
        Assert.Contains("outputs/src/lib/a.py", moved);
        Assert.Contains("outputs/src/lib/b.py", moved);
        Assert.DoesNotContain(moved, path => path.StartsWith("work/src"));
    }

    [Fact]
    public void AFileThatIsStillBeingWritten_IsListedWithItsSizeSoFar()
    {
        using var running = new FileStream(Volume("work", "job.log"), FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        foreach (int size in new[] { 1000, 5000 })
        {
            running.SetLength(size);
            running.Flush(true);
            Assert.Equal(size, store.List(StewardID, new StewardFileListRequest { Directory = "work" }).Entries.Single(e => e.Path == "work/job.log").Size);
            Assert.Equal(size, All().Entries.Single(e => e.Path == "work/job.log").Size);
        }
    }

    /// <summary>Looking through the volume takes no turn among the Steward's own operations, so it meets files halfway
    /// through being written, moved and deleted. None of that may be recorded as somebody else's change.</summary>
    [Fact]
    public async Task LookingThrough_WhileTheStewardWorks_RecordsNothingAsAnOutsideChange()
    {
        await store.WriteTextAsync(StewardID, "work/keep.md", "0", klives);
        store.SetMetadata(StewardID, "work/keep.md", true, "kept", klives);
        using var stop = new CancellationTokenSource();
        var lookers = Enumerable.Range(0, 3).Select(i => Task.Factory.StartNew(() =>
        {
            int looks = 0;
            for (; !stop.IsCancellationRequested; looks++)
                if (i == 0) store.Reconcile(StewardID);
                else store.List(StewardID, new StewardFileListRequest { Directory = "work", Recursive = i == 1, Limit = 500 });
            return looks;
        }, TaskCreationOptions.LongRunning)).ToArray();
        await Task.WhenAll(Enumerable.Range(0, 3).Select(worker => Task.Factory.StartNew(() =>
        {
            for (int i = 0; i < 40; i++)
            {
                string folder = $"work/w{worker}-{i}";
                store.WriteTextAsync(StewardID, folder + "/deep/a.txt", new string('a', i), klives).GetAwaiter().GetResult();
                store.WriteTextAsync(StewardID, folder + "/deep/a.txt", new string('b', i + 1), klives).GetAwaiter().GetResult();
                if (worker == 0) store.WriteTextAsync(StewardID, "work/keep.md", new string('k', i), klives).GetAwaiter().GetResult();
                store.Copy(StewardID, folder, folder + "-copy", klives);
                store.Move(StewardID, folder, $"shared/w{worker}-{i}", klives);
                store.Delete(StewardID, folder + "-copy", recursive: true, klives);
            }
        }, TaskCreationOptions.LongRunning)));
        stop.Cancel();
        Assert.All(await Task.WhenAll(lookers), looks => Assert.True(looks > 3, $"only {looks} looks"));

        var outside = store.ListAudit(StewardID, 1000).Where(e => e.Actor.Type == StewardFileActorType.Unknown).Select(e => $"{e.Operation} {e.Path}").ToList();
        Assert.Empty(outside);
        var clean = store.Reconcile(StewardID);
        Assert.Equal(0, clean.Created + clean.Modified + clean.Deleted);
        Assert.Equal("kept", store.Stat(StewardID, "work/keep.md")!.Description);
        Assert.DoesNotContain(Recorded(), path => path.StartsWith("work/w"));
        Assert.Equal(120, Recorded().Count(path => path.EndsWith("/deep/a.txt")));
    }

    /// <summary>A copy keeps the time of its source, so a file that takes the place of another may look older than what a look saw
    /// a moment before. The record of the agent stays, and so does who made it.</summary>
    [Fact]
    public async Task AnOlderFileThatTakesThePlaceOfAnother_WhileALookIsUnderWay_KeepsItsRecord()
    {
        await store.WriteTextAsync(StewardID, "aa/template.md", "the template", klives);
        File.SetLastWriteTimeUtc(Volume("aa", "template.md"), DateTime.UtcNow.AddDays(-3));
        for (int i = 0; i < 1500; i++) Directory.CreateDirectory(Volume("zz", "d" + i));
        store.Reconcile(StewardID);
        int during = 0;
        for (int round = 0; round < 12; round++)
        {
            await store.WriteTextAsync(StewardID, "aa/report.md", new string('r', 5000 + round), klives);
            var look = store.LookBelowAsync(StewardID, "");
            await Task.Delay(round * 2);
            store.Delete(StewardID, "aa/report.md", recursive: false, klives);
            store.Copy(StewardID, "aa/template.md", "aa/report.md", klives);
            if (!look.IsCompleted) during++;
            await look;
            var record = store.Stat(StewardID, "aa/report.md", reconcile: false)!;
            Assert.Equal(12, record.Size);
            Assert.Equal(klives, record.ModifiedBy);
            store.Delete(StewardID, "aa/report.md", recursive: false, klives);
        }
        Assert.True(during > 2, $"only {during} looks were still under way");
        Assert.DoesNotContain(store.ListAudit(StewardID, 200), e => e.Path == "aa/report.md" && e.Actor.Type == StewardFileActorType.Unknown);
    }

    [Fact]
    public async Task ANameInAnotherCase_IsTheSameFile_AlsoOutsideAscii()
    {
        await store.WriteTextAsync(StewardID, "work/Ämter/Übersicht.md", "1", klives);
        var again = await store.WriteTextAsync(StewardID, "work/ämter/übersicht.md", "22", klives);
        Assert.Equal("work/Ämter/Übersicht.md", again.Path);
        Assert.Equal("Übersicht.md", Path.GetFileName(Assert.Single(Directory.GetFiles(Volume("work", "Ämter")))));
        Assert.Equal("work/Ämter/Übersicht.md", Assert.Single(store.List(StewardID, new StewardFileListRequest { Directory = "work/ämter" }).Entries).Path);
        Assert.Equal("work/Ämter/Übersicht.md", Assert.Single(store.List(StewardID, new StewardFileListRequest { Directory = "WORK/ÄMTER", Recursive = true }).Entries).Path);
        Assert.Equal(2, store.Stat(StewardID, "WORK/ämter/ÜBERSICHT.md")!.Size);

        store.SetMetadata(StewardID, "work/ämter/übersicht.md", true, "the overview", klives);
        Assert.Equal("work/Ämter/übersicht 2.md", store.Copy(StewardID, "work/ÄMTER/ÜBERSICHT.md", "work/ämter/übersicht 2.md", klives).Path);
        Assert.Equal("the overview", store.Stat(StewardID, "work/Ämter/übersicht 2.md")!.Description);
        Assert.Equal("work/plan.md", store.Move(StewardID, "work/ämter/ÜBERSICHT 2.md", "work/plan.md", klives).Path);
        Assert.True(store.Delete(StewardID, "work/ÄMTER/übersicht.md", recursive: false, klives));
        Assert.Equal(["work", "work/plan.md", "work/Ämter"], Recorded().Where(path => path.StartsWith("work")).Order(StringComparer.Ordinal));
    }

    /// <summary>Before, writing under another case left two records of one file, and every listing with it failed from then on.</summary>
    [Fact]
    public async Task TwoRecordsOfOneFile_BecomeOneAtTheNextLook()
    {
        await store.WriteTextAsync(StewardID, "work/Übersicht.md", "1", klives);
        store.SetMetadata(StewardID, "work/Übersicht.md", null, "the overview", klives);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Directory.GetFiles(Path.Combine(root, "metadata"), "*.db").Single()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"CREATE TEMP TABLE twice AS SELECT * FROM file_entries WHERE path='work/Übersicht.md';
                UPDATE twice SET file_id='second', path='work/übersicht.md', description=NULL; INSERT INTO file_entries SELECT * FROM twice;";
            command.ExecuteNonQuery();
        }
        Assert.Equal(2, Recorded().Count(path => path.EndsWith("bersicht.md")));
        var listed = Assert.Single(store.List(StewardID, new StewardFileListRequest { Directory = "work" }).Entries);
        Assert.Equal(("work/Übersicht.md", "the overview"), (listed.Path, listed.Description));
        Assert.Single(Recorded(), path => path.EndsWith("bersicht.md"));
        store.Reconcile(StewardID);
    }

    /// <summary>With the folder recorded in two cases, a listing of it finds a file whose record is under the other and takes it
    /// for new. When the two become one, who made it and what was noted of it is not lost.</summary>
    [Fact]
    public async Task OfTwoRecords_TheOneThatSaysWhoMadeTheFile_IsNotLost()
    {
        await store.WriteTextAsync(StewardID, "work/Ämter/b.md", "1", klives);
        store.SetMetadata(StewardID, "work/Ämter/b.md", true, "the offices", klives);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Directory.GetFiles(Path.Combine(root, "metadata"), "*.db").Single()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE file_entries SET path='work/ämter/b.md' WHERE path='work/Ämter/b.md'";
            command.ExecuteNonQuery();
        }
        store.List(StewardID, new StewardFileListRequest { Directory = "work/Ämter" });
        store.Reconcile(StewardID);
        var entry = Assert.Single(store.List(StewardID, new StewardFileListRequest { Directory = "work", Recursive = true }).Entries, e => e.Kind == StewardFileKind.File);
        Assert.Equal(("work/Ämter/b.md", klives, true, "the offices"), (entry.Path, entry.CreatedBy, entry.Important, entry.Description));
    }

    [Fact]
    public async Task AKeptCopy_TakesNothingFromTheRecordOfAFileThatIsGone()
    {
        await store.WriteTextAsync(StewardID, "shared/a.txt", "first", klives);
        await store.WriteTextAsync(StewardID, "shared/a (2).txt", "a draft", klives);
        store.SetMetadata(StewardID, "shared/a (2).txt", true, "the signed contract", klives);
        File.Delete(Volume("shared", "a (2).txt")); // by a command

        var session = store.CreateUploadSession(StewardUploadPurpose.ExistingSteward, StewardID, klives);
        await store.AppendUploadChunkAsync(session.SessionID, "shared/a.txt", 0, 3, "text/plain", new MemoryStream("new"u8.ToArray()), klives);
        store.CommitUploadSession(session.SessionID, StewardID, klives, new StewardFileCommitOptions { ConflictPolicy = StewardFileConflictPolicy.KeepBoth });

        var uploaded = store.Stat(StewardID, "shared/a (2).txt")!;
        Assert.Equal((3L, false, (string?)null, StewardFileOrigin.UserUpload), (uploaded.Size, uploaded.Important, uploaded.Description, uploaded.Origin));
    }

    [Fact]
    public async Task ReadingAnAgentsOwnOutput_WritesNoManifest()
    {
        Directory.CreateDirectory(Volume(".klive", "agent-runtime", "a1"));
        File.WriteAllText(Volume(".klive", "agent-runtime", "a1", "out.txt"), "hello");
        store.Reconcile(StewardID);
        byte[] before = File.ReadAllBytes(Volume(".klive", "manifest.json"));
        await store.WriteTextAsync(StewardID, "work/later.md", "x", klives);
        Assert.Equal("hello", await store.ReadTextAsync(StewardID, ".klive/agent-runtime/a1/out.txt"));
        Assert.NotNull(store.Stat(StewardID, ".klive/agent-runtime/a1/out.txt"));
        Assert.Single(store.List(StewardID, new StewardFileListRequest { Directory = ".klive/agent-runtime/a1" }).Entries);
        Assert.Equal(before, File.ReadAllBytes(Volume(".klive", "manifest.json")));
        Assert.Contains("work/later.md", await store.ReadTextAsync(StewardID, ".klive/manifest.json"));
    }

    [Fact]
    public async Task CopyingAFolder_InWhichFilesComeAndGo_CopiesWhatIsThere()
    {
        for (int i = 0; i < 40; i++) await store.WriteTextAsync(StewardID, $"work/job/d{i}/x.txt", "x", klives);
        Directory.CreateDirectory(Volume("work", "job", "aaa"));
        using var stop = new CancellationTokenSource();
        var job = Task.Factory.StartNew(() =>
        {
            for (int i = 0; !stop.IsCancellationRequested; i++)
            {
                string part = Volume("work", "job", "aaa", $"part{i}.tmp");
                File.WriteAllText(part, "x");
                Thread.Sleep(20);
                while (File.Exists(part)) try { File.Delete(part); } catch (IOException) { Thread.Sleep(1); }
            }
        }, TaskCreationOptions.LongRunning);
        for (int i = 0; i < 4; i++)
        {
            store.Copy(StewardID, "work/job", $"outputs/copy{i}", klives);
            Assert.Equal(40, Recorded().Count(path => path.StartsWith($"outputs/copy{i}/") && path.EndsWith("x.txt")));
        }
        stop.Cancel();
        await job;
    }

    /// <summary>The files of a deleted folder go in the background, and those that are read-only, as in a git repository, too.</summary>
    [Fact]
    public async Task ADeletedFolder_IsGoneAtOnce_AndSoonFromTheDisk()
    {
        await store.WriteTextAsync(StewardID, "work/repo/objects/ab.txt", "x", klives);
        File.SetAttributes(Volume("work", "repo", "objects", "ab.txt"), FileAttributes.ReadOnly);
        Assert.True(store.Delete(StewardID, "work/repo", recursive: true, klives));
        Assert.False(Directory.Exists(Volume("work", "repo")));
        Assert.DoesNotContain(store.List(StewardID, new StewardFileListRequest { Recursive = true }).Entries, e => e.Path.StartsWith("work/"));
        Assert.True(SpinWait.SpinUntil(() => Directory.GetFileSystemEntries(Volume(".klive", "trash")).Length == 0, TimeSpan.FromSeconds(20)));
    }

    /// <summary>A deletion that fails puts its folder back. The files of one before it are being deleted in the background then,
    /// and those of this one must not go with them.</summary>
    [Fact]
    public async Task ADeletionThatFails_KeepsTheFolder_WhileAnotherIsStillBeingDeleted()
    {
        await store.WriteTextAsync(StewardID, "work/precious/a.md", "a", klives);
        await store.WriteTextAsync(StewardID, "work/old/b.md", "b", klives);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Directory.GetFiles(Path.Combine(root, "metadata"), "*.db").Single()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"CREATE TRIGGER refused BEFORE DELETE ON file_entries WHEN old.path = 'work/precious'
                BEGIN SELECT RAISE(ABORT, 'no'); END;";
            command.ExecuteNonQuery();
            for (int i = 0; i < 10; i++)
            {
                await store.WriteTextAsync(StewardID, "work/old/b.md", "b", klives);
                Assert.True(store.Delete(StewardID, "work/old", recursive: true, klives));
                Assert.ThrowsAny<Exception>(() => store.Delete(StewardID, "work/precious", recursive: true, klives));
                Assert.Equal("a", File.ReadAllText(Volume("work", "precious", "a.md")));
            }
        }
        Assert.NotNull(store.Stat(StewardID, "work/precious/a.md"));
    }

    /// <summary>What was being deleted when the service stopped goes at the next start.</summary>
    [Fact]
    public void WhatIsLeftInTheTrash_GoesAtTheNextStart_AndIsNeverListed()
    {
        Directory.CreateDirectory(Volume(".klive", "trash", "left", "deep"));
        File.WriteAllText(Volume(".klive", "trash", "left", "deep", "a.txt"), "x");
        File.SetAttributes(Volume(".klive", "trash", "left", "deep"), FileAttributes.ReadOnly | FileAttributes.Directory);
        Assert.DoesNotContain(store.List(StewardID, new StewardFileListRequest { Directory = ".klive", Recursive = true }).Entries, e => e.Path.Contains("trash"));
        var restarted = new StewardFileStore(new StewardFileStoreOptions
        {
            VolumesRoot = Path.Combine(root, "volumes"), MetadataRoot = Path.Combine(root, "metadata"), MinimumFreeDiskBytes = 0, TimeProvider = clock,
        });
        restarted.EnsureStewardScaffold(StewardID);
        Assert.True(SpinWait.SpinUntil(() => Directory.GetFileSystemEntries(Volume(".klive", "trash")).Length == 0, TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task AFileThatIsReadOnly_IsReplacedAndDeleted_WithNothingLeftBehind()
    {
        await store.WriteTextAsync(StewardID, "work/a.txt", "1", klives);
        File.SetAttributes(Volume("work", "a.txt"), FileAttributes.ReadOnly);
        await store.WriteTextAsync(StewardID, "work/a.txt", "2", klives);
        Assert.Equal(["a.txt"], Directory.GetFiles(Volume("work")).Select(Path.GetFileName));
        File.SetAttributes(Volume("work", "a.txt"), FileAttributes.ReadOnly);
        Assert.True(store.Delete(StewardID, "work/a.txt", recursive: false, klives));
        Assert.Empty(Directory.GetFiles(Volume("work")));
    }

    [Fact]
    public void NewFolders_AreRecordedOnce_WhateverTheirFolderSaysOfTheirTime()
    {
        for (int i = 0; i < 200; i++) Directory.CreateDirectory(Volume("work", "d" + i, "e", "f"));
        Assert.Equal(600, store.Reconcile(StewardID).Created);
        var again = store.Reconcile(StewardID);
        Assert.Equal((0, 0, 0), (again.Created, again.Modified, again.Deleted));
    }

    [Fact]
    public void WhenTheDiskIsTooSlow_AListingAnswersFromTheRecords_AndSaysSo()
    {
        var impatient = new StewardFileStore(new StewardFileStoreOptions
        {
            VolumesRoot = Path.Combine(root, "volumes"), MetadataRoot = Path.Combine(root, "metadata"),
            MinimumFreeDiskBytes = 0, TimeProvider = clock, LookWait = TimeSpan.Zero,
        });
        for (int i = 0; i < 300; i++) Directory.CreateDirectory(Volume("work", $"d{i}"));
        var before = impatient.List(StewardID, new StewardFileListRequest { Recursive = true });
        Assert.False(before.Complete);
        Assert.Null(before.LookedThroughUtc);
        Assert.Contains("lately", StewardFileStore.NotLookedThrough(before.LookedThroughUtc));

        // It goes on by itself; the next listing has what it found, and says how old that is.
        StewardFileListResult? after = null;
        Assert.True(SpinWait.SpinUntil(() => (after = impatient.List(StewardID, new StewardFileListRequest { Recursive = true, Limit = 500 })).LookedThroughUtc != null, TimeSpan.FromSeconds(20)));
        Assert.Equal(300, after!.Entries.Count(e => e.Path.StartsWith("work/d")));
        Assert.Contains("after 10:00 UTC", StewardFileStore.NotLookedThrough(after.LookedThroughUtc));

        // A single folder is never answered from memory.
        File.WriteAllText(Volume("work", "d7", "now.txt"), "x");
        var folder = impatient.List(StewardID, new StewardFileListRequest { Directory = "work/d7" });
        Assert.True(folder.Complete);
        Assert.Equal("work/d7/now.txt", Assert.Single(folder.Entries).Path);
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
        Assert.NotNull(store.Stat(StewardID, ".klive/manifest.json")); // brought up to date for whoever asks for it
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
    public void WhatIsNoLongerThere_IsAbsent()
    {
        string directory = Volume("work", "short-lived");
        string file = Volume("work", "short-lived.txt");
        Directory.CreateDirectory(directory);
        File.WriteAllText(file, "abc");
        StewardFileStore.DiskState? State(string path) { Assert.True(StewardFileStore.TryState(path, out var state)); return state; }
        Assert.Equal(new StewardFileStore.DiskState(StewardFileKind.Directory, 0, Directory.GetLastWriteTimeUtc(directory)), State(directory));
        Assert.Equal(new StewardFileStore.DiskState(StewardFileKind.File, 3, File.GetLastWriteTimeUtc(file)), State(file));

        Directory.Delete(directory);
        File.Delete(file);
        Assert.Null(State(directory));
        Assert.Null(State(file));
        Assert.Null(State(Path.Combine(directory, "child")));
    }

    [Fact]
    public async Task TheManifest_IsWrittenOnceForManyChanges_AndByItself()
    {
        var quick = new StewardFileStore(new StewardFileStoreOptions
        {
            VolumesRoot = Path.Combine(root, "volumes"), MetadataRoot = Path.Combine(root, "metadata"),
            MinimumFreeDiskBytes = 0, TimeProvider = clock, ManifestDelay = TimeSpan.FromMilliseconds(300),
        });
        string manifest = Volume(".klive", "manifest.json");
        byte[] before = File.ReadAllBytes(manifest);
        for (int i = 0; i < 5; i++) await store.WriteTextAsync(StewardID, $"work/slow{i}.md", "x", klives); // 30 s
        Assert.Equal(before, File.ReadAllBytes(manifest));

        await quick.WriteTextAsync(StewardID, "work/quick.md", "x", klives);
        Assert.True(SpinWait.SpinUntil(() => File.ReadAllText(manifest).Contains("work/quick.md"), TimeSpan.FromSeconds(20)));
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
            store.Reconcile(StewardID);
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
