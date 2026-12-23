using System.Collections.Specialized;
using System.Reflection;
using System.Text;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.KliveLLM.Telemetry;

namespace Omnipotent.Benchmarks;

/// <summary>A generated call ledger: 40 days, 20 lanes of which the last has one call in 2,000, and 2% failures.</summary>
internal static class LlmCallsData
{
    public const int Calls = 120_000;
    private const long Span = 40L * 86_400_000;

    public static LlmTelemetryDb Create(string directory, Random random, long now)
    {
        var db = new LlmTelemetryDb(Path.Combine(directory, "klivellm.db"));
        db.Migrate();
        for (int from = 0; from < Calls; from += 2_000)
        {
            var batch = new LlmTelemetryDb.Batch();
            for (int i = from; i < from + 2_000; i++) batch.Calls.Add(Call(random, i + 1, now - Span + i * (Span / Calls)));
            db.Write(batch);
        }
        return db;
    }

    public static LlmCallRecord Call(Random random, long id, long ended)
    {
        int pick = random.Next(2_000), lane = pick == 0 ? 19 : pick < 1_200 ? 0 : 1 + pick % 18;
        string outcome = random.Next(50) == 0 ? LlmOutcome.Unavailable : LlmOutcome.Ok;
        var attempts = new List<LlmAttempt>();
        for (int i = random.Next(3); i >= 0; i--) attempts.Add(new LlmAttempt(LlmRouterIds.AIRouter, outcome, 200, random.Next(5_000), random.Next(60_000)));
        return new LlmCallRecord
        {
            Id = id, StartedMs = ended - 4_000, EndedMs = ended, Service = "Service" + lane % 6, Lane = "lane" + lane, Subject = "steward-" + random.Next(30), SessionId = "session-" + random.Next(3_000),
            Operation = "A turn of the work this lane does", Kind = "tool", Router = LlmRouterIds.AIRouter, RouterName = "AIRouter", Provider = "provider", ModelRequested = "Qwen3.8", ModelServed = "Qwen3.8",
            Outcome = outcome, Attempts = attempts.Count, PromptTokens = random.Next(1_000, 200_000), CompletionTokens = random.Next(50, 4_000), TotalMs = random.Next(500, 60_000), ProviderMs = random.Next(500, 50_000),
            Error = outcome == LlmOutcome.Ok ? null : "The router answered 503: no capacity.", AttemptLog = attempts,
        };
    }

    /// <summary>
    /// Waits until a started ledger has done its start-up work, so every version is measured over the same quiet one:
    /// the writer's first upkeep (it prunes, then ANALYZE makes sqlite_stat1) and, where the version under test has them,
    /// the counts table and the call indexes it builds beside the writer. Then empties the write-ahead log all that left.
    /// </summary>
    public static async Task QuietAsync(LlmTelemetryDb db)
    {
        var done = new List<string> { "SELECT COUNT(*) > 0 FROM sqlite_master WHERE name = 'sqlite_stat1';" };
        if (typeof(LlmTelemetryDb).GetMethod("FillRouterHours") != null) done.Add("SELECT COUNT(*) > 0 FROM router_hours WHERE router = '';");
        if (typeof(LlmTelemetryDb).GetMethod("BuildCallIndexes") != null) done.Add("SELECT COUNT(*) = 2 FROM sqlite_master WHERE name IN ('ix_calls_lane', 'ix_calls_failed');");
        var waited = System.Diagnostics.Stopwatch.StartNew();
        foreach (string sql in done)
            while (Scalar(db, sql) == 0)
            {
                if (waited.Elapsed > TimeSpan.FromSeconds(60)) throw new InvalidOperationException("The ledger's start-up work did not end: " + sql);
                await Task.Delay(50);
            }
        // Whoever made the last of it holds this lock until it is over.
        await db.WriteLock.WaitAsync();
        try { Scalar(db, "PRAGMA wal_checkpoint(TRUNCATE);"); }
        finally { db.WriteLock.Release(); }
    }

    public static long Scalar(LlmTelemetryDb db, string sql)
    {
        using var conn = db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}

/// <summary>GET /klivellm/calls as the page asks it: "newest" (50), a quiet "lane" (12), that lane's failures ("lane-failed", 8) and all "failed" (50), over 30 days.</summary>
public sealed class LlmCallsListBenchmark(string list) : IBenchmark
{
    private LlmTelemetry ledger = null!;
    private MethodInfo filter = null!;
    private List<LlmCallRecord> last = null!;

    public string Name => "klivellm/calls/" + list;
    public string DataSize => $"{LlmCallsData.Calls:N0} calls over 40 days in 20 lanes, 2% failed";
    public int WarmIterations => 40;

    public async Task SetupAsync(string workDirectory)
    {
        var db = LlmCallsData.Create(workDirectory, new Random(42), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        ledger = new LlmTelemetry(db);
        ledger.Start();
        await LlmCallsData.QuietAsync(db);
        filter = typeof(KliveLLMRoutes).GetMethod("CallFilter", BindingFlags.Static | BindingFlags.NonPublic)!;
    }

    public Task RunAsync(int iteration)
    {
        var query = new NameValueCollection { ["range"] = "30d", ["limit"] = list switch { "lane" => "12", "lane-failed" => "8", _ => "50" } };
        if (list.StartsWith("lane")) query["lane"] = "Service1/lane19";
        if (list.EndsWith("failed")) query["failed"] = "1";
        last = ledger.Db.QueryCalls((LlmCallFilter)filter.Invoke(null, [query, ledger])!, out _);
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync()
        => Task.FromResult($"{last.Count} calls, " + Harness.Digest(Encoding.UTF8.GetBytes(string.Join("\n", last.Select(c =>
            $"{c.Id} {c.Service}/{c.Lane} {c.Subject} {c.SessionId} {c.Operation} {c.Router} {c.ModelServed} {c.Outcome} {c.Attempts} {c.PromptTokens} {c.CompletionTokens} {c.TotalMs} {c.ProviderMs} {c.Error}")))));

    public async Task CleanupAsync()
    {
        await ledger.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }
}

/// <summary>Writing 200 calls to a long ledger: what its indexes cost each write.</summary>
public sealed class LlmCallsWriteBenchmark : IBenchmark
{
    private readonly Random random = new(42);
    private readonly List<LlmTelemetryDb.Batch> batches = [];
    private LlmTelemetry ledger = null!;

    public string Name => "klivellm/calls/write-200";
    public string DataSize => $"{LlmCallsData.Calls:N0} calls already there";
    public int WarmIterations => 60;

    public async Task SetupAsync(string workDirectory)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var db = LlmCallsData.Create(workDirectory, random, now);
        ledger = new LlmTelemetry(db);
        ledger.Start();
        await LlmCallsData.QuietAsync(db);
        for (int b = 0; b <= WarmIterations; b++)
        {
            var batch = new LlmTelemetryDb.Batch();
            for (int i = 0; i < 200; i++) batch.Calls.Add(LlmCallsData.Call(random, LlmCallsData.Calls + b * 200 + i + 1, now + b * 200 + i));
            batches.Add(batch);
        }
    }

    public Task RunAsync(int iteration)
    {
        ledger.Db.Write(batches[iteration]);
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync()
        => Task.FromResult($"{LlmCallsData.Scalar(ledger.Db, "SELECT COUNT(*) FROM calls;")} calls, {LlmCallsData.Scalar(ledger.Db, "SELECT SUM(prompt) FROM calls WHERE outcome <> 'ok';")} tokens in failed ones");

    public async Task CleanupAsync()
    {
        await ledger.DisposeAsync();
        SqliteConnection.ClearAllPools();
    }
}
