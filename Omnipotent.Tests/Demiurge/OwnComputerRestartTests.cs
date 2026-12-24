using System.Reflection;
using System.Runtime.CompilerServices;
using Docker.DotNet;
using Newtonsoft.Json.Linq;
using Omnipotent.Service_Manager;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;
using DemiurgeService = Omnipotent.Services.Demiurge.Demiurge;

namespace Omnipotent.Tests.Demiurge;

/// <summary>An agent restarts its own computer instead of asking Klives, through the service's own dispatch.</summary>
[Collection("DemiurgeSerial")]
public sealed class OwnComputerRestartTests : IDisposable
{
    private const string RealTitle = "Docker is back but my desktop has no screen — one restart to unblock the o2 publish?";
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
    private readonly string temp = Path.Combine(Path.GetTempPath(), "own-computer-restart", Guid.NewGuid().ToString("N"));
    private readonly ComputerSupervisionTests.FakeDocker docker = new();
    private readonly ComputerDaemonTests.FakeDaemon daemon = new();
    private readonly DockerClient client;
    private readonly ContainerDesktopManager manager;
    private readonly DemiurgeService svc = new();
    private readonly Steward steward;
    private readonly List<string> ran = new();

    public OwnComputerRestartTests()
    {
        client = new DockerClientConfiguration(new Uri("http://localhost"), new ComputerSupervisionTests.FakeCredentials(docker)).CreateClient();
        var registry = new ContainerRegistry(_ => { }, Path.Combine(temp, "registry.json"));
        manager = new ContainerDesktopManager(registry, new ContainerOrchestrator(registry, client, StewardContainerConfig.DockerUriDefault),
            new DockerRecoveryTests.FakeHost { Engine = DockerEngineState.Answering });
        daemon.OnExec = body => { lock (ran) ran.Add(body); return (200, "{\"exitCode\":0,\"stdout\":\"\",\"stderr\":\"\"}"); };
        docker.DaemonPort = daemon.Port;

        void Set(string name, object value) => typeof(DemiurgeService).GetProperty(name, Private)!.SetValue(svc, value);
        var services = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
        services.activeServices = new List<OmniService>();
        typeof(OmniService).GetField("serviceManager", Private)!.SetValue(svc, services);
        Set(nameof(DemiurgeService.Store), new StewardStore(_ => { }));
        Set(nameof(DemiurgeService.EventLog), new StewardEventLogStore(_ => { }));
        Set(nameof(DemiurgeService.Settings), new StewardSettingsStore());
        Set(nameof(DemiurgeService.TierRouter), new StewardTierRouter(svc.Settings));
        Set(nameof(DemiurgeService.Gates), new StewardGateManager(svc.EventLog, _ => { }) { AnswerGrace = TimeSpan.FromMilliseconds(50) });
        Set(nameof(DemiurgeService.Directives), new StewardDirectiveStore(_ => { }, Path.Combine(temp, "directives")));
        Set(nameof(DemiurgeService.RuntimeState), new StewardRuntimeStateStore(_ => { }, Path.Combine(temp, "runtime")));
        Set(nameof(DemiurgeService.Desktops), manager);
        steward = svc.Store.CreateSteward("t", "goal", 100, moneyBudgetUsd: 30, moneyAutonomousThresholdUsd: 0, subAgentCap: 4);
        steward.Status = StewardStatus.Active;
        steward.DesktopAllocation = DesktopAllocationMode.PerAgentContainers;
        svc.Store.SaveSteward(steward);
    }

    public void Dispose()
    {
        manager.StopSupervision();
        client.Dispose();
        docker.Dispose();
        daemon.Dispose();
        try { Directory.Delete(temp, true); } catch (DirectoryNotFoundException) { }
    }

    private DesktopContainerRecord Computer(string? agent = "commander")
    {
        var record = new DesktopContainerRecord
        {
            ContainerID = new('a', 64), StewardID = steward.StewardID, AgentID = agent, BrowserServiceHostPort = daemon.Port,
            CreatedAt = DateTime.UtcNow.AddHours(-1), LastUsedAt = DateTime.UtcNow.AddMinutes(-1),
        };
        docker.States[record.ContainerID] = "running";
        manager.Registry.Add(record);
        return record;
    }

    private Task<CommanderToolResult> Call(string tool, object args, string agent = "commander") =>
        svc.CommanderToolDispatch(steward, agent, "w", tool, JObject.FromObject(args).ToString(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(40));

    private Task<CommanderToolResult> Ask(string title) => Call("request_user_approval", new { title, description = "d", rationale = "r" });

    private List<string> Waiting() => svc.Gates.ListPending(steward.StewardID).Select(g => g.Title).ToList();

    [Theory]
    [InlineData(RealTitle, true)]
    [InlineData("Restart my computer?", true)]
    [InlineData("My browser is wedged: may I reboot the container", true)]
    [InlineData("Reset the password of the shop account", false)]
    [InlineData("Restart the game server on the rented computer", false)]
    [InlineData("Publish the o2 video from my browser", false)]
    [InlineData("", false)]
    public void ARequestToRestartOnesOwnComputerIsRecognised(string title, bool expected) =>
        Assert.Equal(expected, StewardOwnComputer.AsksForRestart(title));

    [Fact]
    public async Task KlivesIsNotAskedForARestartTheAgentHasNotTried()
    {
        Computer();
        var refused = await Ask(RealTitle);
        Assert.False(refused.Succeeded);
        Assert.Contains("desktop op=restart", refused.ResultText);
        Assert.Empty(Waiting());

        var restarted = await Call("computer_restart", new { what = "browser" });
        Assert.True(restarted.Succeeded, restarted.ResultText);
        Assert.Contains(ran, body => body.Contains("firefox-esr") && body.Contains("pkill")); // stopped
        Assert.Contains(ran, body => body.Contains("wait_cdp"));                               // and started again
        Assert.Empty(Waiting());

        await Ask(RealTitle); // it tried, so now it may ask
        Assert.Equal(RealTitle, Assert.Single(Waiting()));
    }

    [Fact]
    public async Task ACardAboutAComputerThatWorksAgainIsTakenBackAndOthersStay()
    {
        Computer();
        async Task Open(string title, string agent = "commander", StewardGateEffect? effect = null) => await svc.Gates.OpenGateAsync(
            new StewardGate { StewardID = steward.StewardID, AgentID = agent, Title = title, Effect = effect }, CancellationToken.None);
        await Open(RealTitle);
        await Open("Publish the o2 video now?");
        await Open("Restart my computer, says the worker", agent: "worker-1");

        var ready = await Call("ensure_desktop_ready", new { });

        Assert.True(ready.Succeeded, ready.ResultText);
        Assert.Contains("was taken back", ready.ResultText);
        Assert.Equal(new[] { "Publish the o2 video now?", "Restart my computer, says the worker" }, Waiting().Order());
    }

    [Fact]
    public async Task ASharedComputerIsNotRestartedUnderTheAgentThatUsesIt()
    {
        steward.DesktopAllocation = DesktopAllocationMode.SharedDesktopWithInputLock;
        svc.Store.SaveSteward(steward);
        var record = Computer(agent: null);
        Assert.True(manager.InputLock.TryAcquire(record.ContainerID, "worker-1"));

        var refused = await Call("computer_restart", new { what = "computer" });

        Assert.False(refused.Succeeded);
        Assert.Contains("worker-1 is using this shared computer", refused.ResultText);
        Assert.DoesNotContain(docker.Requests, r => r.EndsWith("/stop"));
        Assert.False((await Call("computer_restart", new { what = "everything" })).Succeeded);
    }
}
