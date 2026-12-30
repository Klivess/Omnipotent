using System.Text;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

/// <summary>A long tool result used to lose everything after its first 9,600 characters, the error at its end first of all.</summary>
[Collection("DemiurgeSerial")]
public class StewardToolOutputTests
{
    // Built here, so that no scanner takes this file for a leak.
    private static readonly string Token = string.Concat("k3Jq9LmZx7Rt", "Vb2Nw8Yp5Hc4", "Fd6Gs1Ua0EoT");
    private const int Budget = DemiurgeContextBudget.ToolResultBudget;

    [Fact]
    public async Task ShortOutput_IsLeftAlone_AndWritesNothing()
    {
        string steward = NewID();
        var fitted = await StewardToolOutput.FitAsync(steward, "commander", "run_bash", "all good", Budget);
        Assert.Equal("all good", fitted.ToString());
        Assert.False(Directory.Exists(StewardAgentRuntime.HostPath(steward, "commander")));
    }

    [Fact]
    public async Task LongOutput_ShowsStartAndEnd_AndKeepsAllOfIt()
    {
        string steward = NewID();
        string text = string.Join("\n", Enumerable.Range(1, 5000).Select(i => $"line {i} of the build"));
        string shown = (await StewardToolOutput.FitAsync(steward, "commander", "run_bash", text, Budget)).ToString();

        Assert.True(DemiurgeContextBudget.EstimateTokens(shown) <= Budget, $"{shown.Length} characters");
        Assert.StartsWith("line 1 of the build\n", shown);
        Assert.Contains("\nline 5000 of the build\n", shown);
        Assert.Contains("not shown", shown);
        Assert.Contains("5,000 lines", shown);
        string file = Assert.Single(Directory.GetFiles(StewardAgentRuntime.HostPath(steward, "commander", "tool-output")));
        Assert.Contains("/agent-runtime/tool-output/" + Path.GetFileName(file), shown);
        Assert.Equal(text, await File.ReadAllTextAsync(file));

        // The same output again is the same text, or the checks for repeated calls would see news in it.
        Assert.Equal(shown, (await StewardToolOutput.FitAsync(steward, "commander", "run_bash", text, Budget)).ToString());
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!));
    }

    [Fact]
    public async Task OneHugeLine_AndOutputOverTheFileLimit_StayBounded()
    {
        string steward = NewID();
        string text = "START" + new string('é', 3_000_000) + "END";
        string shown = (await StewardToolOutput.FitAsync(steward, "commander", "http_request", text, Budget)).ToString();
        Assert.True(DemiurgeContextBudget.EstimateTokens(shown) <= Budget);
        Assert.StartsWith("START", shown);
        Assert.Contains("END\n[Whole output", shown);
        string file = Assert.Single(Directory.GetFiles(StewardAgentRuntime.HostPath(steward, "commander", "tool-output")));
        Assert.InRange(new FileInfo(file).Length, 1, StewardToolOutput.MaxFileBytes);
        Assert.EndsWith("END", await File.ReadAllTextAsync(file));
    }

    [Fact]
    public void Masking_AMegabyte_ReachesEverySecret()
    {
        string row = "2026-12-30 12:00:00 GET /items?id=1234567890&ref=abcdefghij 200 5ms\n";
        var text = new StringBuilder();
        while (text.Length < 1_500_000) text.Append(row).Append(text.Length % 7 == 0 ? $"token ghp_{Token}\n" : "");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        string masked = StewardToolOutput.MaskInParts(text.ToString());
        Assert.DoesNotContain(Token[..8], masked);
        Assert.Contains(row, masked);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), watch.Elapsed.ToString());
    }

    [Fact]
    public void Trim_DropsOldFiles_ThenTheOldestBeyondTheLimits()
    {
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "tool-output-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var now = DateTime.UtcNow;
            for (int i = 0; i < StewardToolOutput.MaxFiles + 5; i++)
            {
                string path = Path.Combine(folder, $"f{i:000}.txt");
                File.WriteAllText(path, "x");
                File.SetLastWriteTimeUtc(path, now.AddMinutes(-i));
            }
            string old = Path.Combine(folder, "old.txt");
            File.WriteAllText(old, "x");
            File.SetLastWriteTimeUtc(old, now.AddDays(-4));
            StewardToolOutput.Trim(folder, null, now);
            Assert.False(File.Exists(old));
            Assert.Equal(StewardToolOutput.MaxFiles, Directory.GetFiles(folder).Length);
            Assert.True(File.Exists(Path.Combine(folder, "f000.txt")));
            Assert.False(File.Exists(Path.Combine(folder, "f064.txt")));
        }
        finally { Directory.Delete(folder, true); }
    }

    [WindowsFact]
    public async Task AHostScript_ThatPrintsALot_ShowsItsError_AndTheFileReadsBackThroughTheTools()
    {
        var (tools, steward) = NewTools();
        var result = await Run(tools, "run_powershell", new
        {
            script = "1..4000 | ForEach-Object { \"step $_\" }\n'token ghp_" + Token + "'\nthrow 'the disk is on fire'",
        });
        Assert.False(result.Succeeded);
        Assert.Contains("step 1\n", result.ResultText.Replace("\r", ""));
        Assert.Contains("the disk is on fire", result.ResultText);
        Assert.DoesNotContain("ghp_" + Token[..8], result.ResultText);
        string file = Assert.Single(Directory.GetFiles(StewardAgentRuntime.HostPath(steward, "commander", "tool-output")));
        string saved = await File.ReadAllTextAsync(file);
        Assert.Contains("step 2000", saved);
        Assert.DoesNotContain("ghp_" + Token[..8], saved); // masked on the disk as in the answer

        string path = "/agent-runtime/tool-output/" + Path.GetFileName(file);
        Assert.Contains(path, result.ResultText);
        var part = await Run(tools, "read_file", new { path, startLine = 2000, maxLines = 5 });
        Assert.Contains("step 199", part.ResultText);
        var found = await Run(tools, "grep", new { pattern = "step 2345$", path });
        Assert.Contains("step 2345", found.ResultText);
    }

    [Fact]
    public void ReadFile_SaysWhereToGoOn()
    {
        string text = string.Join("\n", Enumerable.Range(1, 3000).Select(i => $"row {i}"));
        string first = StewardCommanderTools.SliceTextLines(text, 1, 4000);
        Assert.True(DemiurgeContextBudget.EstimateTokens(first) <= Budget);
        var next = System.Text.RegularExpressions.Regex.Match(first, @"^\[lines 1-(\d+) of 3000; go on with startLine=(\d+)\]\n");
        Assert.True(next.Success, first[..80]);
        Assert.EndsWith($"row {next.Groups[1].Value}", first);
        string second = StewardCommanderTools.SliceTextLines(text, int.Parse(next.Groups[2].Value), 4000);
        Assert.Contains($"]\nrow {next.Groups[2].Value}\n", second);
        Assert.Equal("a\nb", StewardCommanderTools.SliceTextLines("a\r\nb", 1, 400));
        Assert.StartsWith("[lines 2-2 of 3]\nb", StewardCommanderTools.SliceTextLines("a\nb\nc", 2, 1));
        Assert.Contains("only its start fits", StewardCommanderTools.SliceTextLines(new string('x', 50_000), 1, 10));
    }

    [Fact]
    public void ThePathInTheComputer_IsTheSameFileForTheHostTools()
    {
        Assert.Equal(".klive/agent-runtime/worker_1/tool-output/a.txt", StewardAgentRuntime.ToVolumePath("worker_1", "/agent-runtime/tool-output/a.txt"));
        Assert.Equal("work/agent-runtime/a.txt", StewardAgentRuntime.ToVolumePath("worker_1", "work/agent-runtime/a.txt"));
        Assert.Equal("shared", StewardAgentRuntime.Segment(DesktopAllocationMode.SharedDesktopWithInputLock, "worker"));
        Assert.Equal("worker", StewardAgentRuntime.Segment(DesktopAllocationMode.PerAgentContainers, "worker"));
    }

    private static string NewID() => "tooloutput" + Guid.NewGuid().ToString("N")[..10];

    private static Task<CommanderToolResult> Run(StewardCommanderTools tools, string tool, object args) =>
        tools.DispatchAsync(tool, JsonConvert.SerializeObject(args), CancellationToken.None);

    internal static (StewardCommanderTools Tools, string StewardID) NewTools()
    {
        var store = new StewardStore(_ => { });
        var log = new StewardEventLogStore(_ => { });
        var subAgents = new StewardSubAgentManager(store, log);
        var gates = new StewardGateManager(log, _ => { });
        var budget = new StewardBudgetLedger(store, log, new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { });
        var steward = store.CreateSteward("t", "goal", 100, 100, 10, 5);
        steward.Status = StewardStatus.Active;
        store.SaveSteward(steward);
        return (new StewardCommanderTools(steward, log, new StewardDigestStore(_ => { }), subAgents, gates, budget,
            new StewardVault(_ => { }), store, "commander", "wake1"), steward.StewardID);
    }
}
