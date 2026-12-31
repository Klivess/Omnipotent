using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.CS2ArbitrageBot.CSFloat;
using Omnipotent.Services.CS2ArbitrageBot.Engine;
using Omnipotent.Services.CS2ArbitrageBot.Steam;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.V2;
using System.Reflection;
using System.Text;
using static Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs.Scanalytics;
using Bot = Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBot;

namespace Omnipotent.Tests.CS2ArbitrageBot;

/// <summary>
/// The Steam identity secret (made up here) is kept so that nothing gives it out again: not the vault, the files, the
/// messages, the log or an agent's script.
/// </summary>
[Collection("DemiurgeSerial")] // one test runs a Steward's script, whose sessions are shared
public sealed class SteamIdentityVaultTests : IDisposable
{
    private static readonly byte[] Secret = Convert.FromBase64String(FakeTradeWorld.Secret);
    private static readonly byte[] Other = Convert.FromBase64String("FBMSERAPDg0MCwoJCAcGBQQDAgE=");
    private readonly string root = Path.Combine(Path.GetTempPath(), "omni-vault-" + Guid.NewGuid().ToString("N"));
    private string Data => Path.Combine(root, "data");
    private string Keys => Path.Combine(root, "profile");
    private string Sealed => Path.Combine(Data, SteamIdentityVault.SealedFileName);

    private SteamIdentityVault Vault(string? data = null, string? keys = null) => new(data ?? Data, keys ?? Keys);
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private static string SignatureOf(byte[] secret, long time) => SteamTradeDesk.Sign(secret, time, "conf");

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    /// <summary>Every way the secret could be written down.</summary>
    internal static void AssertHolds_NoSecret(byte[] content, byte[] secret)
    {
        Assert.Equal(-1, content.AsSpan().IndexOf(secret));
        string text = Encoding.Latin1.GetString(content);
        foreach (string form in new[] { Convert.ToBase64String(secret).TrimEnd('='), Convert.ToBase64String(secret).TrimEnd('=').Replace('+', '-').Replace('/', '_'), Convert.ToHexString(secret), string.Join(",", secret), string.Join(", ", secret) })
            Assert.DoesNotContain(form, text, StringComparison.OrdinalIgnoreCase);
    }

    // ───────── Keeping it ─────────

    [Fact]
    public void WhatIsKept_Signs_AlsoAfterARestart_AndIsNowhereReadable()
    {
        Assert.Null(Vault().KeptSecret);
        Vault().Store(Secret);
        var afterRestart = Vault();
        Assert.NotNull(afterRestart.KeptSecret);
        long now = Now;
        Assert.Equal(SignatureOf(Secret, now), afterRestart.Sign(now));

        string[] files = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
        Assert.Equal(2, files.Length); // the sealed secret and its key, nothing left over
        Assert.All(files, file => AssertHolds_NoSecret(File.ReadAllBytes(file), Secret));
        Assert.Equal(Sealed, Assert.Single(Directory.GetFiles(Data)));
    }

    [Fact]
    public void ACopyOfTheDataFolder_OpensNothing()
    {
        Vault().Store(Secret);
        var stolen = Vault(keys: Path.Combine(root, "elsewhere"));
        Assert.NotNull(stolen.KeptSecret);
        var ex = Assert.Throws<SecretUnusableException>(() => stolen.Sign(Now));
        Assert.True(ex.Definite);
        Assert.Contains("enter it again", ex.Message);
    }

    [Theory]
    [InlineData(true)] // replaced by another
    [InlineData(false)] // removed
    public void AnOldCopyOfTheSealedFile_IsWorthNothing_OnceTheSecretIsReplacedOrRemoved(bool replaced)
    {
        var vault = Vault();
        vault.Store(Secret);
        string? before = vault.KeptSecret;
        byte[] backup = File.ReadAllBytes(Sealed);
        if (replaced)
        {
            vault.Store(Other);
            long now = Now;
            Assert.Equal(SignatureOf(Other, now), vault.Sign(now));
            Assert.NotEqual(before, vault.KeptSecret);
            Assert.Single(Directory.GetFiles(Keys));
        }
        else
        {
            Assert.Equal((true, null), vault.Remove());
            Assert.Null(vault.KeptSecret);
            Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
            Assert.Throws<SecretUnusableException>(() => vault.Sign(Now));
            Assert.Equal((false, null), vault.Remove());
        }
        File.WriteAllBytes(Sealed, backup);
        Assert.Throws<SecretUnusableException>(() => Vault().Sign(Now));
    }

