using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveLLM;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM;

/// <summary>
/// A built-in router's default model is changed from the KliveLLM page, in the OmniSetting every call reads it
/// from. A service's id is new on every start, so the write has to land on the record an earlier run saved: a
/// second copy that disagrees makes the setting unreadable after the next start.
/// </summary>
public sealed class RouterDefaultModelTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("router-default-model-").FullName;
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly List<OmniSettingsProtector> protectors = new();

    public void Dispose()
    {
        foreach (var protector in protectors) protector.Dispose();
        try { Directory.Delete(folder, recursive: true); } catch { }
    }

    /// <summary>One run of the server: the settings read back from disk, and KliveLLM under a new service id.</summary>
    private async Task<(LlmService Llm, OmniGlobalSettingsManager Settings)> StartAsync(string serviceId)
    {
        var protector = new OmniSettingsProtector(key);
        protectors.Add(protector);
        var settings = new OmniGlobalSettingsManager(Path.Combine(folder, "settings"), protector) { serviceID = "settings-" + serviceId };
        await settings.InitializeAsync();
        typeof(OmniService).GetField("ServiceActive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(settings, true);
        var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
        manager.activeServices = new List<OmniService> { settings };
        var llm = new LlmService { serviceID = serviceId, Routing = LlmRoutingStore.InMemory(new LlmRoutingDocument()) };
        llm.ReplaceDataManager(manager);
        return (llm, settings);
    }

    public static TheoryData<string, string> BuiltInModels => new()
    {
        { LlmRouterIds.AIRouter, "DeepSeek-V4-Flash" },
        { LlmRouterIds.OpenRouter, "deepseek/deepseek-v4-pro" },
        { LlmRouterIds.OpenRouterFree, "meta-llama/llama-4-scout:free" },
        { LlmRouterIds.OpenAI, "gpt-6.2-astra" },
        { LlmRouterIds.HuggingFace, "Qwen/Qwen3-32B:together" },
        { LlmRouterIds.Custom, "my-model" },
    };

    [Theory]
    [MemberData(nameof(BuiltInModels))]
    public async Task AChangedDefaultModel_IsUsedAtOnce_AndAfterEveryLaterStart(string id, string model)
    {
        // The first run stores the shipped default, as start-up does.
        var (first, _) = await StartAsync("11111111");
        string shipped = await first.RouterDefaultModelAsync(first.RouterById(id)!);
        Assert.NotEqual(model, shipped);

        var (second, secondSettings) = await StartAsync("22222222");
        var router = second.RouterById(id)!;
        Assert.Equal(shipped, await second.SaveRouterDefaultModelAsync(router, $"  {model} ", "Klives"));
        Assert.Equal(model, await second.RouterDefaultModelAsync(router));
        // The one record changed: no second copy under this run's id.
        Assert.Null(secondSettings.FindExistingSetting(router.ModelSetting!, "22222222"));
        var saved = secondSettings.FindExistingSetting(router.ModelSetting!, "11111111")!;
        Assert.Equal(model, saved.Value);
        Assert.Equal("Klives", saved.UpdatedBy);
        // The same model again is no change.
        Assert.Null(await second.SaveRouterDefaultModelAsync(router, model, "Klives"));

        var (third, _) = await StartAsync("33333333");
        Assert.Equal(model, await third.RouterDefaultModelAsync(third.RouterById(id)!));
        Assert.Equal(model, await third.SaveRouterDefaultModelAsync(third.RouterById(id)!, shipped, "Klives"));
        var (fourth, _) = await StartAsync("44444444");
        Assert.Equal(shipped, await fourth.RouterDefaultModelAsync(fourth.RouterById(id)!));
    }

    [Theory]
    [InlineData(LlmRouterIds.AIRouter, "", "needs a default model")]
    [InlineData(LlmRouterIds.AIRouter, "   ", "needs a default model")]
    [InlineData(LlmRouterIds.AIRouter, "nothing", "is not a model")]
    [InlineData(LlmRouterIds.OpenAI, "gpt 6 luna", "no spaces")]
    [InlineData(LlmRouterIds.OpenRouter, "Qwen3.8", "vendor/model")]
    [InlineData(LlmRouterIds.OpenRouterFree, "", "stops free-model work")]
    [InlineData(LlmRouterIds.Local, "some.gguf", "no default model")]
    public async Task AModelThatCannotWork_IsRefused_AndNothingIsWritten(string id, string model, string reason)
    {
        var (llm, _) = await StartAsync("11111111");
        var router = llm.RouterById(id)!;
        string before = await llm.RouterDefaultModelAsync(router);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => llm.SaveRouterDefaultModelAsync(router, model, "Klives"));
        Assert.Contains(reason, error.Message);
        Assert.Equal(before, await llm.RouterDefaultModelAsync(router));
    }

    [Fact]
    public async Task TheFreeRouter_TakesOff_AndAModelTurnsItBackOn()
    {
        var (llm, _) = await StartAsync("11111111");
        var free = llm.RouterById(LlmRouterIds.OpenRouterFree)!;
        await llm.SaveRouterDefaultModelAsync(free, "off", "Klives");
        Assert.Null(await llm.BuildRouterConfigurationAsync(free));
        Assert.Equal("off", await llm.SaveRouterDefaultModelAsync(free, "openrouter/free", "Klives"));
        Assert.Equal("openrouter/free", await llm.RouterDefaultModelAsync(free));
    }

    // ── keys and ledger settings, saved from the same page ──

    private static Task<string> KeyOf(LlmService llm, LlmRouterDefinition router) => llm.GetStringOmniSetting(router.KeySetting, null, true, false);

    public static TheoryData<string> KeyedRouters => new() { LlmRouterIds.AIRouter, LlmRouterIds.OpenRouter, LlmRouterIds.OpenAI, "nvidia-ai" };

    private static LlmRouterDefinition Keyed(string id) => new() { Id = id, Name = id, BuiltIn = LlmRouterIds.IsBuiltIn(id) };

    [Theory]
    [MemberData(nameof(KeyedRouters))]
    public async Task AReplacedKey_IsUsedAtOnce_AndAfterEveryLaterStart(string id)
    {
        var router = Keyed(id);
        var (first, _) = await StartAsync("11111111");
        await first.SaveRouterKeyAsync(router, "key-one", "Klives");

        var (second, _) = await StartAsync("22222222");
        Assert.Equal("key-one", await KeyOf(second, router));
        await second.SaveRouterKeyAsync(router, "key-two", "Klives");
        Assert.Equal("key-two", await KeyOf(second, router));

        // Replaced before anything had read it this run, too.
        var (third, _) = await StartAsync("33333333");
        await third.SaveRouterKeyAsync(router, "key-three", "Klives");
        Assert.Equal("key-three", await KeyOf(third, router));
        var (fourth, _) = await StartAsync("44444444");
        Assert.Equal("key-three", await KeyOf(fourth, router));
    }

    [Theory]
    [MemberData(nameof(KeyedRouters))]
    public async Task ARemovedKey_StaysRemoved_EvenWhereAnotherServiceHoldsACopy(string id)
    {
        var router = Keyed(id);
        var (first, _) = await StartAsync("11111111");
        await first.SaveRouterKeyAsync(router, "key-one", "Klives");

        var (second, settings) = await StartAsync("22222222");
        // Demiurge reads the OpenRouter key under its own name, which saves it a copy.
        Assert.Equal("key-one", await settings.GetStringOmniSetting(router.KeySetting, null, true, false, "demiurge-id", "Demiurge"));
        await second.SaveRouterKeyAsync(router, "", "Klives");
        Assert.True(string.IsNullOrEmpty(await KeyOf(second, router)));
        var (third, _) = await StartAsync("33333333");
        Assert.True(string.IsNullOrEmpty(await KeyOf(third, router)));
    }

    [Fact]
    public async Task LedgerSettings_SurviveLaterStarts()
    {
        // The first run stores the shipped values, as the ledger's start does.
        var (first, _) = await StartAsync("11111111");
        Assert.Equal(90, await first.GetIntOmniSetting("KliveLLM_LedgerCallRetentionDays", 90));
        Assert.True(await first.GetBoolOmniSetting("KliveLLM_RouterProbes", true));

        var (second, _) = await StartAsync("22222222");
        await second.SaveOwnSettingAsync("KliveLLM_LedgerCallRetentionDays", "365", OmniSettingType.Int, "Klives");
        await second.SaveOwnSettingAsync("KliveLLM_RouterProbes", "false", OmniSettingType.Bool, "Klives");
        var (third, _) = await StartAsync("33333333");
        Assert.Equal(365, await third.GetIntOmniSetting("KliveLLM_LedgerCallRetentionDays", 90));
        Assert.False(await third.GetBoolOmniSetting("KliveLLM_RouterProbes", true));
    }

    public static TheoryData<string, string> QueueSwitches => new()
    {
        { "AIRouterSeparatePermits", "separatePermits" },
        { "AIRouterLifetimeByGapBand", "lifetimeByBand" },
        { "AIRouterShortQuestionsCatchUp", "shortQuestionsCatchUp" },
        { "AIRouterReofferHeldSlots", "reofferHeldSlots" },
        { "AIRouterRaiseForKlives", "raiseForKlives" },
        { "AIRouterNewcomersUseIdleSlots", "newcomersUseIdleSlots" },
    };

    [Theory]
    [MemberData(nameof(QueueSwitches))]
    public async Task AnAIRouterQueueSwitch_AppliesAtOnce_AndAfterALaterStart(string setting, string rule)
    {
        static Dictionary<string, bool> Rules(LlmService llm) => typeof(AIRouterFairUseLimiter)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic).Where(f => f.FieldType == typeof(bool))
            .ToDictionary(f => f.Name, f => (bool)f.GetValue(llm.FairUse)!);
        // These two rules are off until they are asked for.
        static bool Normally(string rule) => rule is not ("lifetimeByBand" or "shortQuestionsCatchUp");
        static void OnlyThisIsTurned(LlmService llm, string? rule) => Assert.All(Rules(llm), r => Assert.Equal(Normally(r.Key) != (r.Key == rule), r.Value));
        string turned = Normally(rule) ? "false" : "true";

        var (first, _) = await StartAsync("11111111");
        first.FairUse = new AIRouterFairUseLimiter(); // never the one the whole process shares
        await first.ReadAIRouterQueueSwitchesAsync();
        Assert.All(QueueSwitches, s => Assert.Contains((string)s[1], Rules(first).Keys));
        OnlyThisIsTurned(first, null);
        first.ApplyAIRouterQueueSwitch(setting, "not a yes or no");
        first.ApplyAIRouterQueueSwitch("SomethingElse", "false");
        OnlyThisIsTurned(first, null);
        first.ApplyAIRouterQueueSwitch(setting, turned);
        OnlyThisIsTurned(first, rule);

        await first.SaveOwnSettingAsync(setting, turned, OmniSettingType.Bool, "Klives");
        var (second, _) = await StartAsync("22222222");
        second.FairUse = new AIRouterFairUseLimiter();
        await second.ReadAIRouterQueueSwitchesAsync();
        OnlyThisIsTurned(second, rule);
    }

    [Fact]
    public async Task CopiesThatAlreadyDisagree_AreRepairedByTheNextSave()
    {
        // What the page left behind before this was fixed: one record for each run, with different values.
        var router = Keyed(LlmRouterIds.AIRouter);
        var (first, settings) = await StartAsync("11111111");
        foreach (var (run, key, model) in new[] { ("11111111", "key-one", "Qwen3.8"), ("22222222", "key-two", "DeepSeek-V4-Flash") })
        {
            await settings.SetOmniSetting(router.KeySetting, key, run, first.GetName(), OmniSettingType.String, fulfilledViaApi: true, sensitive: true);
            await settings.SetOmniSetting(router.ModelSetting!, model, run, first.GetName(), OmniSettingType.String, fulfilledViaApi: true);
            await settings.SetOmniSetting("KliveLLM_LedgerCallRetentionDays", key == "key-one" ? "90" : "365", run, first.GetName(), OmniSettingType.Int, fulfilledViaApi: true);
        }
        var (third, _) = await StartAsync("33333333");
        await Assert.ThrowsAsync<InvalidDataException>(() => KeyOf(third, router));
        await third.SaveRouterKeyAsync(router, "key-three", "Klives");
        await third.SaveRouterDefaultModelAsync(router, "Qwen4", "Klives");
        await Assert.ThrowsAsync<InvalidDataException>(() => third.GetIntOmniSetting("KliveLLM_LedgerCallRetentionDays", 90));
        await third.SaveOwnSettingAsync("KliveLLM_LedgerCallRetentionDays", "180", OmniSettingType.Int, "Klives");
        Assert.Equal("key-three", await KeyOf(third, router));
        var (fourth, _) = await StartAsync("44444444");
        Assert.Equal("key-three", await KeyOf(fourth, router));
        Assert.Equal("Qwen4", await fourth.RouterDefaultModelAsync(router));
        Assert.Equal(180, await fourth.GetIntOmniSetting("KliveLLM_LedgerCallRetentionDays", 90));
    }
}
