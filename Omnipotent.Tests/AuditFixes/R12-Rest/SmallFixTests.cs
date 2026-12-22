using Omnipotent.Services.KliveMultiTool.Tools;
using Omnipotent.Services.OmniUpdater;
using System.Runtime.CompilerServices;

namespace Omnipotent.Tests.AuditFixes.R12_Rest;

public class SmallFixTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc", true)]
    [InlineData("https://youtube.com/watch?v=abc", true)]
    [InlineData("http://M.YouTube.com/watch?v=abc", true)]
    [InlineData("https://youtu.be/abc", true)]
    [InlineData("https://evil.test/?x=youtube.com", false)]
    [InlineData("https://youtube.com.evil.test/watch", false)]
    [InlineData("https://notyoutube.com/watch", false)]
    [InlineData("https://youtube.com@evil.test/", false)]
    [InlineData("file:///C:/youtube.com", false)]
    [InlineData("javascript:alert('youtube.com')", false)]
    [InlineData("www.youtube.com/watch?v=abc", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyYoutubesOwnHostsAreOpened(string? url, bool allowed) => Assert.Equal(allowed, YoutubeViewBot.IsYoutubeUrl(url));

    /// <summary>The script's own branches were run in a scratch clone; this pins what ties it to OmniUpdater.</summary>
    [Fact]
    public void TheUpdateScriptDeploysTheAnnouncedCommitWithoutGitHooksAndPassesNeitherOn()
    {
        string script = File.ReadAllText(Path.Combine(RepoRoot(), "SyncAndStartOmnipotent.bat"));
        int At(string text)
        {
            int at = script.IndexOf(text, StringComparison.Ordinal);
            Assert.True(at >= 0, text + " is not in the script");
            return at;
        }

        int fetch = At("\ngit fetch origin ");
        Assert.InRange(At($"if defined {OmniUpdater.DeployShaVariable} set \"TARGET=%{OmniUpdater.DeployShaVariable}%\""), 0, fetch);
        Assert.InRange(At("set \"GIT_CONFIG_KEY_0=core.hooksPath\""), 0, fetch);
        Assert.InRange(At("set \"GIT_CONFIG_KEY_1=core.fsmonitor\""), 0, fetch);

        int start = At("\nstart OmnipotentProcessMonitor.exe");
        Assert.InRange(At($"set \"{OmniUpdater.DeployShaVariable}=\""), At("\n:start_server"), start);
        Assert.InRange(At("set \"GIT_CONFIG_COUNT=\""), At("\n:start_server"), start);
        Assert.DoesNotContain("git pull", script);
    }

    private static string RepoRoot([CallerFilePath] string here = "")
    {
        string? folder = Path.GetDirectoryName(here);
        while (folder != null && !File.Exists(Path.Combine(folder, "Omnipotent.sln"))) folder = Path.GetDirectoryName(folder);
        return folder ?? throw new InvalidOperationException("Omnipotent.sln was not found above " + here);
    }
}
