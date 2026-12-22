using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Logging;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveGames.Games;
using Omnipotent.Services.KliveGames.Games.Minecraft;
using Omnipotent.Services.KliveGames.Games.Terraria;
using Omnipotent.Services.KliveGames.Models;
using Omnipotent.Services.KliveGames.Runtime;
using KG = Omnipotent.Services.KliveGames.KliveGames;

namespace Omnipotent.Tests.AuditFixes.P069_KliveGames;

/// <summary>
/// Runs the real orchestrator against a Terraria provider whose install is a stand-in, so nothing is
/// downloaded and no game process is started.
/// </summary>
public sealed class KliveGamesInstallLifecycleTests : IDisposable
{
    private readonly List<string> _ids = new();

    [Fact]
    public async Task DeletingAnInstallingServer_StopsTheInstallAndLeavesNothingBehind()
    {
        var installing = new TaskCompletionSource();
        bool cancelled = false;
        var service = NewService(async (inst, ct) =>
        {
            installing.TrySetResult();
            try
            {
                while (true)
                {
                    Directory.CreateDirectory(inst.ServerDirectory);
                    File.WriteAllText(Path.Combine(inst.ServerDirectory, "part.bin"), "x");
                    await Task.Delay(20, ct);
                }
            }
            catch (OperationCanceledException) { cancelled = true; throw; }
        });
        var inst = await Deploy(service);
        await installing.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await service.DeleteAsync(inst.Id);
        await Task.Delay(200);

        Assert.True(cancelled);
        Assert.Null(service.GetInstance(inst.Id));
        Assert.False(Directory.Exists(DirOf(inst.Id)), "The deleted server's folder came back.");
    }

    [Fact]
    public async Task DeletingAPublicServerLateInItsInstall_NeverStartsIt()
    {
        var installing = new TaskCompletionSource();
        var ports = NewPorts();
        ports.RemoveDelay = TimeSpan.FromSeconds(2); // the router is slow, so the install ends while it is asked
        var service = NewService(async (_, ct) =>
        {
            // The end of a real install (unpacking, writing the config) ignores the token and returns normally.
            installing.TrySetResult();
            while (!ct.IsCancellationRequested) await Task.Delay(10);
            await Task.Delay(100);
        }, ports);
        int launches = 0;
        StandIn(service).Launch = inst => { Interlocked.Increment(ref launches); return Ping(inst); };
        var inst = await Deploy(service, isPublic: true, start: true);
        await installing.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await service.DeleteAsync(inst.Id);
        await Task.Delay(300);

        Assert.Equal(0, launches);
        Assert.Empty(Processes(service));
        Assert.Empty(ports.Open);
        Assert.False(Directory.Exists(DirOf(inst.Id)));
    }

    [Fact]
    public async Task DeletingAPublicServerThatJustStarted_KillsItAndClosesItsPort()
    {
        if (!OperatingSystem.IsWindows()) return;
        var ports = NewPorts();
        ports.EnsureGate = new TaskCompletionSource(); // the start's own port forward is still on its way to the router
        var service = NewService((_, _) => Task.CompletedTask, ports);
        StandIn(service).Launch = Ping;
        var inst = await Deploy(service, isPublic: true, start: true);
        await ports.EnsureCalled.Task.WaitAsync(TimeSpan.FromSeconds(20));
        using var game = Process.GetProcessById(((ManagedGameProcess)Processes(service)[inst.Id]!).Pid!.Value);

        await service.DeleteAsync(inst.Id);
        Assert.True(game.WaitForExit(5000), "The game process outlived its server.");
        Assert.Empty(Processes(service));
        Assert.False(Directory.Exists(DirOf(inst.Id)));

        int removals = ports.Removals;
        ports.EnsureGate.SetResult(); // only now does the late forward open the port
        for (int i = 0; i < 100 && ports.Removals == removals; i++) await Task.Delay(50);
        Assert.True(ports.Removals > removals, "The late forward was left open.");
        Assert.Empty(ports.Open);
    }

    [Fact]
    public async Task StopAndKill_LeaveAnInstallingServerInstalling()
    {
        var service = NewService((_, ct) => Task.Delay(Timeout.Infinite, ct));
        var inst = await Deploy(service);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.StopAsync(inst.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.KillAsync(inst.Id));

        Assert.Equal(GameServerStatus.Provisioning, inst.Status);
        await service.DeleteAsync(inst.Id);
    }

