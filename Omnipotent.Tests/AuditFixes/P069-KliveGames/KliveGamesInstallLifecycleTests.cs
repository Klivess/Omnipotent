using System.Collections;
using System.Reflection;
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

    private async Task<GameServerInstance> Deploy(KG service)
    {
        var inst = await service.CreateServerAsync(new KG.CreateServerRequest
        {
            Name = "test", GameType = GameType.Terraria, Flavor = ServerFlavor.Vanilla, Version = "1.4.4.9", Port = 29000, StartAfterCreate = false,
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

    private static KG NewService(Func<GameServerInstance, CancellationToken, Task> install)
    {
        // Only the two services the orchestrator needs here: a logger that just queues, and the file writer.
        var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
        var logger = new OmniLogging();
        Field(typeof(OmniService), "ServiceActive").SetValue(logger, true);
        Field(typeof(OmniServiceManager), "logger").SetValue(manager, logger);
        var files = new DataUtil();
        files.ReplaceDataManager(manager);
        manager.fileHandlerService = files;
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

    /// <summary>The Terraria provider with its download replaced.</summary>
    public class InstallStandIn : DispatchProxy
    {
        private readonly TerrariaProvider _real = new(_ => Task.CompletedTask);
        public Func<GameServerInstance, CancellationToken, Task> Install = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
            => method!.Name == nameof(IGameProvider.PrepareServerAsync)
                ? Install((GameServerInstance)args![0]!, (CancellationToken)args[2]!)
                : method.Invoke(_real, args);
    }
}
