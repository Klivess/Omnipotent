using Omnipotent.Services.OmniStartupManager;

namespace Omnipotent.Tests.AuditFixes.P099;

/// <summary>The empty files made at boot are closed again and never replace one that is already there.</summary>
public sealed class StartupPrerequisiteFileTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("omni-startup-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void A_missing_file_is_created_empty_and_can_be_opened_exclusively_at_once()
    {
        string path = Path.Combine(directory, "state.json");

        Assert.True(OmniStartupManager.CreateEmptyFileIfMissing(path));

        using var owner = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(0, owner.Length);
    }

    [Fact]
    public void A_new_file_can_be_replaced_at_once()
    {
        string path = Path.Combine(directory, "visitor.key");
        string temp = path + ".tmp";
        File.WriteAllText(temp, "key");

        Assert.True(OmniStartupManager.CreateEmptyFileIfMissing(path));
        File.Move(temp, path, true);

        Assert.Equal("key", File.ReadAllText(path));
    }

    [Fact]
    public void An_existing_file_keeps_its_content()
    {
        string path = Path.Combine(directory, "Rooms.json");
        File.WriteAllText(path, "[1]");

        Assert.False(OmniStartupManager.CreateEmptyFileIfMissing(path));

        Assert.Equal("[1]", File.ReadAllText(path));
    }

    [Fact]
    public async Task Only_one_of_many_concurrent_callers_creates_the_file()
    {
        string path = Path.Combine(directory, "telemetry.db");

        bool[] created = await Task.WhenAll(Enumerable.Range(0, 32)
            .Select(_ => Task.Run(() => OmniStartupManager.CreateEmptyFileIfMissing(path))));

        Assert.Single(created, c => c);
    }

    [Fact]
    public void A_file_that_cannot_be_created_is_reported_not_swallowed()
    {
        string path = Path.Combine(directory, "missing-folder", "state.json");

        Assert.Throws<DirectoryNotFoundException>(() => OmniStartupManager.CreateEmptyFileIfMissing(path));
    }
}