    [Fact]
    public async Task AnInstallInterruptedByARestart_IsRunAgain()
    {
        string id = NewId();
        string dir = Path.Combine(DirOf(id), "server");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(DirOf(id), "instance.json"), JsonConvert.SerializeObject(new GameServerInstance
        {
            Id = id, Name = "half", GameType = GameType.Terraria, Flavor = ServerFlavor.Vanilla, Version = "1.4.4.9",
            Port = 29123, ServerDirectory = dir, Status = GameServerStatus.Provisioning,
        }));
        var service = NewService((inst, _) => { inst.LaunchTarget = "installed.exe"; return Task.CompletedTask; });

        await (Task)typeof(KG).GetMethod("LoadAndReconcileInstancesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(service, null)!;

        var loaded = service.GetInstance(id)!;
        for (int i = 0; i < 100 && loaded.Status == GameServerStatus.Provisioning; i++) await Task.Delay(50);
        Assert.Equal(GameServerStatus.Stopped, loaded.Status);
        Assert.Equal("installed.exe", loaded.LaunchTarget);
        await service.DeleteAsync(id);
    }

    [Fact]
    public async Task ChangingThePortOfARunningServer_IsRefusedAndKeepsThePort()
    {
        var service = NewService((_, _) => Task.CompletedTask);
        var inst = Existing(service, GameServerStatus.Running);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ApplyConfigAsync(inst.Id, new() { ["port"] = (inst.Port + 7).ToString() }));

