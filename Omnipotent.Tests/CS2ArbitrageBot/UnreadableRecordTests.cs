using System.Collections.Concurrent;
using Newtonsoft.Json;
using Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs;
using static Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs.Scanalytics;

namespace Omnipotent.Tests.CS2ArbitrageBot;

/// <summary>Reading the record folders: side by side, in order, and never losing a file without saying so.</summary>
public sealed class UnreadableRecordTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "cs2-records-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentBag<(string Path, Exception Error)> unreadable = new();

    public UnreadableRecordTests() { Directory.CreateDirectory(directory); }

    public void Dispose()
    {
        try { Directory.Delete(directory, recursive: true); } catch { }
    }

    private string Write(string name, string content)
    {
        string path = Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private string Purchase(int number) => Write($"{number:000}.json", JsonConvert.SerializeObject(new PurchasedListing { CSFloatListingID = "l" + number }));

    private Task<List<PurchasedListing>> LoadAsync() => Scanalytics.JsonFiles<PurchasedListing>(directory,
        (path, ex) => unreadable.Add((path, ex)), p => !string.IsNullOrEmpty(p.CSFloatListingID));

    [Fact]
    public async Task EveryFileIsRead_InTheFoldersOrder()
    {
        for (int i = 0; i < 60; i++) Purchase(i);
        var loaded = await LoadAsync();
        Assert.Equal(Directory.GetFiles(directory, "*.json").Select(f => "l" + int.Parse(Path.GetFileNameWithoutExtension(f))), loaded.Select(p => p.CSFloatListingID));
        Assert.Empty(unreadable);
        Assert.Empty(await Scanalytics.JsonFiles<PurchasedListing>(Path.Combine(directory, "missing"), (_, _) => Assert.Fail("nothing to read")));
    }

    [Fact]
    public async Task ADamagedOrEmptyRecordIsReported_LeftInPlace_AndDoesNotStopTheRest()
    {
        Purchase(1);
        var bad = new[] { Write("a.json", "{ damaged"), Write("b.json", "null"), Write("c.json", ""), Write("d.json", "{}") };
        Purchase(2);
        Assert.Equal(new[] { "l1", "l2" }, (await LoadAsync()).Select(p => p.CSFloatListingID).Order());
        Assert.Equal(bad, unreadable.Select(u => u.Path).Order(StringComparer.Ordinal));
        Assert.All(bad, path => Assert.True(File.Exists(path)));
        Assert.Equal("{ damaged", File.ReadAllText(bad[0]));
    }

    [Fact]
    public async Task AFileInUseIsTriedAgain_AndReportedWhenItStaysInUse()
    {
        string path = Purchase(1);
        Task<List<PurchasedListing>> loading;
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Empty(await LoadAsync());
            Assert.IsAssignableFrom<IOException>(Assert.Single(unreadable).Error);
            unreadable.Clear();
            loading = LoadAsync();
            await Task.Delay(50);
        }
        Assert.Equal("l1", Assert.Single(await loading).CSFloatListingID);
        Assert.Empty(unreadable);
    }

    [Fact]
    public void TheAlertNamesEveryFile_AndAnotherDamagedFileIsANewAlert()
    {
        (string Path, Exception Error) File(string name) => (Path.Combine(directory, name), new IOException("in use"));
        var (key, message) = Scanalytics.UnreadablePurchasesAlert(new[] { File("a.json"), File("b.json") });
        Assert.Contains("a.json", message);
        Assert.Contains("b.json", message);
        Assert.Equal(key, Scanalytics.UnreadablePurchasesAlert(new[] { File("b.json"), File("a.json") }).Key);
        Assert.NotEqual(key, Scanalytics.UnreadablePurchasesAlert(new[] { File("a.json"), File("b.json"), File("c.json") }).Key);
    }
}
