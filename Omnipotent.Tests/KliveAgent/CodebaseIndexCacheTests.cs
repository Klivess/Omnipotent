using Omnipotent.Services.KliveAgent;

namespace Omnipotent.Tests.KliveAgent;

/// <summary>The index's cache file is rewritten when the index changed, and only then.</summary>
public sealed class CodebaseIndexCacheTests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "index-cache-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource stop = new();
    private KliveAgentCodebaseIndex index = null!;

    private string CacheDirectory => Path.Combine(root, "cache");
    private string CacheFile => Path.Combine(CacheDirectory, "codebase_index.json");
    private DateTime written;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        Write("One.cs", "One");
        Write("Two.cs", "Two");
        index = new KliveAgentCodebaseIndex(root, CacheDirectory);
        await index.InitializeAsync(stop.Token);
        written = File.GetLastWriteTimeUtc(CacheFile);
        await Task.Delay(30); // so that a second save has a later time
    }

    public Task DisposeAsync()
    {
        stop.Cancel();
        Directory.Delete(root, recursive: true);
        return Task.CompletedTask;
    }

    private void Write(string file, string type)
    {
        string path = Path.Combine(root, file);
        DateTime previous = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.UtcNow;
        File.WriteAllText(path, $"namespace A; public class {type} {{ public void Run() {{}} }}");
        File.SetLastWriteTimeUtc(path, previous.AddSeconds(5));
    }

    private bool Saved => File.GetLastWriteTimeUtc(CacheFile) != written;

    /// <summary>What a restarted agent would load, with no source file left to parse.</summary>
    private async Task<string[]> TypesInCacheAsync()
    {
        string json = await File.ReadAllTextAsync(CacheFile);
        var files = Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, KliveAgentCodebaseIndex.FileIndexData>>(json)!;
        return files.Values.SelectMany(f => f.Symbols)
            .Where(s => s.Kind == KliveAgentCodebaseIndex.CodeSymbolKind.Type).Select(s => s.Name).Order().ToArray();
    }

    [Fact]
    public async Task NothingChanged_IsNotSavedAgain()
    {
        await index.RefreshAsync();
        Assert.False(Saved);
    }

    [Fact]
    public async Task ChangedAddedAndRemovedFiles_AreEachSaved()
    {
        Write("One.cs", "Renamed");
        await index.RefreshAsync();
        Assert.Equal(new[] { "Renamed", "Two" }, await TypesInCacheAsync());

        Write("Three.cs", "Three");
        await index.RefreshAsync();
        Assert.Equal(new[] { "Renamed", "Three", "Two" }, await TypesInCacheAsync());

        File.Delete(Path.Combine(root, "Two.cs"));
        await index.RefreshAsync();
        Assert.Equal(new[] { "Renamed", "Three" }, await TypesInCacheAsync());
    }

    [Fact]
    public async Task FullRebuild_IsSaved()
    {
        await index.RebuildAsync();
        Assert.True(Saved);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    public async Task CacheFileChangedFromOutside_IsWrittenAgain(string content)
    {
        await File.WriteAllTextAsync(CacheFile, content);
        await index.RefreshAsync();
        Assert.Equal(new[] { "One", "Two" }, await TypesInCacheAsync());
    }

    [Fact]
    public async Task AfterARestart_NothingChanged_IsNotSavedAgain()
    {
        var restarted = new KliveAgentCodebaseIndex(root, CacheDirectory);
        await restarted.InitializeAsync(stop.Token);
        Assert.False(Saved);
        Assert.Single(restarted.FindDefinitions("One"));
    }

    [Fact]
    public async Task DeletedCacheFile_IsWrittenAgain()
    {
        File.Delete(CacheFile);
        await index.RefreshAsync();
        Assert.Equal(new[] { "One", "Two" }, await TypesInCacheAsync());
    }

    [Fact]
    public async Task FailedSave_IsTriedAgainAtTheNextRefresh()
    {
        Write("One.cs", "Renamed");
        // Something that cannot be replaced by a file stands where the temporary file goes.
        Directory.CreateDirectory(CacheFile + ".tmp");
        await index.RefreshAsync();
        Assert.Equal(new[] { "One", "Two" }, await TypesInCacheAsync());

        Directory.Delete(CacheFile + ".tmp");
        await index.RefreshAsync(); // no source file changed since
        Assert.Equal(new[] { "Renamed", "Two" }, await TypesInCacheAsync());
    }
}
