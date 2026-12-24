using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Benchmarks;

/// <summary>
/// The search index over the logs of 31 made-up Stewards. The n-th largest has 1/n of the events of the largest, which
/// is a quarter of all; their rows are mixed in the table as they would arrive. Most events are a sentence or two, one
/// in ten about 1 KB, and a few words are in most of them, as in a real log.
/// </summary>
/// <param name="events">How many events are indexed at the start.</param>
public abstract class StewardLogIndexBenchmark(int events) : IBenchmark
{
    protected const int Stewards = 31;
    /// <summary>Words of the made-up logs that stand in a few hundred events or none.</summary>
    protected const string Rare = "rareword17 rareword4";
    protected const string Query = "steward plan customer result status check report update market price message product website sales order week word7 word90 word401 word777 word1300 word2100 word3500 word3999";
    private static readonly string[] Common = Query.Split(' ')[..16];

    protected StewardRetrievalIndex Index = null!;
    protected readonly StringBuilder Output = new();

    public abstract string Name { get; }
    public virtual string DataSize => $"{events:N0} events, {Stewards} Stewards";
    public virtual int WarmIterations => 5;
    public abstract Task RunAsync(int iteration);

    /// <summary>The n-th largest Steward, from 1.</summary>
    protected static string Id(int steward) => $"bench-{steward:00}";

    protected static List<StewardRetrievalIndex.RetrievalHit> Search(StewardRetrievalIndex index, string steward) => index.Search(steward, Query);

    protected static string Describe(IEnumerable<StewardRetrievalIndex.RetrievalHit> hits) =>
        string.Join(';', hits.Select(h => $"{h.Sequence}:{h.Score.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)}")) + "\n";

    public virtual Task SetupAsync(string workDirectory)
    {
        OmniPaths.GlobalPaths.DemiurgeDirectory = workDirectory;
        long start = Stopwatch.GetTimestamp();
        Index = new StewardRetrievalIndex(new StewardEventLogStore(_ => { })); // makes the tables
        Fill(Path.Combine(workDirectory, "retrieval.sqlite"));
        Console.WriteLine($"{Name}: {events:N0} events indexed in {Stopwatch.GetElapsedTime(start).TotalSeconds:F0} s (not timed)");
        return Task.CompletedTask;
    }

    private void Fill(string path)
    {
        var random = new Random(1);
        double[] upTo = new double[Stewards];
        for (int i = 0; i < Stewards; i++) upTo[i] = (i == 0 ? 0 : upTo[i - 1]) + 1.0 / (i + 1);
        long[] sequence = new long[Stewards];
        using var conn = new SqliteConnection("Data Source=" + path);
        conn.Open();
        void Run(string sql) { using var cmd = conn.CreateCommand(); cmd.CommandText = sql; cmd.CommandTimeout = 600; cmd.ExecuteNonQuery(); }

        // The full-text index is built at the end in one go; the trigger comes back as it was.
        using (var read = conn.CreateCommand())
        {
            read.CommandText = "SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = 'steward_events_ai'";
            string trigger = (string)read.ExecuteScalar()!;
            Run("PRAGMA synchronous=OFF; DROP TRIGGER steward_events_ai;");
            for (int done = 0; done < events;)
            {
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO steward_events(steward_id, sequence, event_id, type, timestamp_utc, body, snippet) VALUES($s, $q, $e, 'status', $t, $b, $n)";
                foreach (string name in new[] { "$s", "$q", "$e", "$t", "$b", "$n" }) cmd.Parameters.Add(new SqliteParameter(name, ""));
                cmd.Prepare();
                for (int i = 0; i < 50_000 && done < events; i++, done++)
                {
                    double at = random.NextDouble() * upTo[^1];
                    int steward = Array.FindIndex(upTo, u => at < u);
                    string body = Body(random);
                    cmd.Parameters[0].Value = Id(steward + 1);
                    cmd.Parameters[1].Value = ++sequence[steward];
                    cmd.Parameters[2].Value = done.ToString("x32");
                    cmd.Parameters[3].Value = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(20L * done).ToString("O");
                    cmd.Parameters[4].Value = body;
                    cmd.Parameters[5].Value = body.Length <= 400 ? body : body[..400] + "…";
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            Run("INSERT INTO steward_event_fts(steward_event_fts) VALUES('rebuild');");
            Run(trigger);
        }
        Run("INSERT INTO steward_retrieval_cursors(steward_id, contiguous_sequence) SELECT steward_id, MAX(sequence) FROM steward_events GROUP BY steward_id;");
        Run("PRAGMA wal_checkpoint(TRUNCATE);");
        conn.Close();
        SqliteConnection.ClearAllPools(); // the search opens its own, with nothing in memory
    }

    private static readonly Random rareWords = new(2);

    private static string Body(Random random)
    {
        var text = new StringBuilder("status commander");
        int length = random.Next(10) == 0 ? 1_000 : 120 + random.Next(180);
        while (text.Length < length)
        {
            text.Append(' ');
            if (rareWords.Next(20_000) == 0) text.Append("rareword").Append(rareWords.Next(40));
            else if (random.Next(4) == 0) text.Append(Common[random.Next(Common.Length)]);
            else text.Append("word").Append((int)(4_000 * Math.Pow(random.NextDouble(), 2)));
        }
        return text.ToString();
    }

    public virtual Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(Output.ToString())));
    public Task CleanupAsync() { SqliteConnection.ClearAllPools(); return Task.CompletedTask; }
}

