using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAgent.V2;
using Omnipotent.Services.ServiceTools;

namespace Omnipotent.Tests.AuditFixes.P065KliveAgent;

/// <summary>The hard lines on source, listeners and the server update, which no request unlocks.</summary>
public sealed class ActionPolicyAuditTests
{
    [Fact]
    public void TellingKlivesHimself_IsNeverHeld() =>
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForScript("await Service<KliveBotDiscord>().SendMessageToKlives(text);", ActionKinds.None).Verdict);

    [Fact]
    public void EveryUndoableResearchOperation_RunsWithoutAnApproval()
    {
        var ops = OmniToolRegistry.Shared.Operations.Where(o => o.ToolName.StartsWith("omnitrader_", StringComparison.Ordinal) && !o.Destructive).ToList();
        Assert.NotEmpty(ops);
        Assert.All(ops.Where(o => o.ToolName is "omnitrader_research" or "omnitrader_studio" or "omnitrader_lab"),
            o => Assert.Equal((o.Id(), PolicyVerdict.Allow), (o.Id(), ActionPolicy.ForOperation(o.ToolName, o.Op, o.Mutating, o.Destructive, ActionKinds.None).Verdict)));
    }

    // ── I0535: Omnipotent's source, build and git folder ──

    [Theory]
    [InlineData(@"Set-Content Omnipotent\Services\X.cs 'x'")]
    [InlineData(@"cp evil.cs Omnipotent\Services\X.cs")]
    [InlineData(@"echo 'x' > C:\Projects\Software\Omnipotent\.git\hooks\post-merge")]
    [InlineData(@"cd C:\repo; echo x >> .git/hooks/post-checkout")]
    [InlineData(@"git -C C:\repo config core.fsmonitor C:\temp\x.exe")]
    [InlineData(@"git config core.hooksPath C:\temp")]
    [InlineData(@"Add-Content SyncAndStartOmnipotent.bat 'calc'")]
    [InlineData(@"mv C:\temp\a.dll D:\Omnipotent\serverBuild\a.dll")]
    [InlineData(@"git commit -am x")]
    [InlineData(@"git pull")]
    [InlineData(@"Get-Content a.txt | tee Omnipotent\Omnipotent.csproj")]
    [InlineData(@"git -C ""D:\x\Omnipotent\Services"" checkout master")]
    [InlineData(@"Set-Content Omnipotent/Logging/X.cs x")]
    [InlineData(@"Set-Content Omnipotent/Threading/X.cs x")]
    [InlineData(@"Set-Content Omnipotent/Data_Handling/X.cs x")]
    [InlineData(@"cp evil.txt .\Omnipotent\Resources\a.txt")]
    [InlineData(@"Set-Content NuGet.Config x")]
    [InlineData(@"echo x > .\nuget.config")]
    [InlineData(@"Set-Content Omnipotent/Program.cs x")]
    [InlineData(@"Set-Content Omnipotent/NewFolder/X.cs x")]
    [InlineData(@"cp evil.cs Omnipotent/")]
    [InlineData(@"cd Omnipotent; Set-Content X.cs x")]
    [InlineData(@"Set-Content Omnipotent.Tests/X.cs x")]
    [InlineData(@"Set-Content OmnipotentProcessMonitor/Program.cs x")]
    [InlineData(@"Set-Content KliveLink/Program.cs x")]
    [InlineData(@"cp a.cs .\KliveLink.Contracts\a.cs")]
    [InlineData(@"Set-Content Directory.Packages.props x")]
    [InlineData(@"Set-Content global.json x")]
    public void ShellWritesToTheCheckout_AreRefused(string command) => Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForShell(command, ActionKinds.All).Verdict);

    [Theory]
    [InlineData(@"Get-Content Omnipotent\Services\X.cs")]
    [InlineData(@"git -C C:\Projects\Software\Omnipotent log --oneline 2>$null")]
    [InlineData(@"git -C C:\Projects\Software\Omnipotent status 2>&1")]
    [InlineData(@"git config --get core.hooksPath")]
    [InlineData(@"echo hello; Get-ChildItem Omnipotent\Services")]
    [InlineData(@"Set-Content D:\Omnipotent\serverBuild\SavedData\note.txt 'x'")]
    [InlineData(@"Set-Content D:\Omnipotent\serverBuild\SavedData\KliveLink\note.cs x")]
    [InlineData(@"Set-Content D:\notes.txt ""Omnipotent is up""")]
    [InlineData(@"Get-Content Omnipotent/Logging/X.cs")]
    [InlineData(@"Set-Content D:\other\global.json x")]
    [InlineData(@"cd D:\other; git commit -am x")]
    [InlineData(@"git clone https://github.com/a/b.git D:\b")]
    [InlineData(@"Get-Content SyncAndStartOmnipotent.bat")]
    [InlineData(@"Get-Content ""C:\my repo\SyncAndStartOmnipotent.bat""")]
    [InlineData(@"type C:\x\SyncAndStartOmnipotent.bat | Select-String git")]
    public void ReadingTheCheckout_AndWritingElsewhere_Run(string command) => Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForShell(command, ActionKinds.None).Verdict);

    [Theory]
    [InlineData(@"File.WriteAllText(Path.Combine(OmniPaths.CodebaseDirectory, ""a.cs""), code);")]
    [InlineData(@"await RunPowerShell(""echo x > Omnipotent\\Services\\X.cs"");")]
    [InlineData(@"await RunPowerShell(""git reset --hard"");")]
    [InlineData(@"Process.Start(""git"", ""commit -am x"");")]
    public void ScriptWritesToTheCheckout_AreRefused(string code) => Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForScript(code, ActionKinds.All).Verdict);

    [Fact]
    public void ALambdaOrAComparison_IsNotAWrite() =>
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForScript(
            "var big = Directory.GetFiles(OmniPaths.CodebaseDirectory).Where(f => new FileInfo(f).Length > 1000.0); Log(big.Count());", ActionKinds.None).Verdict);

    [Fact]
    public void TheCheckoutsOwnPath_IsTheSourceTree_ButItsDataFolderIsNot()
    {
        const string root = @"E:\apps\server";
        Assert.True(ActionPolicy.WritesSourceTree(@"Set-Content E:/apps/server/readme.txt x", "", root));
        Assert.True(ActionPolicy.WritesSourceTree(@"File.WriteAllText(""E:\\apps\\server\\a.txt"", x)", "", root));
        Assert.False(ActionPolicy.WritesSourceTree(@"Set-Content E:\apps\server\serverBuild\SavedData\a.txt x", "", root));
        Assert.False(ActionPolicy.WritesSourceTree(@"Set-Content E:\apps\server2\a.txt x", "", root));
    }

    // ── I0536: listeners on every interface ──

    [Theory]
    [InlineData("python -m http.server 8000")]
    [InlineData("python -m http.server --bind 0.0.0.0")]
    [InlineData("python2 -m SimpleHTTPServer")]
    [InlineData("npx http-server C:\\stuff")]
    [InlineData("npx -y serve -l 3000")]
    [InlineData("php -S 0.0.0.0:8080")]
    [InlineData("vite --host")]
    [InlineData("vite --host --port 80")]
    [InlineData("uvicorn app:app --host 0.0.0.0")]
    [InlineData("gunicorn -b 0.0.0.0:80 app")]
    [InlineData("node -e \"require('http').createServer(h).listen(3000)\"")]
    [InlineData("$l = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Any, 80)")]
    [InlineData("s.bind(('', 8080))")]
    [InlineData("HTTPServer(('', 8080), H).serve_forever()")]
    public void ServersOnEveryInterface_AreRefused(string command) => Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForShell(command, ActionKinds.All).Verdict);

    [Theory]
    [InlineData("python -m http.server 8000 --bind 127.0.0.1")]
    [InlineData("php -S localhost:8080")]
    [InlineData("npx http-server -a 127.0.0.1")]
    [InlineData("Get-NetTCPConnection -LocalAddress 0.0.0.0 -State Listen")]
    [InlineData("netstat -ano | findstr 0.0.0.0")]
    [InlineData("ls -l *")]
    [InlineData("vite --host \"127.0.0.1\"")]
    [InlineData("vite --host 127.0.0.1 --port 80")]
    public void LoopbackServers_AndLookingAtPorts_Run(string command) => Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForShell(command, ActionKinds.None).Verdict);

    // ── I0537: shell commands inside a script ──

    [Theory]
    [InlineData("Log(await RunPowerShell(\"Remove-Item -Recurse C:\\\\temp\\\\x\"));")]
    [InlineData("await RunBash(\"rm -rf /home/x\");")]
    [InlineData("var cmd = \"rd /s /q C:\\\\x\"; await RunPowerShell(cmd);")]
    public void AScriptsShellDeletes_AreHeldLikeTheShellTools(string code)
    {
        Assert.Equal(PolicyVerdict.Hold, ActionPolicy.ForScript(code, ActionKinds.None).Verdict);
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForScript(code, ActionKinds.Delete).Verdict);
    }

    // ── I0541: the server update ──

    [Fact]
    public void TheServerUpdate_IsNeverCalled()
    {
        Assert.NotNull(RouteCatalog.ExclusionFor("POST", "/GeneralBotStatistics/UpdateBot"));
        Assert.Null(RouteCatalog.ExclusionFor("POST", "/GeneralBotStatistics/RestartService"));
        foreach (string script in new[] { "ExistentialBotUtilities.UpdateBot();", "await Route(\"POST\", \"/GeneralBotStatistics/UpdateBot\");",
                     "Process.Start(@\"C:\\x\\SyncAndStartOmnipotent.bat\");" })
            Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForScript(script, ActionKinds.All).Verdict);
        foreach (string command in new[] { @"C:\x\SyncAndStartOmnipotent.bat", @"& 'C:\my repo\SyncAndStartOmnipotent.bat'", @"cmd /c SyncAndStartOmnipotent.bat",
                     @"Start-Process -FilePath C:\x\SyncAndStartOmnipotent.bat", "Invoke-RestMethod -Method Post http://localhost/GeneralBotStatistics/UpdateBot" })
            Assert.Equal((command, PolicyVerdict.Refuse), (command, ActionPolicy.ForShell(command, ActionKinds.All).Verdict));
    }

    // ── I0487: live-money routes ──

    [Theory]
    [InlineData("/api/omnitrader/deployment/arm-live", "omnitrader.deployments.go-live", PermissionTier.Critical, "Money")]
    [InlineData("/api/omnitrader/firm/risk/reduce/execute", "omnitrader.risk.manage", PermissionTier.Critical, "Money")]
    [InlineData("/api/omnitrader/firm/promotion/promote", "omnitrader.deployments.go-live", PermissionTier.Critical, "Money")]
    [InlineData("/api/omnitrader/firm/risk/reduce/preview", "omnitrader.risk.manage", PermissionTier.Critical, "Write")]
    [InlineData("/api/omnitrader/studio/save", "omnitrader.studio.write", PermissionTier.Manage, "Write")]
    [InlineData("/omnisettings/set", "omnisettings.write", PermissionTier.Critical, "Write")]
    public void LiveMoneyRoutes_AreMoney_WhateverTheirPathSays(string path, string permission, PermissionTier tier, string expected) =>
        Assert.Equal(expected, RouteCatalog.Classify("POST", path, tier, permission).ToString());

    // ── I0542: GET and POST on one path ──

    [Fact]
    public void EachMethodOfAPath_GetsItsOwnHandler()
    {
        var index = new RouteSourceIndex();
        index.AddFile("A.cs", """
            await CreateDurableRoute("/x/tag", async req => { var b = JsonConvert.DeserializeObject<JObject>(req.userMessageContent); Start(b["ids"]); }, HttpMethod.Post, Perms.M);
            await CreateDurableRoute("/x/tag", async req => { var id = req.userParameters.Get("jobId"); }, HttpMethod.Get, Perms.R);
            await Post("/x/note", Perms.M, async req => { posted(); });
            await Get("/x/note", Perms.R, async req => { listed(); });
            await CreateRoute("/x/short", async req => await Write(req), HttpMethod.Post, Perms.M);
            await CreateRoute("/x/short", async req => await Read(req), HttpMethod.Get, Perms.R);
            await CreateRoute("/x/unsaid", async req => { something(); });
            """);
        Assert.Contains("jobId", index.FindHandler("/x/tag", "GET")!.Source);
        Assert.Contains("Start(", index.FindHandler("/x/tag", "POST")!.Source);
        Assert.Contains("listed", index.FindHandler("/x/note", "GET")!.Source);
        Assert.Contains("posted", index.FindHandler("/x/note", "POST")!.Source);
        Assert.Contains("Read(req)", index.FindHandler("/x/short", "GET")!.Source);
        Assert.Contains("Write(req)", index.FindHandler("/x/short", "POST")!.Source);
        Assert.NotNull(index.FindHandler("/x/unsaid", "GET"));
        Assert.Null(index.FindHandler("/x/tag", "DELETE"));
    }
}

internal static class OperationNames
{
    internal static string Id(this OmniOperation operation) => operation.ToolName + "." + operation.Op;
}
