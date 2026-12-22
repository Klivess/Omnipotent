using System.Diagnostics;
using Omnipotent.Services.KliveGames.Games.Terraria;
using Omnipotent.Services.KliveGames.Runtime;
using KG = Omnipotent.Services.KliveGames.KliveGames;

namespace Omnipotent.Tests.AuditFixes.P069_KliveGames;

public sealed class KliveGamesAuditFixTests
{
    private static TerrariaProvider Terraria() => new(_ => Task.CompletedTask);

    [Theory]
    [InlineData("Steve has joined.", "Steve")]
    [InlineData("Big Steve has joined.", "Big Steve")]
    public void TerrariaJoin_ReadsARealJoinLine(string line, string expected)
    {
        Assert.True(Terraria().TryParsePlayerJoin(line, out var player));
        Assert.Equal(expected, player);
    }

    [Theory]
    [InlineData("<Bob> Steve has joined.")]
    [InlineData("<Server> Steve has joined.")]
    public void TerrariaJoin_IgnoresAJoinTypedIntoChat(string line)
        => Assert.False(Terraria().TryParsePlayerJoin(line, out _));

    [Fact]
    public void TerrariaLeave_IgnoresALeaveTypedIntoChat()
    {
        Assert.False(Terraria().TryParsePlayerLeave("<Bob> Steve has left.", out _));
        Assert.True(Terraria().TryParsePlayerLeave("Steve has left.", out var player));
        Assert.Equal("Steve", player);
    }

    [Theory]
    [InlineData("v2024.05.3.0", true)]
    [InlineData("2023.8.3.4", true)]
    [InlineData("../../../../attacker/repo/releases/download/v1", false)]
    [InlineData("v2024.05.3.0/../../x", false)]
    [InlineData("", false)]
    public void TModLoaderTag_OnlyReleaseVersionsAreAccepted(string tag, bool ok)
        => Assert.Equal(ok, TerrariaVersionService.IsTModLoaderTag(tag));

    [Fact]
    public void TModLoaderUrl_RefusesATagThatLeavesTheRepository()
    {
        var versions = new TerrariaVersionService(_ => Task.CompletedTask);
        Assert.Throws<ArgumentException>(() => versions.BuildTModLoaderUrl("../../attacker/repo/releases/download/v1"));
        Assert.Equal("https://github.com/tModLoader/tModLoader/releases/download/v2024.05.3.0/tModLoader.zip",
            versions.BuildTModLoaderUrl("v2024.05.3.0"));
    }

    [Fact]
    public void BackupRetryDelay_DoublesAfterEachFailureUpToADay()
    {
        Assert.Equal(TimeSpan.FromMinutes(15), KG.BackupRetryDelay(1));
        Assert.Equal(TimeSpan.FromMinutes(30), KG.BackupRetryDelay(2));
        Assert.Equal(TimeSpan.FromMinutes(60), KG.BackupRetryDelay(3));
        Assert.Equal(TimeSpan.FromHours(24), KG.BackupRetryDelay(50));
    }

    [Fact]
    public void ResourceSampler_LeavesOutEverythingBelowAChildOfARecycledPid()
    {
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0);
        // 10 is the server. 20 and 21 are its own. 30 is older: its real parent had PID 10 before the server
        // did, and 31 and 32 are what 30 started since. 40 cannot be read. 22 repeats the mistake a level down.
        var children = new Dictionary<int, List<int>>
        {
            [10] = new() { 20, 30, 40 }, [20] = new() { 21, 22 }, [22] = new() { 23 },
            [30] = new() { 31 }, [31] = new() { 32 }, [40] = new() { 41 },
        };
        var started = new Dictionary<int, DateTime?>
        {
            [20] = t0.AddMinutes(2), [21] = t0.AddMinutes(3), [22] = t0.AddMinutes(1), [23] = t0.AddMinutes(9),
            [30] = t0.AddHours(-5), [31] = t0.AddMinutes(5), [32] = t0.AddMinutes(6),
            [40] = null, [41] = t0.AddMinutes(5),
        };

        var found = ResourceSampler.WalkDescendants(10, t0, children, pid => started[pid]);

        Assert.Equal(new[] { 20, 21 }, found.Select(p => p.pid).OrderBy(p => p));
    }

    [Fact]
    public void ResourceSampler_FindsTheChildrenOfAWrapperProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        // cmd.exe → ping.exe, the shape of tModLoader's cmd.exe → dotnet.
        var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("ping -n 30 127.0.0.1 >NUL");
        using var wrapper = Process.Start(psi)!;
        try
        {
            // The wrapper's console host is a child too and shows up first, so wait for ping itself.
            static bool IsPing(int pid)
            {
                try { using var p = Process.GetProcessById(pid); return p.ProcessName.Equals("PING", StringComparison.OrdinalIgnoreCase); }
                catch { return false; }
            }
            bool found = false;
            for (int i = 0; i < 100 && !found; i++)
            {
                Thread.Sleep(100);
                found = ResourceSampler.Descendants(wrapper.Id, wrapper.StartTime).Any(p => IsPing(p.pid));
            }
            Assert.True(found, "The wrapper's child process was not found.");

            var sampler = new ResourceSampler();
            using var self = Process.GetProcessById(wrapper.Id);
            long cmdAlone = self.WorkingSet64;
            var (_, ram) = sampler.Sample(self);
            Assert.True(ram > cmdAlone, "The sample should include the child's memory.");
        }
        finally
        {
            try { wrapper.Kill(entireProcessTree: true); } catch { }
        }
    }
}
