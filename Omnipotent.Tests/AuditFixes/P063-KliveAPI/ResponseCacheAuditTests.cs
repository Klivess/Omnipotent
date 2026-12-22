using System.Reflection;
using Omnipotent.Profiles;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Tests.AuditFixes.P063_KliveAPI;

/// <summary>
/// Response cache audit fixes: incidental reads (access, settings) never make a fill
/// cacheable on their own; the byte total stays exact under racing fills; a full cache
/// evicts to a low-water mark; and unread file keys do not pile up in the registry.
/// </summary>
public sealed class ResponseCacheAuditTests
{
    private static string K() => "test:" + Guid.NewGuid().ToString("N");
    // The key the settings manager really notes, so renaming it there fails here.
    private static readonly string SettingsKey = (string)typeof(OmniGlobalSettingsManager)
        .GetField("CacheKey", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
    private static byte[] Body(string s = "payload") => System.Text.Encoding.UTF8.GetBytes(s);

    private static (DependencyScope scope, ResponseRecording rec) Fill(Action notes, byte[]? body = null)
    {
        var scope = CacheDeps.OpenScope();
        notes();
        var rec = new ResponseRecording();
        rec.Record(200, "application/json", null, body ?? Body(), false);
        CacheDeps.Seal(scope);
        return (scope, rec);
    }

    [Fact]
    public void AccessAndSettingsReadsAlone_DoNotMakeAFillCacheable()
    {
        var cache = new ResponseCache();
        string user = Guid.NewGuid().ToString("N");
        var (scope, rec) = Fill(() =>
        {
            CacheDeps.NoteRead(KMProfileManager.AccessDependencyKey(user));
            CacheDeps.NoteRead(SettingsKey);
        });

        Assert.Equal(2, scope.ReadCount);
        Assert.Equal(0, scope.PrimaryReadCount);
        Assert.False(cache.TryStoreFromRecording("GET|/untracked||" + user, rec, scope));
        Assert.False(cache.TryStoreFromParts("GET|/untracked||" + user, 200, "application/json", null, Body(), false, scope));
    }

    [Fact]
    public void AccessRead_StillInvalidates_WhenTheFillAlsoReadTrackedData()
    {
        var cache = new ResponseCache();
        string user = Guid.NewGuid().ToString("N");
        string data = K();
        var (scope, rec) = Fill(() =>
        {
            CacheDeps.NoteRead(data);
            CacheDeps.NoteRead(KMProfileManager.AccessDependencyKey(user));
        });
        string key = "GET|/tracked||" + user;

        Assert.True(cache.TryStoreFromRecording(key, rec, scope));
        CacheDeps.Bump(KMProfileManager.AccessDependencyKey(user));
        Assert.Null(cache.TryGetValid(key));
    }

    [Fact]
    public void ConcurrentFillsOfOneKey_KeepTheByteTotalExact()
    {
        var cache = new ResponseCache();
        string key = "GET|/same||anon:" + K();
        var fills = Enumerable.Range(0, 64).Select(i => Fill(() => CacheDeps.NoteRead(K()), Body(new string('x', 100 + i)))).ToArray();

        for (int round = 0; round < 20; round++)
        {
            Parallel.ForEach(fills, f => cache.TryStoreFromRecording(key, f.rec, f.scope));
            Parallel.For(0, 16, _ => cache.TryGetValid(key));
        }

        CacheEntry? entry = cache.TryGetValid(key);
        Assert.NotNull(entry);
        Assert.Equal(1, cache.EntryCount);
        Assert.Equal(entry!.SizeBytes, cache.TotalBytes);

        cache.Clear();
        Assert.Equal(0, cache.EntryCount);
        Assert.Equal(0, cache.TotalBytes);
    }

    [Fact]
    public void FullCache_EvictsToLowWaterMark_SoTheNextInsertDoesNotEvictAgain()
    {
        var cache = new ResponseCache();
        cache.Configure(maxBytes: 256L * 1024 * 1024, maxEntries: 100);

        for (int i = 0; i < 101; i++)
        {
            var (scope, rec) = Fill(() => CacheDeps.NoteRead(K()));
            cache.TryStoreFromRecording("GET|/e/" + i + "||anon", rec, scope);
        }
        Assert.True(cache.EntryCount <= 90, $"expected <= 90 entries, got {cache.EntryCount}");

        int afterEviction = cache.EntryCount;
        var (s2, r2) = Fill(() => CacheDeps.NoteRead(K()));
        cache.TryStoreFromRecording("GET|/e/next||anon", r2, s2);
        Assert.Equal(afterEviction + 1, cache.EntryCount);
        Assert.NotNull(cache.TryGetValid("GET|/e/next||anon"));
    }

    [Fact]
    public void FileKeyNoFillRead_IsNotRegisteredByAWrite()
    {
        string file = "file:c:/audit/" + Guid.NewGuid().ToString("N") + ".json";
        CacheDeps.Bump(file);
        CacheDeps.Bump(file);
        Assert.Equal(0, CacheDeps.CurrentVersion(file));
    }

    [Fact]
    public void FileKeyReadByAFill_IsInvalidatedByTheNextWrite()
    {
        var cache = new ResponseCache();
        string file = "file:c:/audit/" + Guid.NewGuid().ToString("N") + ".json";
        CacheDeps.Bump(file); // written before anyone cached it

        var (scope, rec) = Fill(() => CacheDeps.NoteRead(file));
        string key = "GET|/file||anon:" + file;
        Assert.True(cache.TryStoreFromRecording(key, rec, scope));
        Assert.NotNull(cache.TryGetValid(key));

        CacheDeps.Bump(file);
        Assert.Equal(1, CacheDeps.CurrentVersion(file));
        Assert.Null(cache.TryGetValid(key));
    }

    [Fact]
    public void FileKeyWrittenBetweenReadAndStore_DiscardsTheFill()
    {
        var cache = new ResponseCache();
        string file = "file:c:/audit/" + Guid.NewGuid().ToString("N") + ".json";
        var (scope, rec) = Fill(() => CacheDeps.NoteRead(file));
        CacheDeps.Bump(file);
        Assert.False(cache.TryStoreFromRecording("GET|/file-race||anon:" + file, rec, scope));
    }
}