        Assert.Equal(29200, inst.Port);
    }

    [Fact]
    public async Task APlayerActionThatCannotBeSent_FailsAndIsNotRecorded()
    {
        var service = NewService((_, _) => Task.CompletedTask);
        var inst = Existing(service, GameServerStatus.Running);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SendPlayerActionAsync(inst.Id, "kick", "Bob"));

        Assert.Contains("was not sent", error.Message);
        var activity = (ServerActivityLog)Field(typeof(KG), "_activity").GetValue(service)!;
        Assert.Empty(activity.Recent(inst.Id, 10));
    }

    [Fact]
    public async Task AServerWithNothingInstalled_IsNotLaunched()
    {
        var inst = new GameServerInstance { Id = "x", Version = "1.21.4", LaunchTarget = "" };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MinecraftProvider(_ => Task.CompletedTask).BuildLaunchSpecAsync(inst, CancellationToken.None));
    }

    [Fact]
    public void AJavaRuntime_IsOnlyUsedOnceItsMarkerIsWritten()
    {
        string root = Directory.CreateTempSubdirectory("p069-jre").FullName;
        try
        {
            string home = Path.Combine(root, "jdk-21-jre");
            Directory.CreateDirectory(Path.Combine(home, "bin"));
            Directory.CreateDirectory(Path.Combine(home, "lib"));
            string java = Path.Combine(home, "bin", "java.exe");
            File.WriteAllText(java, "");

            Assert.Null(JavaProvisioner.FindCompleteJavaExe(root));
            Assert.False(JavaProvisioner.IsWholeRuntime(java));

            File.WriteAllText(Path.Combine(home, "lib", "modules"), "");
            Assert.True(JavaProvisioner.IsWholeRuntime(java));
            File.WriteAllText(Path.Combine(root, ".klivegames-complete"), "");
            Assert.Equal(java, JavaProvisioner.FindCompleteJavaExe(root));
        }
        finally { Directory.Delete(root, true); }
    }

    public void Dispose()
    {
        foreach (string id in _ids)
            try { Directory.Delete(DirOf(id), true); } catch { }
    }

    // ------------------------------------------------------------------ harness

    private static string DirOf(string id) => OmniPaths.GetPath(Path.Combine(OmniPaths.GlobalPaths.KliveGamesInstancesDirectory, id));

    private string NewId()
    {
        string id = Guid.NewGuid().ToString("N")[..8];
        _ids.Add(id);
        return id;
    }

    private async Task<GameServerInstance> Deploy(KG service, bool isPublic = false, bool start = false)
    {
        var inst = await service.CreateServerAsync(new KG.CreateServerRequest
        {
            Name = "test", GameType = GameType.Terraria, Flavor = ServerFlavor.Vanilla, Version = "1.4.4.9", Port = 29000,
            Public = isPublic, StartAfterCreate = start,
        });
        _ids.Add(inst.Id);
        return inst;
    }

    private GameServerInstance Existing(KG service, GameServerStatus status)
    {
        var inst = new GameServerInstance
        {
            Id = NewId(), Name = "test", GameType = GameType.Terraria, Flavor = ServerFlavor.Vanilla, Version = "1.4.4.9",
            Port = 29200, Status = status, ServerDirectory = Path.Combine(Path.GetTempPath(), "p069-unused"),
        };
        ((IDictionary)Field(typeof(KG), "_instances").GetValue(service)!)[inst.Id] = inst;
        return inst;
    }

    private static FieldInfo Field(Type type, string name) => type.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static IDictionary Processes(KG service) => (IDictionary)Field(typeof(KG), "_processes").GetValue(service)!;

    private static InstallStandIn StandIn(KG service) => (InstallStandIn)(object)service.Providers.Get(GameType.Terraria);

    private static LaunchSpec Ping(GameServerInstance inst)
    {
        var spec = new LaunchSpec { Executable = "ping.exe", WorkingDirectory = inst.ServerDirectory };
        spec.Arguments.AddRange(new[] { "-n", "60", "127.0.0.1" });
        return spec;
    }

    /// <summary>Services are looked up by full type name, so the stand-in needs the real one's.</summary>
    private static PortsStandIn NewPorts()
    {
        var type = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("P069Ports"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("m")
            .DefineType("Omnipotent.Services.PortForwardManager.PortForwardManager", TypeAttributes.Public, typeof(PortsStandIn));
        type.DefineDefaultConstructor(MethodAttributes.Public);
        var ports = (PortsStandIn)Activator.CreateInstance(type.CreateType()!)!;
        Field(typeof(OmniService), "ServiceActive").SetValue(ports, true);
        return ports;
    }

    /// <summary>A router with nothing behind it: remembers which ports are open.</summary>
    public class PortsStandIn : OmniService
    {
        public readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> Open = new();
        public readonly TaskCompletionSource EnsureCalled = new();
        public TaskCompletionSource? EnsureGate;
        public TimeSpan RemoveDelay;
        public int Removals;

        public Task<bool> IsUpnpAvailable() => Task.FromResult(true);

        public async Task<bool> EnsurePortForwarded(int publicPort, int privatePort, string protocol, string description)
        {
            EnsureCalled.TrySetResult();
            if (EnsureGate != null) await EnsureGate.Task;
            return Open.TryAdd(publicPort, true);
        }

        public async Task<bool> RemovePortForward(int publicPort, string protocol)
        {
            await Task.Delay(RemoveDelay);
            Open.TryRemove(publicPort, out _);
            Interlocked.Increment(ref Removals);
            return true;
        }
    }

    private static KG NewService(Func<GameServerInstance, CancellationToken, Task> install, OmniService? ports = null)
    {
        // Only the two services the orchestrator needs here: a logger that just queues, and the file writer.
        var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
        var logger = new OmniLogging();
        Field(typeof(OmniService), "ServiceActive").SetValue(logger, true);
        Field(typeof(OmniServiceManager), "logger").SetValue(manager, logger);
        var files = new DataUtil();
        files.ReplaceDataManager(manager);
        manager.fileHandlerService = files;
        manager.activeServices = new List<OmniService>();
        if (ports != null) manager.activeServices.Add(ports);
        files.ServiceStart();

        var providers = new GameProviderRegistry(_ => Task.CompletedTask);
        var provider = DispatchProxy.Create<IGameProvider, InstallStandIn>();
        ((InstallStandIn)(object)provider).Install = install;
        ((IDictionary)Field(typeof(GameProviderRegistry), "_providers").GetValue(providers)!)[GameType.Terraria] = provider;

        var service = new KG();
        service.ReplaceDataManager(manager);
        Field(typeof(KG), "_providers").SetValue(service, providers);
        return service;
    }

    /// <summary>The Terraria provider with its download, and optionally its program, replaced.</summary>
    public class InstallStandIn : DispatchProxy
    {
        private readonly TerrariaProvider _real = new(_ => Task.CompletedTask);
        public Func<GameServerInstance, CancellationToken, Task> Install = null!;
        public Func<GameServerInstance, LaunchSpec>? Launch;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => method!.Name == nameof(IGameProvider.PrepareServerAsync) ? Install((GameServerInstance)args![0]!, (CancellationToken)args[2]!)
                : method.Name == nameof(IGameProvider.BuildLaunchSpecAsync) && Launch != null ? Task.FromResult(Launch((GameServerInstance)args![0]!))
                : method.Invoke(_real, args);
    }
}
