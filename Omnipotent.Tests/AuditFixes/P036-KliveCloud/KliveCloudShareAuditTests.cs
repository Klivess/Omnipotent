using Omnipotent.Services.KliveCloud;
using CloudService = Omnipotent.Services.KliveCloud.KliveCloud;

namespace Omnipotent.Tests.AuditFixes.P036_KliveCloud;

/// <summary>
/// Share-link fixes from the Dec 2026 audit: the visitor table a public link could grow at will,
/// telling a ZIP source that vanished apart from a client that left, and stopping a share upload
/// part-way once it passes a limit.
/// </summary>
public sealed class KliveCloudShareAuditTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "kc-p036-" + Guid.NewGuid().ToString("N"));

    public KliveCloudShareAuditTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch { }
    }

    [Fact]
    public void VisitorTable_StaysBounded_WhileEveryOpenIsStillCounted()
    {
        var stats = new KliveCloudShareStats(null);
        var t = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        int visits = KliveCloudShareStats.MaxTrackedVisitors + 5_000;

        for (int i = 0; i < visits; i++) stats.NoteOpen("abc", "visitor-" + i, t.AddMilliseconds(i));

        Assert.True(stats.TrackedVisitors <= KliveCloudShareStats.MaxTrackedVisitors, $"{stats.TrackedVisitors} visitors remembered");
        Assert.Equal(visits, stats.Get("abc")!.Opens);
    }

    [Fact]
    public void VisitorTable_ForgetsOldVisitors_OnceTheWindowHasPassed()
    {
        var stats = new KliveCloudShareStats(null);
        var t = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        for (int i = 0; i < 100; i++) stats.NoteOpen("abc", "visitor-" + i, t);

        stats.NoteOpen("abc", "late", t + KliveCloudShareStats.OpenWindow + TimeSpan.FromMinutes(2));

        Assert.Equal(1, stats.TrackedVisitors);
        // A remembered visitor is still counted once per window.
        stats.NoteOpen("abc", "late", t + KliveCloudShareStats.OpenWindow + TimeSpan.FromMinutes(3));
        Assert.Equal(101, stats.Get("abc")!.Opens);
    }

    [Fact]
    public async Task ZipSourceDeletedMidStream_IsNotMistakenForTheClientLeaving()
    {
        string present = Path.Combine(dir, "a.txt");
        File.WriteAllText(present, "hello");
        var plan = new List<CloudService.ZipEntrySource>
        {
            new("a.txt", present, DateTime.Now, 5),
            new("gone.txt", Path.Combine(dir, "gone.txt"), DateTime.Now, 5),
        };
        var counted = new KliveCloudTransfer.CountingStream(new MemoryStream());

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => CloudService.WriteZipAsync(counted, plan));

        Assert.True(KliveCloudTransfer.IsClientGone(ex)); // why the routes once took it for a disconnect
        Assert.False(counted.WriteFailed);
    }

    [Fact]
    public async Task CountingStream_RemembersAFailedWrite()
    {
        var counted = new KliveCloudTransfer.CountingStream(new ClosedStream());
        await Assert.ThrowsAsync<IOException>(() => counted.WriteAsync(new byte[10]).AsTask());
        Assert.True(counted.WriteFailed);
        Assert.Equal(0, counted.BytesWritten);
    }

    [Fact]
    public async Task GuardedUpload_StopsOnceTheCheckRefuses_AndWritesNothing()
    {
        var body = new MemoryStream(new byte[10 * 1024 * 1024]);
        var seen = new List<long>();
        var guarded = new KliveCloudTransfer.GuardedReadStream(body, 1024 * 1024, read =>
        {
            seen.Add(read);
            return read > 4 * 1024 * 1024 ? new KliveCloudTransfer.UploadRefusedException("ShareUploadQuotaReached", "full") : null;
        });
        string target = Path.Combine(dir, "upload.bin");

        var refused = await Assert.ThrowsAsync<KliveCloudTransfer.UploadRefusedException>(
            () => CloudService.StreamToFileAtomically(target, guarded, -1));

        Assert.Equal("ShareUploadQuotaReached", refused.Code);
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(dir, "*.uploading"));
        Assert.True(guarded.BytesRead < body.Length);
        Assert.True(seen.Count >= 4);
    }

    [Fact]
    public async Task GuardedUpload_PassesEveryByte_WhileTheCheckAllows()
    {
        var payload = Enumerable.Range(0, 3 * 1024 * 1024 + 17).Select(i => (byte)(i * 31)).ToArray();
        var guarded = new KliveCloudTransfer.GuardedReadStream(new MemoryStream(payload), 1024 * 1024, _ => null);
        string target = Path.Combine(dir, "ok.bin");

        long written = await CloudService.StreamToFileAtomically(target, guarded, payload.Length);

        Assert.Equal(payload.Length, written);
        Assert.Equal(payload, File.ReadAllBytes(target));
    }

    private const long Gib = 1024L * 1024 * 1024;

    private static CloudItem SharedFile(string id, long bytes) => new()
    {
        ItemID = id, Name = id, RelativePath = id, ItemType = CloudItem.CloudItemType.File,
        CreatedByUserID = "shared:abc", FileSizeBytes = bytes,
    };

    [Fact]
    public void ShareAllowance_DoesNotCutOffAGrantedUpload_WhileASiblingIsBothStoredAndClaimed()
    {
        var cloud = new CloudService { CloudItems = new() { SharedFile("old", 10 * Gib) } };
        var routes = new KliveCloudRoutes(cloud);
        KliveCloudRoutes.UploadClaim a = new(), b = new();
        Assert.Null(routes.ClaimShareUpload("abc", a, 15 * Gib, 0, 50 * Gib, 0));
        Assert.Null(routes.ClaimShareUpload("abc", b, 15 * Gib, 0, 50 * Gib, 0));

        cloud.CloudItems = cloud.CloudItems.Append(SharedFile("a", 15 * Gib)).ToList(); // a is stored, its claim not yet released

        Assert.Null(routes.ClaimShareUpload("abc", b, 15 * Gib, 0, 50 * Gib, 0));
        // The free-space floor still applies to a granted upload.
        Assert.Equal("StorageNearlyFull", routes.ClaimShareUpload("abc", b, 15 * Gib, 0, 50 * Gib, long.MaxValue)!.Code);

        routes.ReleaseShareUpload("abc", a);
        routes.ReleaseShareUpload("abc", a); // harmless twice
        KliveCloudRoutes.UploadClaim c = new(), d = new();
        Assert.Equal("ShareUploadQuotaReached", routes.ClaimShareUpload("abc", c, 11 * Gib, 0, 50 * Gib, 0)!.Code);
        Assert.Null(routes.ClaimShareUpload("abc", d, 10 * Gib, 0, 50 * Gib, 0));
    }

    [Fact]
    public void ShareAllowance_StillStopsAnUploadOfUnknownLength()
    {
        var cloud = new CloudService { CloudItems = new() { SharedFile("old", 49 * Gib) } };
        var routes = new KliveCloudRoutes(cloud);
        var claim = new KliveCloudRoutes.UploadClaim();
        Assert.Null(routes.ClaimShareUpload("abc", claim, 0, 0, 50 * Gib, 0));
        Assert.Null(routes.ClaimShareUpload("abc", claim, Gib, 0, 50 * Gib, 0));
        Assert.Equal("ShareUploadQuotaReached", routes.ClaimShareUpload("abc", claim, Gib + 1, 0, 50 * Gib, 0)!.Code);

        // A link already over its allowance refuses before any byte is read.
        cloud.CloudItems = new() { SharedFile("old", 51 * Gib) };
        Assert.Equal("ShareUploadQuotaReached", routes.ClaimShareUpload("abc", new(), 0, 0, 50 * Gib, 0)!.Code);
    }

    private sealed class ClosedStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("The client went away.");
    }
}
