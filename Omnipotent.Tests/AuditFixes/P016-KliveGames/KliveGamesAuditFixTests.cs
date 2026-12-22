using Omnipotent.Services.KliveGames.Games.Minecraft;
using Omnipotent.Services.KliveGames.Models;
using Omnipotent.Services.KliveGames.Runtime;

namespace Omnipotent.Tests.AuditFixes.P016_KliveGames;

/// <summary>JVM args that run host code, backup ids that leave the backups folder, and the storage reading after file changes.</summary>
public sealed class KliveGamesAuditFixTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kg-audit-" + Guid.NewGuid().ToString("N"));

    public KliveGamesAuditFixTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Theory]
    [InlineData("-XX:OnOutOfMemoryError=calc")]
    [InlineData("\"-XX:OnOutOfMemoryError=cmd /c whoami\"")]
    [InlineData("-XX:OnError=calc")]
    [InlineData("-javaagent:\\\\host\\share\\x.jar")]
    [InlineData("-agentpath:\\\\host\\share\\x.dll")]
    [InlineData("-agentlib:jdwp=transport=dt_socket")]
    [InlineData("@C:\\args.txt")]
    [InlineData("-XX:Flags=x")]
    [InlineData("-XX:VMOptionsFile=x")]
    [InlineData("-Xmx16m")]
    [InlineData("-Xms16m")]
    [InlineData("-Dcom.sun.management.jmxremote.port=9010")]
    [InlineData("-Djava.rmi.server.codebase=http://x/")]
    [InlineData("-Dlog4j2.configurationFile=https://x/l.xml")]
    [InlineData("-Dfabric.addMods=\\\\host\\share\\mod.jar")]
    [InlineData("-Dfoo=C:\\Windows")]
    [InlineData("-Dfoo=../../x.jar")]
    [InlineData("-Xbootclasspath/a:x.jar")]
    [InlineData("-cp x.jar")]
    [InlineData("nogui")]
    [InlineData("-Dfabric.addMods=mods;//host/share/evil.jar")]
    [InlineData("-Dfabric.addMods=mods;C:/x/evil.jar")]
    [InlineData("-Dfabric.addMods=@//host/share/list.txt")]
    [InlineData("-Dloader.addMods=mods/x.jar")]
    [InlineData("-Dfml.coreMods.load=x.Y")]
    [InlineData("-Djna.library.path=lib")]
    [InlineData("-Dpaper.x=//host/share")]
    [InlineData("-Duser.timezone=../x")]
    [InlineData("-Dusing.aikars.flags=https://elsewhere")]
    [InlineData("-XX:MaxHeapSize=64g")]
    [InlineData("-XX:InitialHeapSize=64g")]
    [InlineData("-XX:MinHeapSize=64g")]
    [InlineData("-XX:+AggressiveHeap")]
    [InlineData("-Dlog4j.configurationFile=https://x/l.xml")]
    [InlineData("-Dlog4j.configurationFile=//host/l.xml")]
    [InlineData("-Dlog4j.configurationFile=C:/l.xml")]
    [InlineData("-Dlog4j.configurationFile=C:l.xml")]
    [InlineData("-Dlog4j.configurationFile=../l.xml")]
    [InlineData("-Dlog4j.configurationFile=a.xml,https://x/l.xml")]
    public void Validate_RefusesArgumentsThatRunHostCode(string raw)
        => Assert.Throws<ArgumentException>(() => JvmArgsPolicy.Validate(raw));

    [Theory]
    [InlineData("")]
    [InlineData("-XX:+UseG1GC -XX:MaxGCPauseMillis=200 -XX:G1HeapRegionSize=8M -Dusing.aikars.flags=https://mcflags.emc.gs -Daikars.new.flags=true")]
    [InlineData("-Dfile.encoding=UTF-8 -Dlog4j2.formatMsgNoLookups=true -Djava.net.preferIPv4Stack=true")]
    [InlineData("-Dlog4j.configurationFile=log4j2_112-116.xml")]
    [InlineData("-Dlog4j2.configurationFile=config/log4j2.xml -Dfml.readTimeout=180 -Duser.timezone=Europe/London -DPaper.IgnoreJavaVersion=true -Dterminal.jline=false")]
    [InlineData("-Xss4M --add-opens=java.base/java.lang=ALL-UNNAMED --enable-preview")]
    public void Validate_AcceptsTuningFlags(string raw) => JvmArgsPolicy.Validate(raw);

    [Fact]
    public void Launch_RefusesAJavaCommandThatRunsAProgram_ButNotTheProvidersOwnArgFile()
    {
        var bad = new ManagedGameProcess(new LaunchSpec
        {
            Executable = Path.Combine(_dir, "java.exe"),
            Arguments = { "-Xmx1024M", "-XX:OnOutOfMemoryError=calc", "-jar", "server.jar", "nogui" },
            WorkingDirectory = _dir,
        });
        var ex = Assert.Throws<InvalidOperationException>(() => bad.StartAsync(CancellationToken.None).GetAwaiter().GetResult());
        Assert.Contains("OnOutOfMemoryError", ex.Message);

        Assert.Null(JvmArgsPolicy.HostCodeRisk("@" + Path.Combine(_dir, "libraries", "win_args.txt").Replace('\\', '/'), _dir));
        Assert.NotNull(JvmArgsPolicy.HostCodeRisk("@C:/elsewhere/args.txt", _dir));
        Assert.Null(JvmArgsPolicy.HostCodeRisk("-Dusing.aikars.flags=https://mcflags.emc.gs", _dir));
    }

    /// <summary>The command MinecraftProvider builds: its memory flags, the saved args, then its own jar.</summary>
    private string? LaunchRiskOf(string saved, params string[] entry)
    {
        var args = new List<string> { "-Xmx1024M", "-Xms1024M" };
        args.AddRange(JvmArgsPolicy.Split(saved));
        args.AddRange(entry.Length > 0 ? entry : new[] { "-jar", "server.jar" });
        args.Add("nogui");
        return JvmArgsPolicy.LaunchRisk(args, _dir);
    }

    [Theory]
    [InlineData("-jar //host/share/x.jar")]
    [InlineData("-jar inside.jar")]
    [InlineData("-cp C:/x Main")]
    [InlineData("-cp C:/x")]
    [InlineData("-classpath C:/x Main")]
    [InlineData("--class-path=C:/x Main")]
    [InlineData("--class-path C:/x Main")]
    [InlineData("-p //host/m -m x/y.Main")]
    [InlineData("--module-path=//host/m")]
    [InlineData("--upgrade-module-path=//host/m")]
    [InlineData("--patch-module java.base=//host/x.jar")]
    [InlineData("--patch-module=java.base=//host/x.jar")]
    [InlineData("--source 17 Evil.java")]
    [InlineData("Main")]
    [InlineData("--add-opens java.base/java.lang=ALL-UNNAMED Main")]
    [InlineData("@args.txt")]
    [InlineData("@//host/share/user_jvm_args.txt")]
    [InlineData("--add-opens @args.txt")]
    [InlineData("-Dfabric.addMods=mods;//host/share/evil.jar")]
    [InlineData("-Dfabric.addMods=mods;C:/x/evil.jar")]
    [InlineData("-Dfabric.addMods=@//host/share/list.txt")]
    [InlineData("-Dloader.addMods=x.jar")]
    [InlineData("-Djava.library.path=lib;//host/share")]
    [InlineData("-Djna.library.path=\\\\host\\share")]
    [InlineData("-Djava.ext.dirs=C:/x")]
    [InlineData("-Djava.io.tmpdir=//host/share")]
    [InlineData("-Djava.system.class.loader=x.Y")]
    [InlineData("-Dcom.sun.management.jmxremote.port=9010")]
    [InlineData("-Dfoo=mods/../../x.jar")]
    [InlineData("-XX:SharedArchiveFile=//host/x.jsa")]
    [InlineData("-Dlog4j.configurationFile=https://x/l.xml")]
    [InlineData("-Dlog4j2.configurationFile=//host/l.xml")]
    public void Launch_RefusesSavedArgsThatRunOtherCode(string saved) => Assert.NotNull(LaunchRiskOf(saved));

    [Theory]
    [InlineData("")]
    [InlineData("-Dlog4j.configurationFile=log4j2_112-116.xml")]
    [InlineData("-Dlog4j.configurationFile=log4j2_17-111.xml -Dfml.readTimeout=180 -Dfml.queryResult=confirm")]
    [InlineData("--add-opens java.base/java.lang=ALL-UNNAMED --add-modules=jdk.incubator.vector")]
    [InlineData("-Xmx4G -XX:+UseZGC -server -Dusing.aikars.flags=https://mcflags.emc.gs")]
    [InlineData("-Djava.io.tmpdir=D:/tmp -Djava.security.egd=file:/dev/urandom -Djava.library.path=natives")]
    [InlineData("-Dminecraft.api.auth.host=https://auth.example")]
    [InlineData("@user_jvm_args.txt")]
    public void Launch_StillStartsOrdinarySavedArgs(string saved)
    {
        Assert.Null(LaunchRiskOf(saved));
        Assert.Null(LaunchRiskOf(saved, "@" + Path.Combine(_dir, "libraries", "win_args.txt").Replace('\\', '/')));
    }

    [Fact]
    public void Launch_RefusesAJarOutsideTheServerFolder_OrNone()
    {
        Assert.Null(LaunchRiskOf("-Dfoo=" + Path.Combine(_dir, "x.txt")));
        Assert.NotNull(LaunchRiskOf("", "-jar", "../x.jar"));
        Assert.NotNull(LaunchRiskOf("", "-jar", "C:/elsewhere/server.jar"));
        Assert.NotNull(JvmArgsPolicy.LaunchRisk(new[] { "-Xmx1024M" }, _dir));
    }

    [Theory]
    [InlineData("C:\\Users")]
    [InlineData("..\\..\\SavedData")]
    [InlineData("../x")]
    [InlineData("")]
    public void Backups_RefuseAServerIdOutsideTheBackupsFolder(string id)
    {
        var backups = new BackupManager(Path.Combine(_dir, "backups"));
        Assert.Throws<UnauthorizedAccessException>(() => backups.List(id));
        Assert.Throws<UnauthorizedAccessException>(() => backups.ResolveBackupPath(id, "keys.zip"));
        Assert.False(Directory.Exists(Path.Combine(_dir, "x")));
    }

    [Fact]
    public void Backups_StillServeAnOrdinaryServerId()
    {
        var backups = new BackupManager(Path.Combine(_dir, "backups"));
        Assert.Empty(backups.List("a1b2c3d4"));
        Assert.StartsWith(Path.Combine(_dir, "backups"), backups.BackupDirectory("a1b2c3d4"));
    }

    [Fact]
    public async Task Storage_IsMeasuredAgainAfterAFileChange()
    {
        string server = Path.Combine(_dir, "srv");
        string backupDir = Path.Combine(_dir, "bk");
        Directory.CreateDirectory(server);
        Directory.CreateDirectory(backupDir);
        var meter = new StorageMeter();
        var servers = new[] { ("s1", server, backupDir) };

        await meter.RefreshDueAsync(servers, CancellationToken.None);
        Assert.Equal(0, meter.Get("s1")!.ServerBytes);

        File.WriteAllBytes(Path.Combine(server, "big.jar"), new byte[4096]);
        await meter.RefreshDueAsync(servers, CancellationToken.None);
        Assert.Equal(0, meter.Get("s1")!.ServerBytes); // fresh reading, nothing asked for

        StorageMeter.FolderChanged(server + Path.DirectorySeparatorChar);
        await Task.Delay(TimeSpan.FromSeconds(5.5));
        await meter.RefreshDueAsync(servers, CancellationToken.None);
        Assert.Equal(4096, meter.Get("s1")!.ServerBytes);
    }
}
