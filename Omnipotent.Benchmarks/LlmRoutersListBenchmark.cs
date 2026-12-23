using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAPI.Telemetry;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.KliveLLM.Telemetry;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Benchmarks;

/// <summary>GET /klivellm/routers: uptime over a day, a week and a month, the day's latency and traffic, for every router.</summary>
public sealed class LlmRoutersListBenchmark : IBenchmark
{
    private const int Days = 120, CallsPerDay = 500;
    private const long Hour = 3_600_000;
    private readonly Random random = new(42);
    private OmniSettingsProtector protector = null!;
    private LlmTelemetry ledger = null!;
    private LlmService llm = null!;
    private MethodInfo view = null!;
    private object last = null!;

    public string Name => "klivellm/routers/list";
    public string DataSize => $"{LlmRouterIds.BuiltIn.Length} routers, {Days} days of hours, {Days * CallsPerDay:N0} calls between them";
    public int WarmIterations => 40;

    public async Task SetupAsync(string workDirectory)
    {
        var db = new LlmTelemetryDb(Path.Combine(workDirectory, "klivellm.db"));
        db.Migrate();
        long now = LlmTiers.Align(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), LlmTier.H1), id = 1;
        for (int back = Days * 24; back >= 0; back--)
        {
            // An hour to a transaction, so the pages of the router rows lie between those of the calls.
            var batch = new LlmTelemetryDb.Batch();
            long ts = now - back * Hour;
            foreach (string router in LlmRouterIds.BuiltIn) batch.Routers.Add(("router_1h", ts, router, HourJson(ts)));
            for (int c = 0; c < CallsPerDay / 24 + 1; c++) batch.Calls.Add(Call(id++, ts + c));
            if (back <= 26)
                for (int lane = 0; lane < 20; lane++)
                {
                    var agg = new LlmAggregate();
                    for (int c = 0; c < 10; c++) agg.Add(Call(0, ts));
                    batch.Aggregates.Add((new LlmAggKey(LlmTier.H1, ts, "Service", "lane" + lane, LlmRouterIds.BuiltIn[lane % LlmRouterIds.BuiltIn.Length], "p", "m", "tool"), agg));
                }
            db.Write(batch);
        }
        ledger = new LlmTelemetry(db);
        ledger.Start();
        await FilledAsync(db);

        protector = new OmniSettingsProtector(RandomNumberGenerator.GetBytes(32));
        var settings = new OmniGlobalSettingsManager(Path.Combine(workDirectory, "settings"), protector) { serviceID = "settings" };
        await settings.InitializeAsync();
        typeof(OmniService).GetField("ServiceActive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(settings, true);
        var manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
        manager.activeServices = new List<OmniService> { settings };
        llm = new LlmService { serviceID = "11111111", Routing = LlmRoutingStore.InMemory(new LlmRoutingDocument()), RouterConfigurationOverride = _ => null, Ledger = ledger };
        llm.ReplaceDataManager(manager);
        view = typeof(KliveLLMRoutes).GetMethod("RoutersView", BindingFlags.Static | BindingFlags.NonPublic)!;
    }

    /// <summary>Waits for the counts table where the version under test has one: Start creates it, and its row without a router marks it complete.</summary>
    private static async Task FilledAsync(LlmTelemetryDb db)
    {
        if (Scalar(db, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'router_hours';") == 0) return;
        for (int i = 0; i < 1200; i++)
        {
            if (Scalar(db, "SELECT COUNT(*) FROM router_hours WHERE router = '';") > 0) return;
            await Task.Delay(50);
        }
        throw new InvalidOperationException("router_hours was not filled.");
    }

    private static long Scalar(LlmTelemetryDb db, string sql)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private string HourJson(long ts)
    {
        var latency = new LogHistogram();
        for (int i = 0; i < 40; i++) latency.Add(random.Next(200, 90_000));
        int up = random.Next(40, 55), degraded = random.Next(3), down = random.Next(3);
        var hour = new LlmRouterHour
        {
            Ts = ts, Up = up, Degraded = degraded, Down = down, NoData = 60 - up - degraded - down, ProbeOk = 58, ProbeFail = random.Next(3), ProbeMsSum = random.Next(9_000),
            LatencyHist = LlmRouterHealth.Encode(latency),
        };
        foreach (string gauge in new[] { "inFlight", "queued", "slotsBusy", "waiting", "requestsInWindow", "tokensInWindow", "coolOffSeconds", "warmCohort", "residents" })
            hour.Gauges[gauge] = random.Next(1_000);
        return JsonConvert.SerializeObject(hour);
    }

    private LlmCallRecord Call(long id, long at) => new()
    {
        Id = id, StartedMs = at - 4_000, EndedMs = at, Service = "Service", Lane = "lane" + random.Next(20), Kind = "tool", Router = LlmRouterIds.AIRouter, ModelServed = "m",
        Outcome = LlmOutcome.Ok, Attempts = 1, PromptTokens = random.Next(1_000, 200_000), CompletionTokens = random.Next(50, 4_000), TotalMs = random.Next(500, 60_000), ProviderMs = random.Next(500, 50_000),
        AttemptLog = new() { new(LlmRouterIds.AIRouter, LlmOutcome.Ok, 200, 0, 900) },
    };

    public async Task RunAsync(int iteration) => last = await (Task<object>)view.Invoke(null, [llm])!;

    public Task<string> OutputDigestAsync()
    {
        var json = JObject.FromObject(last);
        json.Remove("asOf");
        return Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(json.ToString())));
    }

    public async Task CleanupAsync()
    {
        await ledger.DisposeAsync();
        protector.Dispose();
        SqliteConnection.ClearAllPools();
    }
}
