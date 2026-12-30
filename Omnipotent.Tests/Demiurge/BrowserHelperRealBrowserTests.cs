using System.Diagnostics;

namespace Omnipotent.Tests.Demiurge;

/// <summary>Needs Python and a Chromium browser on this machine; reports Skipped without either.</summary>
public sealed class RealBrowserFactAttribute : FactAttribute
{
    internal static readonly string? Browser = new[]
    {
        @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
        @"C:\Program Files\Google\Chrome\Application\chrome.exe", "/usr/bin/chromium", "/usr/bin/chromium-browser", "/usr/bin/google-chrome",
    }.FirstOrDefault(File.Exists);

    public RealBrowserFactAttribute()
    {
        Skip = Browser == null ? "No Chromium browser was found." : new PythonFactAttribute().Skip;
    }
}

/// <summary>
/// The browser helper against a real browser: its page code runs against real event handling, real
/// downloads and real tabs, none of which a stand-in shows. The cases are in BrowserHelper/browser_helper_tests.py,
/// which starts a headless browser with its own profile and closes only that one.
/// </summary>
[Collection("DemiurgeSerial")]
public class BrowserHelperRealBrowserTests
{
    [RealBrowserFact]
    public async Task HelperDoesWhatItSays_InARealBrowser()
    {
        string source = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var start = new ProcessStartInfo(PythonFactAttribute.Interpreter)
        {
            UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true,
        };
        foreach (string argument in new[]
                 {
                     "-B", Path.Combine(source, "Omnipotent.Tests", "Demiurge", "BrowserHelper", "browser_helper_tests.py"),
                     Path.Combine(source, "Omnipotent", "Services", "Demiurge", "Containers", "browser-inspect.py"), RealBrowserFactAttribute.Browser!,
                 })
            start.ArgumentList.Add(argument);
        start.Environment["PYTHONIOENCODING"] = "utf-8";

        using var run = Process.Start(start)!;
        var output = run.StandardOutput.ReadToEndAsync();
        var errors = run.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(9));
        try { await run.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            run.Kill(entireProcessTree: true);
            Assert.Fail("The browser tests did not end within 9 minutes.");
        }
        string said = await errors + await output;
        Assert.True(run.ExitCode == 0, said.Length <= 8000 ? said : said[^8000..]);
    }
}
