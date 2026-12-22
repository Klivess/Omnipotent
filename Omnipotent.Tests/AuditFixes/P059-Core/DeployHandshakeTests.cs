using Omnipotent.Klives_Management.General_Analytics;
using Omnipotent.Service_Manager;

namespace Omnipotent.Tests.AuditFixes.P059_Core;

public class DeployHandshakeTests
{
    [Fact]
    public void Parse_ReadsTheScriptsStatusLines()
    {
        string text = "result=refused\r\nstep=check the working tree\r\ndetail=the working tree has local changes; the server was not stopped\r\ncommit=\r\n";
        var status = DeployHandshake.Parse(text, new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc));

        Assert.NotNull(status);
        Assert.Equal("refused", status!.Result);
        Assert.Equal("check the working tree", status.Step);
        Assert.Equal("the working tree has local changes; the server was not stopped", status.Detail);
        Assert.Equal(string.Empty, status.Commit);
    }

    [Fact]
    public void Parse_WithoutAResult_IsNotAStatus()
    {
        Assert.Null(DeployHandshake.Parse("", DateTime.UtcNow));
        Assert.Null(DeployHandshake.Parse("step=git fetch\r\n", DateTime.UtcNow));
    }

    [Fact]
    public void BuildErrors_KeepsDistinctCompilerErrorsOnly()
    {
        var log = new[]
        {
            "  Determining projects to restore...",
            @"C:\repo\Omnipotent\A.cs(10,5): error CS1002: ; expected [C:\repo\Omnipotent\Omnipotent.csproj]",
            @"C:\repo\Omnipotent\A.cs(10,5): error CS1002: ; expected [C:\repo\Omnipotent\Omnipotent.csproj]",
            @"C:\repo\Omnipotent\B.cs(3,1): warning CS0168: unused",
            @"C:\repo\Omnipotent\C.cs(7,9): error CS0103: The name 'x' does not exist",
        };

        var errors = DeployHandshake.BuildErrors(log);

        Assert.Equal(2, errors.Count);
        Assert.All(errors, e => Assert.Contains(": error ", e));
    }

    [Fact]
    public void IsUnderWay_IsARecentRunningStatusOnly()
    {
        var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        DeployHandshake.DeployStatus At(string result, int minutesAgo) => new() { Result = result, RecordedUtc = now.AddMinutes(-minutesAgo) };

        Assert.True(DeployHandshake.IsUnderWay(At("running", 1), now));
        Assert.False(DeployHandshake.IsUnderWay(At("running", 30), now));
        Assert.False(DeployHandshake.IsUnderWay(At("refused", 1), now));
        Assert.False(DeployHandshake.IsUnderWay(null, now));
    }

    [Fact]
    public void ServicesToStop_LeavesTheOwnerAndTheGameServersRunning()
    {
        var owner = new RecordingService("owner", new());
        var other = new RecordingService("other", new());
        var games = new Omnipotent.Services.KliveGames.KliveGames();

        Assert.Equal(new OmniService[] { other }, DeployHandshake.ServicesToStop(new OmniService[] { owner, games, other }, owner));
    }

    /// <summary>Records its quit handler, as a service that flushes on ServiceQuitRequest would run it.</summary>
    private sealed class RecordingService : OmniService
    {
        private readonly List<string> quits;
        private readonly int quitMs;
        public readonly ManualResetEventSlim Ready = new();

        public RecordingService(string name, List<string> quits, int quitMs = 0)
        {
            this.name = name;
            this.quits = quits;
            this.quitMs = quitMs;
        }

        protected override void ServiceMain()
        {
            ServiceQuitRequest += () =>
            {
                Thread.Sleep(quitMs);
                lock (quits) quits.Add(name);
            };
            Ready.Set();
        }

        public RecordingService Started()
        {
            ServiceStart();
            Assert.True(Ready.Wait(TimeSpan.FromSeconds(10)));
            return this;
        }
    }

    [Fact]
    public async Task StopAll_RunsEveryQuitHandler_AndTheLastGroupAfterTheRest()
    {
        var quits = new List<string>();
        var ledger = new RecordingService("ledger", quits).Started();
        var a = new RecordingService("a", quits, quitMs: 300).Started();
        var b = new RecordingService("b", quits).Started();

        var unfinished = await GracefulShutdown.StopAllAsync(new OmniService[] { ledger, a, b }, TimeSpan.FromSeconds(20), last: s => s == ledger);

        Assert.Empty(unfinished);
        Assert.Equal(3, quits.Count);
        Assert.Equal("ledger", quits[^1]);
    }

    [Fact]
    public async Task StopAll_NamesTheServiceThatRanOutOfTime()
    {
        var quits = new List<string>();
        var stuck = new RecordingService("stuck", quits, quitMs: 6000).Started();

        var unfinished = await GracefulShutdown.StopAllAsync(new OmniService[] { stuck }, TimeSpan.FromMilliseconds(200));

        Assert.Equal(new[] { "stuck" }, unfinished);
    }
}
