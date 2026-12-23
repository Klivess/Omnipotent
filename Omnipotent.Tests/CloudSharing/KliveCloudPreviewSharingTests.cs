using FFMpegCore.Exceptions;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveCloud;
using CloudService = Omnipotent.Services.KliveCloud.KliveCloud;
using Source = Omnipotent.Services.KliveCloud.KliveCloud.PreviewSource;

namespace Omnipotent.Tests.CloudSharing;

/// <summary>One thumbnail is made once for everyone waiting, and a file ffmpeg can't read isn't tried at every view.</summary>
public sealed class KliveCloudPreviewSharingTests : IDisposable
{
    private readonly string area = "preview-test-" + Guid.NewGuid().ToString("N");
    private readonly string storage = Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudStorageDirectory));
    private readonly string thumbnails = Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudThumbnailsDirectory));
    private readonly CloudService cloud = new();
    private readonly CloudItem photo;
    private readonly string photoPath;
    private int runs;

    public KliveCloudPreviewSharingTests()
    {
        Directory.CreateDirectory(Path.Combine(storage, area));
        Directory.CreateDirectory(thumbnails);
        photo = new CloudItem
        {
            ItemID = area, Name = "photo.jpg", RelativePath = Path.Combine(area, "photo.jpg"), ParentFolderID = "",
            ItemType = CloudItem.CloudItemType.File, FileSizeBytes = 3,
        };
        photoPath = Path.Combine(storage, photo.RelativePath);
        File.WriteAllBytes(photoPath, new byte[] { 1, 2, 3 });
        cloud.SetItemsForTests(new List<CloudItem> { photo });
    }

    public void Dispose()
    {
        try { Directory.Delete(Path.Combine(storage, area), true); } catch { }
        foreach (string file in Directory.GetFiles(thumbnails, area + "*")) { try { File.Delete(file); } catch { } }
    }

    private static FFMpegException Ffmpeg(string said) => new(FFMpegExceptionType.Process, "ffmpeg exited with non-zero exit-code (1)", null!, said);

    private const string Broken = "Error opening input: Invalid data found when processing input";

    private void Fails(string said) => cloud.ThumbnailForTests = (_, _, _, _) => { Interlocked.Increment(ref runs); throw Ffmpeg(said); };

    private void Works(byte value = 7) => cloud.ThumbnailForTests = (_, output, _, _) =>
    {
        Interlocked.Increment(ref runs);
        File.WriteAllBytes(output, new[] { value });
        return Task.CompletedTask;
    };

    [Fact]
    public async Task EightViewsAtOnce_MakeOneThumbnail_AndACallerWhoLeavesChangesNothing()
    {
        var release = new TaskCompletionSource();
        cloud.ThumbnailForTests = async (_, output, _, _) =>
        {
            Interlocked.Increment(ref runs);
            await release.Task;
            File.WriteAllBytes(output, new byte[] { 7 });
        };
        var views = Enumerable.Range(0, 8).Select(_ => cloud.GetPreviewAsync(photo, 320, 320)).ToArray();
        using var gone = new CancellationTokenSource();
        var leaver = views[0].WaitAsync(gone.Token); // the one that started it
        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaver);

        release.SetResult();
        foreach (var view in await Task.WhenAll(views).WaitAsync(TimeSpan.FromSeconds(30))) Assert.Equal(new byte[] { 7 }, view.Data);
        Assert.Equal(1, runs);
        Assert.Equal(Source.Memory, (await cloud.GetPreviewAsync(photo, 320, 320)).Source);
    }

    [Fact]
    public async Task DifferentSizes_AreMadeSeparately()
    {
        Works();
        await Task.WhenAll(cloud.GetPreviewAsync(photo, 320, 320), cloud.GetPreviewAsync(photo, 640, 640));
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task AnUnreadableFile_IsTriedOncePerSize_AndAgainWhenTheTimeIsUp()
    {
        Fails(Broken);
        for (int i = 0; i < 3; i++) Assert.Equal(Source.None, (await cloud.GetPreviewAsync(photo, 320, 320)).Source);
        Assert.Equal(1, runs);
        await cloud.GetPreviewAsync(photo, 640, 640);
        Assert.Equal(2, runs);

        cloud.UnreadablePreviewLife = TimeSpan.Zero;
        await cloud.GetPreviewAsync(photo, 160, 160);
        await cloud.GetPreviewAsync(photo, 160, 160);
        Assert.Equal(4, runs);
    }

    [Fact]
    public async Task AReplacedFile_GetsItsPreviewAtOnce()
    {
        Fails(Broken);
        Assert.Null((await cloud.GetPreviewAsync(photo, 320, 320)).Data);

        File.WriteAllBytes(photoPath, new byte[] { 4, 5, 6 }); // same length, new time
        File.SetLastWriteTimeUtc(photoPath, DateTime.UtcNow.AddSeconds(-30));
        Works();
        Assert.Equal(new byte[] { 7 }, (await cloud.GetPreviewAsync(photo, 320, 320)).Data);
    }

    [Fact]
    public async Task AFileReplacedWhileItsOldBytesFail_IsNotRememberedAsUnreadable()
    {
        cloud.ThumbnailForTests = (_, _, _, _) =>
        {
            File.WriteAllBytes(photoPath, new byte[] { 4, 5, 6, 7 });
            throw Ffmpeg(Broken);
        };
        Assert.Null((await cloud.GetPreviewAsync(photo, 320, 320)).Data);
        Works();
        Assert.NotNull((await cloud.GetPreviewAsync(photo, 320, 320)).Data);
    }

    [Theory]
    [InlineData("Error writing trailer: No space left on device")]
    [InlineData("photo.jpg: Permission denied")]
    [InlineData(Broken + "\nCannot allocate memory")]
    [InlineData("Exiting normally, received signal 15.")]
    [InlineData("")]
    public async Task APassingFailure_IsTriedAgainAtTheNextView(string said)
    {
        Fails(said);
        Assert.Equal(Source.None, (await cloud.GetPreviewAsync(photo, 320, 320)).Source);
        Works();
        Assert.Equal(Source.Made, (await cloud.GetPreviewAsync(photo, 320, 320)).Source);
    }

    [Fact]
    public void OnlyTheFileItself_CountsAsUnreadable()
    {
        Assert.True(CloudService.SaysUnreadable(Ffmpeg(Broken)));
        Assert.True(CloudService.SaysUnreadable(new FFProbeProcessException("ffprobe exited with non-zero exit-code", new[] { "moov atom not found" }, null!)));
        Assert.False(CloudService.SaysUnreadable(new FFMpegException(FFMpegExceptionType.Operation, "ffmpeg was not found on your system")));
        Assert.False(CloudService.SaysUnreadable(new OperationCanceledException()));
        Assert.False(CloudService.SaysUnreadable(new IOException("Invalid data found when processing input")));
    }

    [Fact]
    public async Task AnUnreadableFileThatIsDeleted_IsMissing()
    {
        Fails(Broken);
        await cloud.GetPreviewAsync(photo, 320, 320);
        File.Delete(photoPath);
        Assert.Equal(Source.Missing, (await cloud.GetPreviewAsync(photo, 320, 320)).Source);
    }
}
