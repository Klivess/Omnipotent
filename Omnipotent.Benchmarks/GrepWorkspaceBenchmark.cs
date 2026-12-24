using System.Text;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Benchmarks;

/// <summary>An agent's grep over a whole workspace for something found in a few places, near the end.</summary>
/// <param name="tooSlow">The pattern is one that runs into its time limit on the first file.</param>
public sealed class GrepWorkspaceBenchmark(bool tooSlow = false) : IBenchmark
{
    private const string StewardID = "bench";
    private StewardCommanderTools tools = null!;
    private string output = "";

    public string Name => tooSlow ? "demiurge/grep-too-slow" : "demiurge/grep-workspace";
    public string DataSize => "2,100 files in 100 folders, about 50 MB of text and 100 binary files";
    public int WarmIterations => tooSlow ? 8 : 20;

    public Task SetupAsync(string workDirectory)
    {
        OmniPaths.GlobalPaths.DemiurgeDirectory = workDirectory;
        var store = new StewardStore(_ => { });
        var log = new StewardEventLogStore(_ => { });
        var steward = store.CreateSteward("Bench", "goal", 100, 100, 10, 5, StewardID);
        steward.Status = StewardStatus.Active;
        store.SaveSteward(steward);
        var budget = new StewardBudgetLedger(store, log, new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { });
        tools = new StewardCommanderTools(steward, log, new StewardDigestStore(_ => { }), new StewardSubAgentManager(store, log),
            new StewardGateManager(log, _ => { }), budget, new StewardVault(_ => { }), store, "worker-1", "wake");

        string work = StewardWorkspaceLocator.HostRoot(StewardID);
        var random = new Random(7);
        for (int i = 0; i < 2_100; i++)
        {
            string folder = Path.Combine(work, "work", $"d{i % 100:00}");
            Directory.CreateDirectory(folder);
            if (i % 21 == 20)
            {
                byte[] binary = new byte[60_000];
                random.NextBytes(binary);
                File.WriteAllBytes(Path.Combine(folder, $"image-{i:0000}.bin"), binary);
                continue;
            }
            var text = new StringBuilder();
            for (int line = 0; text.Length < 25_000; line++)
                text.Append("row ").Append(line).Append(" of file ").Append(i).Append(" with some ordinary words in it\n");
            if (i % 300 == 299) text.Append("the wanted marker\n");
            File.WriteAllText(Path.Combine(folder, $"notes-{i:0000}.txt"), text.ToString());
        }
        return Task.CompletedTask;
    }

    public async Task RunAsync(int iteration) =>
        output = (await tools.DispatchAsync("grep", JsonConvert.SerializeObject(new { pattern = tooSlow ? "^(([a-z0-9]+)+ ?)+!$" : "want[a-z]+ marker", path = "", maxResults = 100 }),
            CancellationToken.None)).ResultText;

    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(output)));
    public Task CleanupAsync() => Task.CompletedTask;
}
