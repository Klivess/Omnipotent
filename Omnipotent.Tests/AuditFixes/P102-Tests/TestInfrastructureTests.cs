using System.Net;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;
using Omnipotent.Tests.KliveAPI;

namespace Omnipotent.Tests.AuditFixes.P102Tests;

/// <summary>The helpers the other tests stand on.</summary>
public sealed class TestInfrastructureTests
{
    [Fact]
    public void DemiurgeStores_WriteToThisRunsFolder_NotTheBuildOutput()
    {
        string stewardID = "test_" + Guid.NewGuid().ToString("N");
        new StewardEventLogStore(_ => { }).Append(new StewardEvent { StewardID = stewardID, Type = StewardEventTypes.Status, Text = "x" });
        new StewardDigestStore(_ => { }).SaveDigest(new StewardDigest { StewardID = stewardID });

        Assert.Equal(2, Directory.EnumerateFiles(TestRunData.Root, stewardID + ".*", SearchOption.AllDirectories).Count());
        string buildOutput = Path.GetFullPath(AppContext.BaseDirectory);
        foreach (string path in new[] { OmniPaths.GlobalPaths.DemiurgeIndexFile, OmniPaths.GlobalPaths.DemiurgeEventLogDirectory,
            OmniPaths.GlobalPaths.DemiurgeStimulusDirectory, OmniPaths.GlobalPaths.DemiurgeVaultsDirectory })
            Assert.False(Path.GetFullPath(OmniPaths.GetPath(path)).StartsWith(buildOutput, StringComparison.OrdinalIgnoreCase), path);
    }

    [Fact]
    public void LoopbackListener_TakesAnotherPortWhenTheProbedOneIsTaken()
    {
        using HttpListener first = LoopbackHttpListener.Start(out int taken);
        int probes = 0;
        using HttpListener second = LoopbackHttpListener.Start(() =>
        {
            if (++probes == 1) return taken;
            using HttpListener free = LoopbackHttpListener.Start(out int port);
            return port;
        }, out int used);

        Assert.True(second.IsListening);
        Assert.NotEqual(taken, used);
        Assert.Equal(2, probes);
    }

    [Fact]
    public void EnvironmentFact_IsSkippedOnlyWhileItsVariableIsUnset()
    {
        string variable = "OMNI_TEST_" + Guid.NewGuid().ToString("N");
        Assert.Contains(variable, new EnvironmentFactAttribute(variable, "run it").Skip);
        Environment.SetEnvironmentVariable(variable, "1");
        try { Assert.Null(new EnvironmentFactAttribute(variable, "run it").Skip); }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }
}