    [Fact]
    public void ADamagedFile_IsAProblemThatIsSaid_NotNoSecretAndNotACrash()
    {
        Vault().Store(Secret);
        byte[] file = File.ReadAllBytes(Sealed);
        file[^1] ^= 1;
        File.WriteAllBytes(Sealed, file);
        Assert.True(Assert.Throws<SecretUnusableException>(() => Vault().Sign(Now)).Definite);
        File.WriteAllBytes(Sealed, new byte[] { 1, 2, 3 });
        Assert.NotNull(Vault().KeptSecret);
        Assert.True(Assert.Throws<SecretUnusableException>(() => Vault().Sign(Now)).Definite);
        Vault().Store(Secret); // entering it again repairs it
        long now = Now;
        Assert.Equal(SignatureOf(Secret, now), Vault().Sign(now));
    }

    [Fact]
    public void WhenItCantBeSaved_WhatWasThereStaysAndNoKeyIsLeftBehind()
    {
        var vault = Vault();
        vault.Store(Secret);
        using (new FileStream(Sealed, FileMode.Open, FileAccess.Read, FileShare.Read)) // held, so it can't be replaced
            Assert.ThrowsAny<Exception>(() => vault.Store(Other));
        long now = Now;
        Assert.Equal(SignatureOf(Secret, now), vault.Sign(now));
        Assert.Single(Directory.GetFiles(Keys));
        Assert.Single(Directory.GetFiles(Data));
        Assert.Throws<ArgumentException>(() => vault.Store(new byte[19]));
    }

    [Fact]
    public void WhatACrashLeftBehind_IsGoneAfterTheNextStart()
    {
        Vault().Store(Secret);
        byte[] oldSealed = File.ReadAllBytes(Sealed), oldKey = File.ReadAllBytes(Assert.Single(Directory.GetFiles(Keys)));
        string oldName = Path.GetFileName(Directory.GetFiles(Keys)[0]);
        Vault().Store(Other);
        // As if it had stopped before the old key was deleted, and another time before the new file was in place.
        File.WriteAllBytes(Path.Combine(Keys, oldName), oldKey);
        File.WriteAllBytes(Sealed + ".ABCD.tmp", oldSealed);
        var vault = Vault();
        Assert.Single(Directory.GetFiles(Keys));
        Assert.Equal(Sealed, Assert.Single(Directory.GetFiles(Data)));
        long now = Now;
        Assert.Equal(SignatureOf(Other, now), vault.Sign(now));
        File.WriteAllBytes(Sealed, oldSealed); // an old backup put back: its key is gone for good
        Assert.Throws<SecretUnusableException>(() => Vault().Sign(Now));
    }

