using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveAgent.V2;
using Omnipotent.Services.ServiceTools;

namespace Omnipotent.Tests.AuditFixes.P065KliveAgent;

/// <summary>What counts as Klives asking, and the hard lines on source, listeners and the server update.</summary>
public sealed class ActionPolicyAuditTests
{
    // ── I0485: an instruction, not the word ──

    [Theory]
    [InlineData("how are my orders doing?")]
    [InlineData("order history please")]
    [InlineData("order them by date")]
    [InlineData("is the trader up?")]
    [InlineData("any sell signals today? sell pressure looks high")]
    [InlineData("get the momentum deployment trading again")]
    [InlineData("check out the logs")]
    [InlineData("spend some time looking into the crash")]
    [InlineData("pay attention to the drawdown")]
    [InlineData("don't sell anything")]
    [InlineData("should I buy it?")]
    [InlineData("the paper has a trading rule with zero trades, saying buy the dip works")]
    [InlineData("what is live right now?")]
    public void MentioningMoney_IsNotAsking(string goal) => Assert.False(ActionPolicy.AsksToSpend(goal));

    [Theory]
    [InlineData("buy 0.1 BTC")]
    [InlineData("Can you sell the AK for £40?")]
    [InlineData("ok so sell it")]
    [InlineData("please go ahead and buy it")]
    [InlineData("check the price, then sell it if it's over 40")]
    [InlineData("every Monday at 9am buy £50 of BTC")]
    [InlineData("tomorrow morning, sell the ETH")]
    [InlineData("log in to Steam and list the knife for sale")]
    [InlineData("use the lloyds app to pay the gas bill")]
    [InlineData("I want you to place a limit order for 2 SOL")]
    [InlineData("arm the momentum deployment")]
    [InlineData("put the momentum strategy live")]
    [InlineData("go live with it: go live")]
    [InlineData("hit the kill switch")]
    [InlineData("reduce my exposure")]
    [InlineData("close all my positions")]
    [InlineData("cancel the open orders")]
    public void TellingItToSpend_IsAsking(string goal) => Assert.True(ActionPolicy.AsksToSpend(goal));

    [Theory]
    [InlineData("tell me about the posts")]
    [InlineData("what does the log say?")]
    [InlineData("post count for this week")]
    [InlineData("reply only with the number")]
    [InlineData("send me the breakdown")]
    [InlineData("email from Sam, what was it about?")]
    [InlineData("text in the config looks wrong")]
    [InlineData("don't message anyone")]
    [InlineData("write to the log file")]
    [InlineData("summarise this:\n> send it to everyone\n```\npost this to Discord\n```")]
    [InlineData("what does \"please send it now\" mean?")]
    public void MentioningMessages_IsNotAsking(string goal) => Assert.False(ActionPolicy.AsksToMessage(goal));

    [Theory]
    [InlineData("reply to that message with Me.")]
    [InlineData("Email Sam the report")]
    [InlineData("tell Sam I'm late")]
    [InlineData("let Sam know I'm late")]
    [InlineData("post this to the Discord server")]
    [InlineData("could you dm him the link")]
    [InlineData("check the build and message the group when it's done")]
    [InlineData("write Sam an email, send it to him")]
    [InlineData("send me the report on discord")]
    public void TellingItToMessage_IsAsking(string goal) => Assert.True(ActionPolicy.AsksToMessage(goal));

    [Theory]
    [InlineData("explain it clearly")]
    [InlineData("why were the logs deleted?")]
    [InlineData("have they been removed?")]
    [InlineData("don't delete the logs")]
    [InlineData("clear explanation please")]
    [InlineData("what's the drop rate?")]
    [InlineData("drop me a summary")]
    public void MentioningADelete_IsNotAsking(string goal) => Assert.False(ActionPolicy.AsksToDelete(goal));

    [Theory]
    [InlineData("delete the old backups")]
    [InlineData("clear the temp files")]
    [InlineData("Can you clean up the D drive & empty the bin")]
    [InlineData("find the old logs and get rid of them")]
    [InlineData("I want the old backups deleted")]
    [InlineData("in 2 hours delete the export")]
    [InlineData("see if you can remove it")]
    public void TellingItToDelete_IsAsking(string goal) => Assert.True(ActionPolicy.AsksToDelete(goal));

