using Omnipotent.Services.KliveAgent.Talk;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.KliveLLM.Telemetry;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.AuditFixes.F4KliveAgent;

/// <summary>While the call ledger cannot be opened, the standby's counts are what the budgets go by.</summary>
public sealed class StandbyBudgetTests : IDisposable
{
    private readonly string dir = Directory.CreateTempSubdirectory("f4-standby-").FullName;
    public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

    private static LlmCallRecord Call(string service, string lane, double? cost) => new()
    {
        Service = service, Lane = lane, Router = "paid", ModelServed = "m", Billing = "per_token", CostUsd = cost, PromptTokens = 1_000_000, CompletionTokens = 100_000,
        StartedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), EndedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Attempts = 1,
    };

    // I0534
    [Fact]
    public void AVoiceBudgetSpentWithoutTheLedger_StopsNewSessions()
    {
        var doc = new LlmRoutingDocument();
        doc.Lanes["KliveAgent/voice"] = new LlmRoutePolicy { Budget = new LlmBudget { DailyUsd = 1, Action = "block" } };
        var llm = new LlmService(new HttpClient()) { Routing = LlmRoutingStore.InMemory(doc), Standby = new LlmLedgerStandby(dir) };
        var voice = new KliveLLMTalkVoice(llm, new LiveSessionLimits());
        Assert.Null(voice.Unavailable);
        llm.Standby.Record(Call("KliveAgent", "voice", 1.5), null);
        Assert.Null(llm.Ledger);
        Assert.Contains("budget", voice.Unavailable);
    }

    // I0863
    [Fact]
    public void ACallWithNoKnownPrice_CountsAtTheAssumedOne_AndIsKeptAsUnpriced()
    {
        var standby = new LlmLedgerStandby(dir);
        standby.Record(Call("Stratum", "engineer", null), null);
        Assert.Equal(3 + 1.5, standby.Usage("Stratum").MonthCostUsd, 6);   // $3 in, $15 out

        standby.AssumedPrice = new LlmPriceEntry { InputPerMTok = 1, OutputPerMTok = 10 };
        standby.Record(Call("Stratum", "engineer", null), null);
        Assert.Equal(4.5 + 2, standby.Usage("Stratum").MonthCostUsd, 6);

        string kept = string.Concat(Directory.GetFiles(dir, "*.jsonl").Select(File.ReadAllText));
        Assert.Contains("Stratum", kept);
        Assert.DoesNotMatch("\"[Ee]stimatedCostUsd\":\\d", kept);
    }
}
