using Omnipotent.Data_Handling;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveCloud;
using static Omnipotent.Tests.Profiles.AccessEvaluatorTests;
using CloudService = Omnipotent.Services.KliveCloud.KliveCloud;
using KMProfile = Omnipotent.Profiles.KMProfileManager.KMProfile;

namespace Omnipotent.Tests.AuditFixes.P009KliveCloud;

/// <summary>
/// KliveCloud audit fixes: share-link writes re-check the creator, uploads reserve nothing ahead
/// of their bytes, ffmpeg reads only real media, deletes go whole or not at all without holding
/// the lock, thumbnails come in a few sizes, and moves never change the items readers hold.
/// </summary>
public sealed class KliveCloudAuditFixTests : IDisposable
{
    private readonly string profilesDir = Path.Combine(Path.GetTempPath(), "kc-audit-" + Guid.NewGuid().ToString("N"));
    private readonly string area = "audit-test-" + Guid.NewGuid().ToString("N");
    private readonly string storage = Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudStorageDirectory));
    private readonly CloudService cloud = new();
    private readonly KMProfileManager manager = new();
    private readonly KMProfile editor, sharerOnly;
    private readonly List<string> saves = new();

    public KliveCloudAuditFixTests()
    {
        editor = Profile(ProfileRank.Manager, "klivecloud.files.upload", "klivecloud.files.organize", "klivecloud.files.delete", "klivecloud.sharing.manage");
        sharerOnly = Profile(ProfileRank.Manager, "klivecloud.sharing.manage");
        manager.InitializeForTests(new[] { editor, sharerOnly }, profilesDir);
        cloud.UseProfileManager(manager);
        cloud.PersistForTests = (path, json) => { lock (saves) saves.Add(path); return Task.CompletedTask; };

        Directory.CreateDirectory(Path.Combine(storage, area));
        cloud.SetItemsForTests(new List<CloudItem>
        {
            new() { ItemID = area, Name = area, RelativePath = area, ParentFolderID = "", ItemType = CloudItem.CloudItemType.Folder,
                Access = new CloudAccess { Entries =
                {
                    new CloudAccessEntry { ProfileId = editor.UserID, Level = CloudAccessLevel.Editor },
                    new CloudAccessEntry { ProfileId = sharerOnly.UserID, Level = CloudAccessLevel.Editor },
                } } },
        });
    }

    public void Dispose()
    {
        try { Directory.Delete(Path.Combine(storage, area), true); } catch { }
        try { Directory.Delete(profilesDir, true); } catch { }
    }

    private CloudItem OnDisk(string id, string name, string? parentId, CloudItem.CloudItemType type, CloudAccess? access = null)
    {
        parentId ??= area;
        string relative = Path.Combine(cloud.GetItemByID(parentId).RelativePath, name);
        string full = Path.Combine(storage, relative);
        if (type == CloudItem.CloudItemType.Folder) Directory.CreateDirectory(full);
        else { Directory.CreateDirectory(Path.GetDirectoryName(full)!); File.WriteAllBytes(full, new byte[] { 1, 2, 3 }); }
        var item = new CloudItem
        {
            ItemID = id, Name = name, RelativePath = relative, ParentFolderID = parentId, ItemType = type,
            FileSizeBytes = 3, Access = access ?? new CloudAccess(),
        };
        cloud.SetItemsForTests(cloud.CloudItems.Append(item).ToList());
        return item;
    }

    private CloudService.ShareLink Link(CloudService.SharePermissionMode mode)
    {
        var link = new CloudService.ShareLink { ShareCode = Guid.NewGuid().ToString("N"), ItemID = area, CreatedByUserID = editor.UserID, PermissionMode = mode };
        cloud.ShareLinks = new List<CloudService.ShareLink> { link };
        return link;
    }

    private void Demote()
    {
        var root = cloud.GetItemByID(area);
        root.Access = new CloudAccess { Entries = { new CloudAccessEntry { ProfileId = editor.UserID, Level = CloudAccessLevel.Viewer } } };
    }

    // ───────────────────────────── share-link writes ─────────────────────────────

    [Fact]
    public void LinkWrites_FollowTheCreatorsRightsToday_NotWhenTheLinkWasMade()
    {
        var folder = OnDisk("f", "F", null, CloudItem.CloudItemType.Folder);
        var link = Link(CloudService.SharePermissionMode.WriteDelete);
        Assert.True(cloud.LinkCanWrite(link, folder, KliveCloudPerms.FilesDelete));
        Assert.True(cloud.LinkCanWrite(link, folder, KliveCloudPerms.FilesUpload));

        Demote();
        Assert.True(cloud.LinkCanServe(link, folder));   // still sees it...
        Assert.False(cloud.LinkCanWrite(link, folder, KliveCloudPerms.FilesDelete)); // ...but may no longer change it
        Assert.False(cloud.LinkCanWrite(link, folder, KliveCloudPerms.FilesUpload));
    }

    [Fact]
    public void LinkWrites_NeedTheLinksMode_AndTheCreatorsPermission()
    {
        var folder = OnDisk("f", "F", null, CloudItem.CloudItemType.Folder);
        var readOnly = Link(CloudService.SharePermissionMode.ReadOnly);
        Assert.False(cloud.LinkCanWrite(readOnly, folder, KliveCloudPerms.FilesUpload));
        var write = Link(CloudService.SharePermissionMode.Write);
        Assert.True(cloud.LinkCanWrite(write, folder, KliveCloudPerms.FilesUpload));
        Assert.False(cloud.LinkCanWrite(write, folder, KliveCloudPerms.FilesDelete));

        var link = new CloudService.ShareLink { ShareCode = "x", ItemID = area, CreatedByUserID = sharerOnly.UserID, PermissionMode = CloudService.SharePermissionMode.Write };
        Assert.True(cloud.LinkCanServe(link, folder));
        Assert.False(cloud.LinkCanWrite(link, folder, KliveCloudPerms.FilesUpload)); // no files.upload
    }

    [Fact]
    public void SuspendedCreator_LinksNeitherServeNorWrite()
    {
        var folder = OnDisk("f", "F", null, CloudItem.CloudItemType.Folder);
        var link = Link(CloudService.SharePermissionMode.WriteDelete);
        cloud.GetProfile(editor.UserID)!.SuspendedUntilUtc = DateTime.UtcNow.AddHours(1); // the manager holds its own copy
        Assert.False(cloud.LinkCanServe(link, folder));
        Assert.False(cloud.LinkCanWrite(link, folder, KliveCloudPerms.FilesDelete));
        Assert.Equal(CloudService.ShareLinkProblem.OwnerLostAccess, cloud.DiagnoseShareLink(link, DateTime.Now));
    }

    [Fact]
    public async Task DeleteThroughALink_WhoseCreatorWasDemoted_IsRefused_AndNothingChanges()
    {
        OnDisk("f", "F", null, CloudItem.CloudItemType.Folder);
        OnDisk("doc", "doc.txt", "f", CloudItem.CloudItemType.File);
        var link = Link(CloudService.SharePermissionMode.WriteDelete);
        Demote();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => cloud.DeleteItem("f", $"shared:{link.ShareCode}"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => cloud.MoveItem("doc", area, $"shared:{link.ShareCode}"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => cloud.CreateFolder("New", "f", $"shared:{link.ShareCode}"));
        Assert.NotNull(cloud.GetItemByID("f"));
        Assert.True(File.Exists(Path.Combine(storage, area, "F", "doc.txt")));
        Assert.Empty(saves);
    }

    [Fact]
    public async Task DeleteThroughALink_WhoseCreatorCanStillEdit_Works()
    {
        OnDisk("f", "F", null, CloudItem.CloudItemType.Folder);
        var link = Link(CloudService.SharePermissionMode.WriteDelete);
        Assert.True(await cloud.DeleteItem("f", $"shared:{link.ShareCode}"));
        Assert.Null(cloud.GetItemByID("f"));
        Assert.False(Directory.Exists(Path.Combine(storage, area, "F")));
    }

    // ───────────────────────────── uploads ─────────────────────────────

    [Fact]
    public async Task Upload_ThatWouldFillTheDrive_IsRefusedBeforeAnythingIsWritten()
    {
        string dir = Path.Combine(Path.GetTempPath(), "kc-space-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var original = CloudService.FreeBytesAt;
        CloudService.FreeBytesAt = folder => folder.StartsWith(dir, StringComparison.OrdinalIgnoreCase)
            ? CloudService.MinFreeBytesAfterUpload + 1000 : original(folder);
        try
        {
            using var body = new MemoryStream(new byte[10]);
            await Assert.ThrowsAsync<CloudService.InsufficientStorageException>(() =>
                CloudService.StreamToFileAtomically(Path.Combine(dir, "big.bin"), body, declaredLength: 60L * 1024 * 1024 * 1024));
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally
        {
            CloudService.FreeBytesAt = original;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task ChunkedUpload_OnADriveAlreadyBelowTheFloor_IsRefusedHoweverSmall()
    {
        string dir = Path.Combine(Path.GetTempPath(), "kc-chunked-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var original = CloudService.FreeBytesAt;
        CloudService.FreeBytesAt = folder => folder.StartsWith(dir, StringComparison.OrdinalIgnoreCase)
            ? CloudService.MinFreeBytesAfterUpload - 1 : original(folder);
        try
        {
            using var body = new MemoryStream(new byte[10]);
            await Assert.ThrowsAsync<CloudService.InsufficientStorageException>(() =>
                CloudService.StreamToFileAtomically(Path.Combine(dir, "small.bin"), body, declaredLength: -1));
            Assert.Equal(0, body.Position);
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally
        {
            CloudService.FreeBytesAt = original;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task ChunkedUpload_ThatFillsTheDriveWhileRunning_IsStoppedAndLeavesNothing()
    {
        string dir = Path.Combine(Path.GetTempPath(), "kc-running-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var original = CloudService.FreeBytesAt;
        int looks = 0;
        CloudService.FreeBytesAt = folder => folder.StartsWith(dir, StringComparison.OrdinalIgnoreCase)
            ? CloudService.MinFreeBytesAfterUpload + (looks++ == 0 ? 1 : -1) : original(folder);
        try
        {
            using var body = new MemoryStream(new byte[CloudService.FreeSpaceCheckEveryBytes * 2]);
            await Assert.ThrowsAsync<CloudService.InsufficientStorageException>(() =>
                CloudService.StreamToFileAtomically(Path.Combine(dir, "long.bin"), body, declaredLength: -1));
            Assert.Equal(CloudService.FreeSpaceCheckEveryBytes, body.Position);
            Assert.Empty(Directory.GetFiles(dir));
        }
        finally
        {
            CloudService.FreeBytesAt = original;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Upload_DeclaringMoreThanItSends_ReservesNothingAhead()
    {
        string dir = Path.Combine(Path.GetTempPath(), "kc-prealloc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var gate = new TaskCompletionSource();
            var body = new SlowStream(new byte[100], gate.Task);
            var upload = CloudService.StreamToFileAtomically(Path.Combine(dir, "x.bin"), body, declaredLength: 512L * 1024 * 1024);
            await body.FirstChunkSent;
            await Task.Delay(100);
            string temp = Directory.GetFiles(dir).Single();
            Assert.True(new FileInfo(temp).Length < 1024 * 1024); // not the declared 512 MB
            gate.SetResult();
            await Assert.ThrowsAsync<EndOfStreamException>(() => upload);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>Sends its bytes, then waits for <paramref name="release"/> before ending.</summary>
    private sealed class SlowStream(byte[] data, Task release) : Stream
    {
        private bool sent;
        private readonly TaskCompletionSource firstChunk = new();
        public Task FirstChunkSent => firstChunk.Task;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!sent)
            {
                sent = true;
                data.CopyTo(buffer);
                firstChunk.TrySetResult();
                return data.Length;
            }
            await release;
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ───────────────────────────── deletes ─────────────────────────────

    [Fact]
    public async Task DeletingAFolder_WithAFileHeldOpen_DeletesNothing_AndKeepsItListed()
    {
        OnDisk("f", "F", null, CloudItem.CloudItemType.Folder);
        OnDisk("a", "a.txt", "f", CloudItem.CloudItemType.File);
        OnDisk("b", "b.txt", "f", CloudItem.CloudItemType.File);
        string held = Path.Combine(storage, area, "F", "b.txt");

        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAsync<IOException>(() => cloud.DeleteItem("f", "test"));
        }
        Assert.True(File.Exists(Path.Combine(storage, area, "F", "a.txt")));   // not half deleted
        Assert.True(File.Exists(held));
        Assert.NotNull(cloud.GetItemByID("a"));
        Assert.Empty(saves);

        Assert.True(await cloud.DeleteItem("f", "test"));
        Assert.False(Directory.Exists(Path.Combine(storage, area, "F")));
        Assert.Null(cloud.GetItemByID("a"));
    }

    [Fact]
    public async Task DeletingAFile_ThatIsBeingRead_WithShareDelete_Succeeds_AtOnce()
    {
        OnDisk("a", "a.txt", null, CloudItem.CloudItemType.File);
        string path = Path.Combine(storage, area, "a.txt");
        using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var started = DateTime.UtcNow;
        Assert.True(await cloud.DeleteItem("a", "test"));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        Assert.False(File.Exists(path));
        Assert.Equal(3, reader.Read(new byte[10], 0, 10)); // the reader carries on
    }

    [Fact]
    public void TheTrashName_CantBeUsedForAnItem()
    {
        Assert.Throws<ArgumentException>(() => CloudService.ValidateItemName(CloudService.TrashFolderName));
    }

    // ───────────────────────────── ffmpeg inputs ─────────────────────────────

    [Fact]
    public void MediaInputs_OnlyAllowRealMediaFormats_AndLocalFiles()
    {
        string args = CloudService.MediaInputArguments(@"C:\cloud\a.mp4", image: false);
        Assert.Contains("-protocol_whitelist file", args);
        Assert.Contains("-format_whitelist", args);
        foreach (string playlist in new[] { "concat", "hls", "dash", "ffmetadata", "tee" })
            Assert.DoesNotContain(playlist, CloudService.MediaInputFormats.Split(','));
        Assert.Contains("apng", CloudService.MediaInputFormats.Split(',')); // how ffmpeg reads an animated .png
        Assert.DoesNotContain("pattern_type", args);
    }

    [Fact]
    public void ImageInputs_WithAPercentInThePath_AreReadAsThatOneFile()
    {
        string args = CloudService.MediaInputArguments(@"C:\cloud\x%d.jpg", image: true);
        Assert.StartsWith("-f image2 -pattern_type none", args);
        Assert.DoesNotContain("pattern_type", CloudService.MediaInputArguments(@"C:\cloud\x%d.mp4", image: false));
    }

    // ───────────────────────────── video embeds ─────────────────────────────

    private static readonly string Embeds = Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudVideoEmbedsDirectory));

    private CloudItem Video(string name) => OnDisk("v" + Guid.NewGuid().ToString("N"), name, null, CloudItem.CloudItemType.File);

    private static void ForgetEmbeds(params CloudItem[] videos)
    {
        foreach (var video in videos)
            foreach (string file in Directory.GetFiles(Embeds, video.ItemID + "*")) File.Delete(file);
    }

    [Fact]
    public async Task AnMp4_IsMadeReadyAtOnce_WhileTranscodesRunAndTheQueueIsFull()
    {
        var release = new TaskCompletionSource();
        int transcodes = 0;
        cloud.TranscodeForTests = async (_, output, _) =>
        {
            Interlocked.Increment(ref transcodes);
            await release.Task;
            File.WriteAllText(output, "transcoded");
        };
        cloud.RemuxForTests = (_, output, _) => { File.WriteAllText(output, "remuxed"); return Task.CompletedTask; };

        var mkvs = Enumerable.Range(0, CloudService.VideoEmbedQueueLimit + 1).Select(i => Video($"{i}.mkv")).ToArray();
        var extra = Video("extra.mkv");
        var mp4 = Video("clip.mp4");
        try
        {
            var running = mkvs.Select(cloud.GetDiscordCompatibleVideoPath).ToArray(); // one runs, six wait
            Assert.Null(await cloud.GetDiscordCompatibleVideoPath(extra).WaitAsync(TimeSpan.FromSeconds(10)));

            string? path = await cloud.GetDiscordCompatibleVideoPath(mp4).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("remuxed", File.ReadAllText(path!));
            Assert.Equal(1, transcodes);

            release.SetResult();
            foreach (string? made in await Task.WhenAll(running)) Assert.Equal("transcoded", File.ReadAllText(made!));
        }
        finally
        {
            release.TrySetResult();
            ForgetEmbeds(mkvs.Append(extra).Append(mp4).ToArray());
        }
    }

    [Fact]
    public async Task AnMp4_ThatCantBeRemuxed_IsTranscoded_AndAFailedTranscodeLeavesNothing()
    {
        cloud.RemuxForTests = (_, output, _) => { File.WriteAllText(output, "half"); throw new InvalidOperationException("remux failed"); };
        cloud.TranscodeForTests = (_, output, _) => { File.WriteAllText(output, "half"); throw new InvalidOperationException("transcode failed"); };
        var mp4 = Video("clip.mp4");
        try
        {
            Assert.Null(await cloud.GetDiscordCompatibleVideoPath(mp4));
            Assert.Empty(Directory.GetFiles(Embeds, mp4.ItemID + "*"));

            cloud.TranscodeForTests = (_, output, _) => { File.WriteAllText(output, "transcoded"); return Task.CompletedTask; };
            Assert.Equal("transcoded", File.ReadAllText((await cloud.GetDiscordCompatibleVideoPath(mp4))!));
        }
        finally { ForgetEmbeds(mp4); }
    }

    [Fact]
    public async Task AnEmbedFromBeforeConversionsWereWrittenAside_IsNotServed_AndIsClearedAtStart()
    {
        cloud.RemuxForTests = (_, output, _) => { File.WriteAllText(output, "remuxed"); return Task.CompletedTask; };
        var mp4 = Video("clip.mp4");
        Directory.CreateDirectory(Embeds);
        string old = Path.Combine(Embeds, mp4.ItemID + "_discord.mp4");
        File.WriteAllText(old, "partial, and newer than its source");
        try
        {
            string? path = await cloud.GetDiscordCompatibleVideoPath(mp4);
            Assert.Equal("remuxed", File.ReadAllText(path!));

            cloud.DeleteMedia(Embeds, CloudService.LegacyVideoEmbeds);
            Assert.False(File.Exists(old));
            Assert.True(File.Exists(path));
        }
        finally { ForgetEmbeds(mp4); }
    }

    // ───────────────────────────── thumbnail sizes ─────────────────────────────

    [Theory]
    [InlineData(16, 64)]
    [InlineData(64, 64)]
    [InlineData(65, 160)]
    [InlineData(300, 320)]
    [InlineData(321, 640)]
    [InlineData(1919, 1920)]
    [InlineData(5000, 1920)]
    public void ThumbnailSizes_SnapToAFewBoxes(int requested, int made)
    {
        Assert.Equal(made, CloudService.SnapPreviewSize(requested));
    }

    // ───────────────────────────── moves ─────────────────────────────

    [Fact]
    public async Task Move_ChangesCopies_SoItemsReadersHoldNeverChangeUnderThem()
    {
        OnDisk("dest", "Dest", null, CloudItem.CloudItemType.Folder);
        var folder = OnDisk("f", "F", null, CloudItem.CloudItemType.Folder);
        var inside = OnDisk("a", "a.txt", "f", CloudItem.CloudItemType.File);
        string oldFolderPath = folder.RelativePath, oldInsidePath = inside.RelativePath;

        Assert.True(await cloud.MoveItem("f", "dest", "test"));

        Assert.Equal(oldFolderPath, folder.RelativePath);
        Assert.Equal(area, folder.ParentFolderID);
        Assert.Equal(oldInsidePath, inside.RelativePath);
        Assert.Equal("dest", cloud.GetItemByID("f").ParentFolderID);
        Assert.Equal(Path.Combine(area, "Dest", "F", "a.txt"), cloud.GetItemByID("a").RelativePath);
        Assert.True(File.Exists(Path.Combine(storage, area, "Dest", "F", "a.txt")));
    }

    [Fact]
    public async Task Move_WithAnInsidePathThatDoesntMatchItsFolder_RebuildsItFromNames()
    {
        OnDisk("dest", "Dest", null, CloudItem.CloudItemType.Folder);
        OnDisk("f", "Folder", null, CloudItem.CloudItemType.Folder);
        OnDisk("a", "a.txt", "f", CloudItem.CloudItemType.File);
        // Older metadata: a path shorter than its folder's, which used to throw after the disk move.
        var odd = cloud.CloudItems.Select(i => i.ItemID == "a" ? new CloudItem
        {
            ItemID = i.ItemID, Name = i.Name, RelativePath = "a.txt", ParentFolderID = i.ParentFolderID, ItemType = i.ItemType, Access = i.Access,
        } : i).ToList();
        cloud.SetItemsForTests(odd);

        Assert.True(await cloud.MoveItem("f", "dest", "test"));
        Assert.Equal(Path.Combine(area, "Dest", "Folder", "a.txt"), cloud.GetItemByID("a").RelativePath);
    }
}