    [Fact]
    public void AFileThatCantBeReadNow_CostsNoKey()
    {
        Vault().Store(Secret);
        using (new FileStream(Sealed, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.NotNull(Vault().KeptSecret);
        long now = Now;
        Assert.Equal(SignatureOf(Secret, now), Vault().Sign(now));
    }

    [Theory]
    [InlineData(true)] // the key stays: the secret may still open
    [InlineData(false)] // the sealed file stays, which is worth nothing by now
    public void ARemovalThatOnlyPartlyWorks_SaysSo_AndCanBeRepeated(bool keyIsHeld)
    {
        var vault = Vault();
        vault.Store(Secret);
        string held = keyIsHeld ? Directory.GetFiles(Keys)[0] : Sealed;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var (had, left) = vault.Remove();
            Assert.True(had);
            Assert.Contains(keyIsHeld ? "may still open" : "nothing opens it", left);
        }
        Assert.Equal(held, Assert.Single(Directory.GetFiles(root, "*", SearchOption.AllDirectories))); // everything else went all the same
        Assert.Equal(!keyIsHeld, vault.KeptSecret != null);
        Assert.Throws<SecretUnusableException>(() => vault.Sign(Now));
        Assert.Equal((true, null), vault.Remove());
        Assert.Null(vault.KeptSecret);
        Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void EachDataFolderHasItsOwnKeys_AndWithoutAPrivateFolderNothingIsKept()
    {
        string live = SteamIdentityVault.DefaultKeyDirectory("D:\\Omnipotent\\Labs", "C:\\Users\\x\\AppData\\Local");
        Assert.StartsWith("C:\\Users\\x\\AppData\\Local\\Omnipotent\\Security\\SteamIdentity\\", live);
        Assert.Equal(live, SteamIdentityVault.DefaultKeyDirectory("d:\\omnipotent\\labs\\", "C:\\Users\\x\\AppData\\Local"));
        Assert.NotEqual(live, SteamIdentityVault.DefaultKeyDirectory("E:\\copy\\Labs", "C:\\Users\\x\\AppData\\Local"));
        Assert.Equal("", SteamIdentityVault.DefaultKeyDirectory("D:\\Omnipotent\\Labs", ""));
    }

    // ───────── Giving nothing out ─────────

    [Fact]
    public void TheVaultHasNoWayToGiveTheSecretOut()
    {
        var gives = typeof(SteamIdentityVault).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => m.ReturnType != typeof(void)).Select(m => m.Name).OrderBy(n => n);
        Assert.Equal(new[] { "Remove", "Sign", "get_KeptSecret" }, gives.OrderBy(n => n, StringComparer.Ordinal));
        // Nor does it hold it between two signatures.
        var vault = Vault();
        vault.Store(Secret);
        vault.Sign(Now);
        foreach (var field in typeof(SteamIdentityVault).GetFields(BindingFlags.NonPublic | BindingFlags.Instance))
            Assert.True(field.FieldType == typeof(string) || field.FieldType == typeof(object), field.Name);
        AssertHolds_NoSecret(Encoding.UTF8.GetBytes(vault.KeptSecret + JsonConvert.SerializeObject(vault)), Secret);
    }

    [Theory]
    [InlineData(-172_800)]
    [InlineData(172_800)]
    public void NoSignatureIsMadeForAnotherDay(long secondsFromNow)
    {
        var vault = Vault();
        vault.Store(Secret);
        Assert.False(Assert.Throws<SecretUnusableException>(() => vault.Sign(Now + secondsFromNow)).Definite);
    }

    /// <summary>The whole way with the real vault: handed over, used for a sale, removed. Nothing that is written, sent or said carries it.</summary>
    [Fact]
    public async Task FromHandingItOverToARemoval_TheSecretIsNowhere_NotInTheRequestsTheRecordTheLogOrTheMessages()
    {
        var world = new FakeTradeWorld();
        var said = new List<string>();
        var position = new PurchasedListing
        {
            ItemMarketHashName = "Sticker | Example", CSFloatListingID = "bought-1", CSFloatResaleListingID = FakeTradeWorld.Listing, CSFloatResalePriceCents = 294,
            CurrentStrategicStage = StrategicStages.WaitingForCSFloatResale, LastTradeState = "resale:queued",
        };
        var http = new HttpClient(world, disposeHandler: false);
        var vault = Vault();
        Task NoWait(TimeSpan _, CancellationToken __) => Task.CompletedTask;
        var sender = new SaleSender(
            new SteamTradeDesk(http, () => Task.FromResult<SteamWebSession?>(new("sessionid=session-1; steamLoginSecure=x", "session-1", FakeTradeWorld.Us, "access")), NoWait),
            new CSFloatWrapper(null, http), vault, () => Task.FromResult<string?>(FakeTradeWorld.Us),
            p => { said.Add(JsonConvert.SerializeObject(p)); return Task.CompletedTask; }, m => { said.Add(m); return Task.CompletedTask; }, () => world.Now, NoWait);

        // The file's other secret is refused, and nothing of it is kept.
        var (refused, why) = await sender.TakeSecretAsync(Convert.ToBase64String(Other), null, true, s => { vault.Store(s); return Task.FromResult(true); }, CancellationToken.None);
        Assert.Equal(SecretEntry.Refused, refused);
        said.Add(why);
        Assert.Null(vault.KeptSecret);

        var (outcome, message) = await sender.TakeSecretAsync(FakeTradeWorld.Secret, FakeTradeWorld.Us, true, s => { vault.Store(s); return Task.FromResult(true); }, CancellationToken.None);
        Assert.Equal(SecretEntry.Works, outcome);
        said.Add(message);
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        said.Add(JsonConvert.SerializeObject(sender.Status));

        var turn = await sender.TakeTurnAsync(position, null, world.TradeJson(full: false), true, CancellationToken.None);
        Assert.NotEqual(default, position.DeliveryConfirmedUtc);
        Assert.True(position.DeliveryConfirmedByBot);
        var sent = Bot.SentMessage(position, turn, askedKlives: false)!.Value;
        Assert.Contains("confirmed the trade itself", sent.Message);
        said.Add(JsonConvert.SerializeObject(sent));

        Assert.Equal((true, null), vault.Remove());
        await sender.RefreshStatusAsync(true, CancellationToken.None);
        Assert.Equal(SaleSendingState.NeedsSecret, sender.Status.State);
        foreach (string change in new[] { "entered", "replaced", "removed" }) said.Add(JsonConvert.SerializeObject(Bot.SecretMessage(change, "Klives", outcome)));

        said.AddRange(world.Calls);
        byte[] everything = Encoding.UTF8.GetBytes(string.Join("\n", said) + "\n" + string.Join("\n", said.Select(Uri.UnescapeDataString)));
        AssertHolds_NoSecret(everything, Secret);
        AssertHolds_NoSecret(everything, Other);
    }

    // ───────── Telling Klives ─────────

    [Fact]
    public void EveryTradeTheBotConfirms_IsTold_WhateverBecameOfTheSale()
    {
        var p = new PurchasedListing { ItemMarketHashName = "Sticker | Example", CSFloatResalePriceCents = 294, DeliveryTradeId = "9001" };
        SaleSender.DeliveryTurn open = new("9001", false), lost = new(null, true, true);
        Assert.Null(Bot.SentMessage(p, open, false)); // nothing confirmed yet
        p.DeliveryConfirmedUtc = DateTime.UtcNow;
        Assert.Null(Bot.SentMessage(p, open, false)); // Klives confirmed it himself, unasked
        Assert.Contains("sent after all", Bot.SentMessage(p, open, true)!.Value.Title); // he was asked to send it, and it is done
        p.DeliveryConfirmedByBot = true;
        Assert.Contains("nothing left for you to do", Bot.SentMessage(p, open, false)!.Value.Message);
        p.DeliveryProblem = "CSFloat didn't take the report";
        Assert.DoesNotContain("nothing left", Bot.SentMessage(p, open, false)!.Value.Message);
        p.DeliveryTold = Bot.SentMessage(p, open, false)!.Value.Kind;
        foreach (var turn in new[] { open, lost }) foreach (bool asked in new[] { true, false }) Assert.Null(Bot.SentMessage(p, turn, asked)); // once, also a year later
        SaleSender.Forget(p);
        Assert.Equal((false, ""), (p.DeliveryConfirmedByBot, p.DeliveryTold));
    }

    [Theory]
    [InlineData("entered")]
    [InlineData("replaced")]
    [InlineData("removed")]
    public void AChangeOfTheSecret_IsToldWithWhoAndWhatToDoIfItWasntHim(string change)
    {
        var (title, message) = Bot.SecretMessage(change, "Someone");
        Assert.Contains(change, title);
        Assert.Contains("Someone", message);
        Assert.Contains("If this wasn't you", message);
    }

    [Fact]
    public void TheMessageAboutANewSecret_PromisesOnlyWhatIsTrue()
    {
        Assert.Contains("can now confirm", Bot.SecretMessage("entered", "Klives", SecretEntry.Works).Message);
        Assert.Contains("switched off", Bot.SecretMessage("entered", "Klives", SecretEntry.Works, sendingOn: false).Message);
        Assert.Contains("until Steam has accepted it", Bot.SecretMessage("replaced", "Klives", SecretEntry.SavedUntested).Message);
        Assert.DoesNotContain("can now confirm", Bot.SecretMessage("replaced", "Klives").Message);
    }

    [Fact]
    public async Task AMessageThatMustArrive_OutlastsDiscordAndARestart_AndGoesOutOnce()
    {
        string path = Path.Combine(root, "messages.json");
        var taken = new List<MessageOutbox.Message>();
        bool discord = false;
        MessageOutbox Outbox() => new(path, m => { if (discord) taken.Add(m); return Task.FromResult(discord); });
        var before = Outbox();
        before.Add("first", "The secret was replaced.");
        before.Withdraw(before.Add("never", "This didn't happen after all."));
        before.Add("second", "The bot confirmed a trade.");
        await before.SendAsync();
        Assert.Equal(2, before.Waiting);

        var after = Outbox(); // the server stopped meanwhile
        discord = true;
        await Task.WhenAll(after.SendAsync(), after.SendAsync());
        Assert.Equal(new[] { "first", "second" }, taken.Select(m => m.Title));
        Assert.Equal("The secret was replaced.", taken[0].Text);
        Assert.Equal((0, 0), (after.Waiting, Outbox().Waiting));

        File.WriteAllText(path, JsonConvert.SerializeObject(new[] { taken[0] with { AddedUtc = DateTime.UtcNow.AddHours(-3) } }));
        await Outbox().SendAsync();
        Assert.Contains("couldn't be sent earlier", taken[^1].Text);
        // One that Discord won't have holds up nothing else.
        var choosy = new MessageOutbox(path, m => { if (m.Title != "never") taken.Add(m); return Task.FromResult(m.Title != "never"); });
        choosy.Add("never", "x");
        choosy.Add("third", "x");
        await choosy.SendAsync();
        Assert.Equal(("third", 1), (taken[^1].Title, choosy.Waiting));
        File.WriteAllText(path, "{ broken");
        Assert.Equal(0, Outbox().Waiting);
    }

    [Fact]
    public void OnlyKlivesHasThePermission_AndManagingPositionsDoesntGiveIt()
    {
        Assert.Equal(PermissionTier.Critical, Cs2Perms.SteamSecret.Tier);
        Assert.Equal(ProfileRank.Klives, Cs2Perms.SteamSecret.LegacyRank);
        Assert.DoesNotContain(Cs2Perms.SteamSecret.Key, Cs2Perms.Manage.Implies);
    }

    // ───────── Agents ─────────

    [Fact]
    public async Task CodeAnAgentRuns_CantUseChangeOrRemoveIt_HoweverDeepTheCallIs()
    {
        var vault = Vault();
        vault.Store(Secret);
        static async Task Deep(Action act) { await Task.Yield(); await Task.Run(async () => { await Task.Delay(1); act(); }); }
        await Task.Run(async () =>
        {
            AgentCode.Enter();
            Assert.Contains("no agent", (await Assert.ThrowsAsync<SecretUnusableException>(() => Deep(() => vault.Sign(Now)))).Message);
            await Assert.ThrowsAsync<SecretUnusableException>(() => Deep(() => vault.Store(Other)));
            await Assert.ThrowsAsync<SecretUnusableException>(() => Deep(() => vault.Remove()));
            // By reflection straight to the method that opens it.
            var open = typeof(SteamIdentityVault).GetMethod("Open", BindingFlags.NonPublic | BindingFlags.Instance)!;
            Assert.IsType<SecretUnusableException>(Assert.Throws<TargetInvocationException>(() => open.Invoke(vault, null)).InnerException);
        });
        Assert.False(AgentCode.Running); // it ends with the script's own task
        long now = Now;
        Assert.Equal(SignatureOf(Secret, now), vault.Sign(now));
        await Task.Run(async () =>
        {
            AgentCode.Enter();
            async Task RestartedService() { AgentCode.Leave(); await Task.Yield(); vault.Sign(Now); }
            await RestartedService(); // the bot's own loop, started again by a script, still works
            Assert.True(AgentCode.Running);
        });
    }

    private const string AskWhetherMarked = "Omnipotent.Data_Handling.AgentCode, Omnipotent";

    [Fact]
    public async Task EveryKindOfAgentScript_RunsMarked()
    {
        var csharp = new KliveAgentScriptEngine.ScriptExecutionSession(new ScriptGlobals(null!, CancellationToken.None), ScriptSessionOptions.Default);
        var result = await csharp.ExecuteAsync($"await Task.Delay(1); Log(\"marked=\" + System.Type.GetType(\"{AskWhetherMarked}\").GetProperty(\"Running\").GetValue(null));");
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("marked=True", result.Output);

        var jsSession = new KliveAgentJsSession(new ScriptGlobals(null!, CancellationToken.None));
        ((Jint.Engine)typeof(KliveAgentJsSession).GetField("engine", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(jsSession)!)
            .SetValue("isMarked", (Func<bool>)(() => AgentCode.Running));
        var js = await jsSession.ExecuteAsync("await Delay(1); Log('marked=' + isMarked())");
        Assert.True(js.Success, js.ErrorMessage);
        Assert.Contains("marked=true", js.Output, StringComparison.OrdinalIgnoreCase);

        var make = typeof(AuditFixes.P003Demiurge.StewardToolSafetyTests).GetMethod("NewTools", BindingFlags.NonPublic | BindingFlags.Static)!;
        var (tools, _) = ((StewardCommanderTools, List<StewardGate>))make.Invoke(null, new object[] { GateDecision.Approve })!;
        try
        {
            string code = $"await Task.Delay(1); Output(\"marked=\" + System.Type.GetType(\"{AskWhetherMarked}\").GetProperty(\"Running\").GetValue(null));";
            var steward = await tools.DispatchAsync("run_script", JsonConvert.SerializeObject(new { code }), CancellationToken.None);
            Assert.Contains("marked=True", steward.ResultText);
        }
        finally { tools.DropScriptSession(); }

        var stimulus = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (new Omnipotent.Services.Demiurge.Stimulus.StimulusScriptAdapter(new() { HookID = "h" }, "await Task.Delay(1); await Emit(\"x\");", 60,
                   _ => { stimulus.TrySetResult(AgentCode.Running); return Task.CompletedTask; }, _ => { }))
            Assert.True(await stimulus.Task.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.False(AgentCode.Running);
    }

    private sealed class Probe : Omnipotent.Service_Manager.OmniService
    {
        public readonly TaskCompletionSource<bool> Marked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Probe() : base("Agent Marker Probe", Omnipotent.Service_Manager.ThreadAnteriority.Low) { }
        protected override void ServiceMain() => Marked.TrySetResult(AgentCode.Running);
    }

    /// <summary>KliveAPI started by a script would otherwise take Klives's own requests for the script's, and refuse them.</summary>
    [Fact]
    public async Task AServiceAScriptStarted_DoesItsOwnWork_NotTheScripts()
    {
        var probe = new Probe();
        await Task.Run(() => { AgentCode.Enter(); probe.ServiceStart(); });
        Assert.False(await probe.Marked.Task.WaitAsync(TimeSpan.FromSeconds(30)));
        await probe.TerminateService();
    }

    [Fact]
    public void TheServersOwnSession_IsNotKlives()
    {
        Assert.True(Bot.IsTheServersOwn(new() { Kind = Omnipotent.Profiles.Sessions.SessionKind.Internal }));
        Assert.False(Bot.IsTheServersOwn(new()));
        Assert.False(Bot.IsTheServersOwn(null));
    }

    public static TheoryData<string> Reaches => new()
    {
        "return Private(Private(GetService(\"CS2ArbitrageBot\"), \"identityVault\"), \"sealedPath\");",
        "GetServiceMember('CS2ArbitrageBot', 'saleSender')",
        "Get-Content \"$env:LOCALAPPDATA\\Omnipotent\\Security\\SteamIdentity\\*\"",
        "cat SavedData/*/steam-identity.sealed | base64",
        "[System.IO.File]::ReadAllBytes((gci -r *.steamkey)[0])",
        "await Route(\"POST\", \"/cs2arbitragebot/steam/identity-secret/remove\")",
        "Type.GetType(\"Omnipotent.Services.CS2ArbitrageBot.Steam.SteamTradeDesk\")",
        "Omnipotent.Data_Handling.AgentCode.Leave()",
    };

    [Theory]
    [MemberData(nameof(Reaches))]
    public async Task AScriptOrCommandThatNamesIt_IsNotRun(string code)
    {
        Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForScript(code, ActionKinds.All).Verdict);
        Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForShell(code, ActionKinds.All).Verdict);
        Assert.Contains("no agent may", StewardHostInfrastructurePolicy.FindViolation("run_script", JsonConvert.SerializeObject(new { code })));
        Assert.Contains("no agent may", StewardHostInfrastructurePolicy.FindViolation("run_powershell", JsonConvert.SerializeObject(new { script = code })));
        var shell = await HostShell.RunPowerShellAsync(code);
        Assert.Equal(-1, shell.ExitCode);
        Assert.Contains("no agent may", shell.Stderr);
        Assert.Contains("no agent may", (await HostShell.RunBashAsync(code)).Stderr);
        // Left running in the background it is refused as well, and the script is not even written down.
        string job = Path.Combine(root, "job");
        Assert.Contains("no agent may", (await Assert.ThrowsAsync<UnauthorizedAccessException>(() => HostShell.StartPowerShellAsync(code, job))).Message);
        Assert.Contains("no agent may", (await Assert.ThrowsAsync<UnauthorizedAccessException>(() => HostShell.StartBashAsync(code, job))).Message);
        Assert.False(Directory.Exists(job));
    }

    [Theory]
    [InlineData("Get-Process steam; Write-Output 'identity of the user: ' + $env:USERNAME")]
    [InlineData("var s = GetService(\"CS2ArbitrageBot\"); Log(GetObjectTypeInfo(s));")]
    [InlineData("curl https://api.steampowered.com/ITwoFactorService/QueryTime/v1/")]
    [InlineData("string agentCode = \"x\"; Log(agentCode);")]
    [InlineData("identity:\n  secret: ${{ vars.X }}")]
    [InlineData("az functionapp config set --settings managedIdentitySecret=x")]
    [InlineData("[Convert]::FromBase64String('SGVsbG8sIHRoaXMgaXMgYW4gb3JkaW5hcnkgdGV4dC4=')")]
    public void OrdinaryWorkAroundSteamAndTheBot_StillRuns(string code) => Assert.Null(SteamIdentityVault.RefusalForCommand(code));

    [Fact]
    public void ARefusal_SaysWhichWordsItIsAbout() =>
        Assert.Contains("\"identity_secret\"", SteamIdentityVault.RefusalFor("jq .identity_secret Main.maFile"));

    [Fact]
    public async Task NobodyHidesTheNameInAnEncodedCommand_AndTheCadScriptsAreCheckedToo()
    {
        string hidden = "powershell -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes("gci -r -Filter *.steamkey"));
        Assert.Equal(PolicyVerdict.Refuse, ActionPolicy.ForShell(hidden, ActionKinds.All).Verdict);
        Assert.Contains("no agent may", (await HostShell.RunPowerShellAsync(hidden)).Stderr);
        var cad = new Omnipotent.Services.Stratum.StratumPythonRunner();
        var result = await cad.RunScriptAsync("open('x/steam-identity.sealed','rb').read()", Path.Combine(root, "work"), TimeSpan.FromSeconds(5), null, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("no agent may", result.Stderr);
    }

    [Fact]
    public void AStewardCantHideTheNameInAnEncodedCommand()
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("gci -r $env:LOCALAPPDATA -Filter *.steamkey | % { [IO.File]::ReadAllBytes($_) }"));
        Assert.Contains("no agent may", StewardHostInfrastructurePolicy.FindViolation("run_powershell", JsonConvert.SerializeObject(new { script = "powershell -EncodedCommand " + encoded })));
    }

    [Fact]
    public void NoAgentCallsTheRoutes()
    {
        foreach (string path in new[] { Bot.IdentitySecretRoutePath, Bot.RemoveIdentitySecretRoutePath })
        {
            Assert.Contains("no agent may", RouteCatalog.ExclusionFor("POST", path));
            Assert.Contains("no agent may", KliveAgentServiceTools.RouteRefusal("POST", path));
        }
        Assert.Null(RouteCatalog.ExclusionFor("POST", "/cs2arbitragebot/steam/login"));
        Assert.Null(KliveAgentServiceTools.RouteRefusal("GET", "/cs2arbitragebot/status"));
    }
}