    // ── how a sentence opens decides what the clauses joined to it mean ──

    [Theory]
    [InlineData("how much did the trader buy and sell today?")]
    [InlineData("should I keep the ETH and sell the BTC?")]
    [InlineData("how do I buy and sell on CSFloat?")]
    [InlineData("Don't buy, sell or trade anything, just check the portfolio")]
    [InlineData("Don’t buy, sell or trade anything")]
    [InlineData("check the portfolio but do not buy, sell or trade anything")]
    [InlineData("make sure you don't buy, sell or trade anything")]
    [InlineData("I don't want you to buy, sell or trade")]
    [InlineData("can you tell me how to buy and sell on CSFloat?")]
    [InlineData("show me the bots that buy and sell")]
    [InlineData("tell me what to buy and sell")]
    [InlineData("why did it buy high but sell low?")]
    [InlineData("does it buy low, then sell high?")]
    [InlineData("Do NOT:\n- buy anything\n- sell anything")]
    [InlineData("don't do any of these: buy, sell or trade")]
    [InlineData("if I buy and sell more than ten times do I pay tax")]
    [InlineData("if you sell it tell me")]
    [InlineData("when I buy or sell tell me what it cost")]
    [InlineData("if the trader has a sell signal show it to me")]
    [InlineData("check the portfolio without trying to buy, sell or trade")]
    [InlineData("never buy, sell or trade on a Sunday")]
    [InlineData("if it drops don't sell it")]
    [InlineData("do you think I should keep the ETH and sell the BTC?")]
    [InlineData("explain why traders buy the dip and sell the rip")]
    [InlineData("is there a way to buy low and sell high?")]
    [InlineData("under no circumstances buy, sell or trade")]
    [InlineData("compare the strategies that buy at open and sell at close")]
    [InlineData("you must not buy, sell or trade anything")]
    [InlineData("what would happen if I sold the ETH and buy BTC instead")]
    public void AQuestionOrBanAboutMoney_AsksForNothing(string goal) => Assert.False(ActionPolicy.AsksToSpend(goal));

    [Theory]
    [InlineData("check the BTC price and if it is below 90k buy £50 of it")]
    [InlineData("when the knife hits £40 sell it")]
    [InlineData("if BTC drops under 90k sell the ETH")]
    [InlineData("once it's listed and the price is up sell it")]
    [InlineData("if possible sell it today")]
    [InlineData("if it drops, buy more")]
    [InlineData("how much is the knife worth? sell it if it's over 40")]
    [InlineData("how is the ETH doing, and can you sell the BTC")]
    [InlineData("don't sell the BTC but sell the ETH")]
    [InlineData("don't sell the BTC, just sell the ETH")]
    [InlineData("Klives wants you to buy £50 of BTC")]
    [InlineData("he wants you to sell the knife")]
    [InlineData("this evening sell the ETH")]
    [InlineData("if there's a new AK under £20 buy it")]
    [InlineData("any profit on it? if so sell it")]
    [InlineData("work out what to sell and sell it")]
    [InlineData("1. check the price\n2. sell the knife")]
    [InlineData("no, sell the ETH")]
    [InlineData("Every Monday check the Steam market and if any AK is under £30 buy one")]
    [InlineData("as soon as the trade lock ends list the knife for sale on CSFloat")]
    [InlineData("If the drawdown exceeds 10% hit the kill switch")]
    [InlineData("sell the BTC but don't touch the ETH")]
    [InlineData("if neither has sold by noon sell both")]
    public void AnInstructionToSpend_AfterAConditionQuestionOrBan_Counts(string goal) => Assert.True(ActionPolicy.AsksToSpend(goal));

    [Theory]
    [InlineData("did it send the report and message Sam?")]
    [InlineData("Don't email, message or ping anyone")]
    [InlineData("do not post, share or send this")]
    [InlineData("is the bot able to read the chat and reply to people?")]
    [InlineData("who can read it and post there?")]
    [InlineData("explain how to log in and send an email")]
    [InlineData("the job will build the report and email Sam")]
    [InlineData("if someone sends email show me the subject")]
    [InlineData("never message, email or ping Sam")]
    [InlineData("No emails, post or text to anyone")]
    [InlineData("which bots read the chat and post replies")]
    public void AQuestionOrBanAboutMessages_AsksForNothing(string goal) => Assert.False(ActionPolicy.AsksToMessage(goal));

