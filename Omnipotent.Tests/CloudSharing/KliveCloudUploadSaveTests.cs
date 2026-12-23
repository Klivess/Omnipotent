using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveCloud;
using CloudService = Omnipotent.Services.KliveCloud.KliveCloud;

namespace Omnipotent.Tests.CloudSharing;

/// <summary>Uploads that finish while the index is being saved share the next save, and none is acknowledged before it.</summary>
public sealed class KliveCloudUploadSaveTests : IDisposable
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);
    private readonly string area = "upload-test-" + Guid.NewGuid().ToString("N");
    private readonly string storage = Path.GetFullPath(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveCloudStorageDirectory));
    private readonly CloudService cloud = new();

    /// <summary>The names in each index save that was started, and a gate each one waits for before it lands (or fails).</summary>
    private readonly List<string[]> saves = new();
    private readonly List<TaskCompletionSource> gates = new();

    public KliveCloudUploadSaveTests()
    {
        Directory.CreateDirectory(Path.Combine(storage, area));
        cloud.SetItemsForTests(new List<CloudItem>
        {
            new() { ItemID = area, Name = area, RelativePath = area, ParentFolderID = "", ItemType = CloudItem.CloudItemType.Folder },
        });
        cloud.PersistForTests = (_, json) =>
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (saves)
            {
                saves.Add(JsonConvert.DeserializeObject<List<CloudItem>>(json)!.Select(i => i.Name).ToArray());
                gates.Add(gate);
            }
            return gate.Task;
        };
    }

    public void Dispose()
    {
        lock (saves) foreach (var gate in gates) gate.TrySetResult();
        try { Directory.Delete(Path.Combine(storage, area), true); } catch { }
    }

    private int Saves { get { lock (saves) return saves.Count; } }

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Soon;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting.");
            await Task.Delay(5);
        }
    }

    /// <summary>A body that ends only when told to, so that the upload has its name before the index is busy.</summary>
    private sealed class HeldBody : MemoryStream
    {
        public readonly TaskCompletionSource End = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool sent;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!sent)
            {
                sent = true;
                new byte[] { 1, 2, 3 }.CopyTo(buffer);
                return 3;
            }
            Started.TrySetResult();
            await End.Task;
            return 0;
        }
    }

    private async Task<(HeldBody Body, Task<CloudItem> Upload)> Begin(string name, string? folder = null)
    {
        var body = new HeldBody();
        var upload = cloud.UploadFileFromStream(name, body, 3, folder ?? area, "tester");
        await body.Started.Task.WaitAsync(Soon);
        return (body, upload);
    }

    /// <summary>Uploads "a", whose save is left running, with "b" and "c" waiting for the next one.</summary>
    private async Task<(Task<CloudItem> A, Task<CloudItem> B, Task<CloudItem> C)> TwoBehindASave(string? folderOfB = null)
    {
        var a = await Begin("a.bin");
        var b = await Begin("b.bin", folderOfB);
        var c = await Begin("c.bin");
        a.Body.End.SetResult();
        await Until(() => Saves == 1);
        b.Body.End.SetResult();
        c.Body.End.SetResult();
        await Until(() => cloud.PendingUploadCount == 2);
        return (a.Upload, b.Upload, c.Upload);
    }

    [Fact]
    public async Task UploadsWaitingForASave_ShareTheNextOne_AndAreAnsweredOnlyAfterIt()
    {
        var (a, b, c) = await TwoBehindASave();
        Assert.False(a.IsCompleted);
        gates[0].SetResult();
        await a.WaitAsync(Soon);

        await Until(() => Saves == 2);
        await Task.Delay(50);
        Assert.False(b.IsCompleted);
        Assert.False(c.IsCompleted);
        Assert.Equal(new[] { area, "a.bin" }, saves[0]);
        Assert.Equal(new[] { "a.bin", "b.bin", "c.bin" }, saves[1].Skip(1).Order());

        gates[1].SetResult();
        var files = await Task.WhenAll(a, b, c).WaitAsync(Soon);
        Assert.Equal(new[] { "a.bin", "b.bin", "c.bin" }, files.Select(f => f.Name));
        Assert.Equal(3, files.Select(f => f.ItemID).Distinct().Count());
        foreach (var file in files) Assert.Same(file, cloud.GetItemByID(file.ItemID));
        Assert.Equal(2, Saves);
    }

    [Fact]
    public async Task AFailedSave_FailsEveryUploadInIt_AndTheNextSaveWritesThem()
    {
        var (a, b, c) = await TwoBehindASave();
        gates[0].SetResult();
        await a.WaitAsync(Soon);
        await Until(() => Saves == 2);
        gates[1].SetException(new IOException("disk"));
        await Assert.ThrowsAsync<IOException>(() => b.WaitAsync(Soon));
        await Assert.ThrowsAsync<IOException>(() => c.WaitAsync(Soon));

        // As after any failed save: still listed, bytes still there, written by the next save.
        Assert.Equal(4, cloud.CloudItems.Count);
        Assert.True(File.Exists(Path.Combine(storage, area, "b.bin")));
        var folder = cloud.CreateFolder("New", area, "tester");
        await Until(() => Saves == 3);
        gates[2].SetResult();
        await folder.WaitAsync(Soon);
        Assert.Equal(new[] { "New", "a.bin", "b.bin", "c.bin" }, saves[2].Skip(1).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AnUploadWhoseFolderWentAway_FailsAlone()
    {
        Directory.CreateDirectory(Path.Combine(storage, area, "Gone"));
        cloud.SetItemsForTests(cloud.CloudItems.Append(new CloudItem
        {
            ItemID = area + "-gone", Name = "Gone", RelativePath = Path.Combine(area, "Gone"), ParentFolderID = area, ItemType = CloudItem.CloudItemType.Folder,
        }).ToList());
        var (a, b, c) = await TwoBehindASave(folderOfB: area + "-gone");
        cloud.SetItemsForTests(cloud.CloudItems.Where(i => i.Name != "Gone").ToList());
        gates[0].SetResult();
        await Until(() => Saves == 2);
        gates[1].SetResult();

        await Assert.ThrowsAsync<IOException>(() => b.WaitAsync(Soon));
        await Task.WhenAll(a, c).WaitAsync(Soon);
        Assert.Equal(new[] { "a.bin", "c.bin" }, saves[1].Skip(1).Order());
        Assert.False(File.Exists(Path.Combine(storage, area, "Gone", "b.bin")));
    }

    [Fact]
    public async Task ADeleteWaitingWithUploads_KeepsItsOwnSave_AndTheUploads()
    {
        var (a, b, c) = await TwoBehindASave();
        await Task.Delay(50); // both are now in line for the lock, ahead of the delete
        string idOfA = cloud.CloudItems.Single(i => i.Name == "a.bin").ItemID;
        var delete = cloud.DeleteItem(idOfA, "tester");
        gates[0].SetResult();
        await Until(() => Saves == 2);
        Assert.False(delete.IsCompleted);
        gates[1].SetResult();
        await Until(() => Saves == 3);
        Assert.False(delete.IsCompleted);
        gates[2].SetResult();

        Assert.True(await delete.WaitAsync(Soon));
        await Task.WhenAll(a, b, c).WaitAsync(Soon);
        Assert.Equal(new[] { "b.bin", "c.bin" }, saves[2].Skip(1).Order());
        Assert.Equal(saves[2], cloud.CloudItems.Select(i => i.Name));
    }
}