/// <summary>The search a wake's brief makes, with nothing to catch up on.</summary>
/// <param name="steward">1 is the Steward with the most events, 31 the one with the fewest.</param>
/// <param name="atOnce">Wakes that search at the same time, each for its own Steward, from <paramref name="steward"/> on.</param>
/// <param name="rare">Search for words that few events hold instead of the common ones of a brief.</param>
public sealed class StewardLogSearchBenchmark(int steward, int atOnce = 1, int events = 850_000, bool rare = false) : StewardLogIndexBenchmark(events)
{
    public override string Name => $"demiurge/log-search/search-steward-{steward}-x{atOnce}{(rare ? "-rare" : "")}";

    public override async Task RunAsync(int iteration)
    {
        var found = await Task.WhenAll(Enumerable.Range(0, atOnce).Select(i => Task.Run(() => Index.Search(Id((steward - 1 + i) % Stewards + 1), rare ? Rare : Query))));
        Output.Clear();
        foreach (var hits in found) Output.Append(Describe(hits));
    }
}

/// <summary>EnsureFresh alone, for a Steward whose last 500 events are in its log and not yet in the index.</summary>
public sealed class StewardLogCatchUpBenchmark(int events = 850_000) : StewardLogIndexBenchmark(events)
{
    private const int Behind = 500;

    public override string Name => "demiurge/log-search/catch-up";
    public override string DataSize => $"{Behind} new events, {base.DataSize} indexed";

    public override Task SetupAsync(string workDirectory)
    {
        for (int i = 0; i <= WarmIterations; i++)
        {
            string late = "late-" + i;
            Directory.CreateDirectory(Path.Combine(workDirectory, "EventLog"));
            using var file = new StreamWriter(Path.Combine(workDirectory, "EventLog", late + ".log.jsonl"), false, new UTF8Encoding(false));
            for (int n = 1; n <= Behind; n++)
                file.Write(JsonConvert.SerializeObject(new StewardEvent
                {
                    Sequence = n, EventID = n.ToString("x32"), StewardID = late, Author = "commander", Type = StewardEventTypes.Status,
                    Timestamp = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(n),
                    Text = $"customer report {n} word{n % 50} " + new string('x', 200),
                }) + "\r\n");
        }
        return base.SetupAsync(workDirectory);
    }

    public override Task RunAsync(int iteration)
    {
        Index.EnsureFresh("late-" + iteration);
        return Task.CompletedTask;
    }

    public override Task<string> OutputDigestAsync()
    {
        for (int i = 0; i <= WarmIterations; i++) Output.Append(Describe(Search(Index, "late-" + i)));
        return base.OutputDigestAsync();
    }
}