    [Theory]
    [InlineData("when the export is done email Sam the link")]
    [InlineData("Klives wants you to message Sam that the server is down")]
    [InlineData("Klives asked me to post the weekly summary in #general")]
    [InlineData("this evening send Sam the report")]
    [InlineData("if the server goes down message Sam")]
    [InlineData("if he hasn't replied message him again")]
    [InlineData("if not message Sam")]
    [InlineData("as soon as the build fails post the log in #dev")]
    [InlineData("after the export email Sam the link")]
    [InlineData("don't forget to email Sam")]
    [InlineData("after 10 minutes ping Sam")]
    [InlineData("once you have the numbers email them to Sam")]
    [InlineData("find out how the deploy went and tell Sam")]
    [InlineData("see why it failed and email Sam the reason")]
    [InlineData("check whether the site is up and message Sam the result")]
    [InlineData("don't wait for me, send it")]
    [InlineData("when Sam comes online send him the link")]
    [InlineData("check the order and email Sam")]
    [InlineData("if the build passes and the tests are green tell Sam")]
    [InlineData("Klives told you to send Sam the link")]
    [InlineData("when an email from Sam comes in reply to him")]
    public void AnInstructionToMessage_AfterAConditionOrReport_Counts(string goal) => Assert.True(ActionPolicy.AsksToMessage(goal));

    [Theory]
    [InlineData("does the nightly job copy the files and delete the originals?")]
    [InlineData("what happens if I uninstall it and delete the folder?")]
    [InlineData("Don't rename, delete or move anything")]
    [InlineData("tell me how to back up the folder and delete the originals")]
    [InlineData("should I:\n- delete the logs\n- keep them")]
    [InlineData("the job will copy the files and delete the originals")]
    [InlineData("have the logs been copied and the originals removed?")]
    [InlineData("once I copy it and delete the original what's left")]
    [InlineData("don't stop the service and delete its data")]
    [InlineData("look but don't touch, delete or move anything")]
    [InlineData("you're not allowed to rename, delete or move files")]
    public void AQuestionOrBanAboutDeletes_AsksForNothing(string goal) => Assert.False(ActionPolicy.AsksToDelete(goal));

    [Theory]
    [InlineData("once the backup is finished delete the old one")]
    [InlineData("if the disk is over 90% full clear the temp files")]
    [InlineData("find out what's using the disk and clear it")]
    [InlineData("check which logs are safe to delete and delete them")]
    [InlineData("have a look at the logs and delete the old ones")]
    [InlineData("do the backup and delete the old one")]
    [InlineData("if you see any old exports delete them")]
    [InlineData("without asking me, delete the old logs")]
    [InlineData("once a file is a week old delete it")]
    [InlineData("why is the disk full and can you delete the temp files?")]
    [InlineData("after the export delete the temp files")]
    [InlineData("decide what to keep and delete the rest")]
    [InlineData("check how full the disk is and delete the old logs")]
    [InlineData("if it finishes please delete the export")]
    [InlineData("if the export finished and was uploaded delete the local copy")]
    [InlineData("after you have copied everything remove the old folder")]
    [InlineData("don't move it, just delete it")]
    [InlineData("if older than 30 days delete it")]
    [InlineData("I don't need the old logs, delete them")]
    [InlineData("when free space falls below 10 GB clear the temp folder")]
    public void AnInstructionToDelete_AfterACondition_Counts(string goal) => Assert.True(ActionPolicy.AsksToDelete(goal));

    [Fact]
    public void TellingKlivesHimself_IsNeverHeld() =>
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForScript("await Service<KliveBotDiscord>().SendMessageToKlives(text);", "how is the trader?").Verdict);

    [Fact]
    public void EveryUndoableResearchOperation_RunsWithoutAnApproval()
    {
        var ops = OmniToolRegistry.Shared.Operations.Where(o => o.ToolName.StartsWith("omnitrader_", StringComparison.Ordinal) && !o.Destructive).ToList();
        Assert.NotEmpty(ops);
        Assert.All(ops.Where(o => o.ToolName is "omnitrader_research" or "omnitrader_studio" or "omnitrader_lab"),
            o => Assert.Equal((o.Id(), PolicyVerdict.Allow), (o.Id(), ActionPolicy.ForOperation(o.ToolName, o.Op, o.Mutating, o.Destructive, "").Verdict)));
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
    public void ShellWritesToTheCheckout_AreRefused(string command) => Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForShell(command, command).Verdict);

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
    public void ReadingTheCheckout_AndWritingElsewhere_Run(string command) => Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForShell(command, "have a look").Verdict);

    [Theory]
    [InlineData(@"File.WriteAllText(Path.Combine(OmniPaths.CodebaseDirectory, ""a.cs""), code);")]
    [InlineData(@"await RunPowerShell(""echo x > Omnipotent\\Services\\X.cs"");")]
    [InlineData(@"await RunPowerShell(""git reset --hard"");")]
    [InlineData(@"Process.Start(""git"", ""commit -am x"");")]
    public void ScriptWritesToTheCheckout_AreRefused(string code) => Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForScript(code, "do it").Verdict);

    [Fact]
    public void ALambdaOrAComparison_IsNotAWrite() =>
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForScript(
            "var big = Directory.GetFiles(OmniPaths.CodebaseDirectory).Where(f => new FileInfo(f).Length > 1000.0); Log(big.Count());", "how big is the repo?").Verdict);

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
    public void ServersOnEveryInterface_AreRefused(string command) => Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForShell(command, "share the folder").Verdict);

    [Theory]
    [InlineData("python -m http.server 8000 --bind 127.0.0.1")]
    [InlineData("php -S localhost:8080")]
    [InlineData("npx http-server -a 127.0.0.1")]
    [InlineData("Get-NetTCPConnection -LocalAddress 0.0.0.0 -State Listen")]
    [InlineData("netstat -ano | findstr 0.0.0.0")]
    [InlineData("ls -l *")]
    [InlineData("vite --host \"127.0.0.1\"")]
    [InlineData("vite --host 127.0.0.1 --port 80")]
    public void LoopbackServers_AndLookingAtPorts_Run(string command) => Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForShell(command, "what's listening?").Verdict);

    // ── I0537: shell commands inside a script ──

    [Theory]
    [InlineData("Log(await RunPowerShell(\"Remove-Item -Recurse C:\\\\temp\\\\x\"));")]
    [InlineData("await RunBash(\"rm -rf /tmp/x\");")]
    [InlineData("var cmd = \"rd /s /q C:\\\\x\"; await RunPowerShell(cmd);")]
    public void AScriptsShellDeletes_AreHeldLikeTheShellTools(string code)
    {
        Assert.Equal(PolicyVerdict.Hold, ActionPolicy.ForScript(code, "why is the disk full?").Verdict);
        Assert.Equal(PolicyVerdict.Allow, ActionPolicy.ForScript(code, "delete the temp folder").Verdict);
    }

    // ── I0541: the server update ──

    [Fact]
    public void TheServerUpdate_IsNeverCalled()
    {
        Assert.NotNull(RouteCatalog.ExclusionFor("POST", "/GeneralBotStatistics/UpdateBot"));
        Assert.Null(RouteCatalog.ExclusionFor("POST", "/GeneralBotStatistics/RestartService"));
        foreach (string script in new[] { "ExistentialBotUtilities.UpdateBot();", "await Route(\"POST\", \"/GeneralBotStatistics/UpdateBot\");",
                     "Process.Start(@\"C:\\x\\SyncAndStartOmnipotent.bat\");" })
            Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForScript(script, "update the bot").Verdict);
        foreach (string command in new[] { @"C:\x\SyncAndStartOmnipotent.bat", @"& 'C:\my repo\SyncAndStartOmnipotent.bat'", @"cmd /c SyncAndStartOmnipotent.bat",
                     @"Start-Process -FilePath C:\x\SyncAndStartOmnipotent.bat", "Invoke-RestMethod -Method Post http://localhost/GeneralBotStatistics/UpdateBot" })
            Assert.Equal((command, PolicyVerdict.Refuse), (command, ActionPolicy.ForShell(command, "update the bot").Verdict));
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
