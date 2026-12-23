using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.KliveRAG;
using Omnipotent.Services.KliveRAG.Connectors;

namespace Omnipotent.Benchmarks;

/// <summary>Documents going through the index's one write path, without a masker or a model.</summary>
public abstract class KliveRAGIndexBenchmark : IBenchmark
{
    protected KliveRAGDb Db = null!;
    protected RagIndexWriter Writer = null!;

    public abstract string Name { get; }
    public abstract string DataSize { get; }
    public virtual int WarmIterations => 5;

    public virtual Task SetupAsync(string workDirectory)
    {
        Db = new KliveRAGDb(Path.Combine(workDirectory, "rag.db"));
        Db.Migrate();
        Writer = new RagIndexWriter(Db);
        return Task.CompletedTask;
    }

    public abstract Task RunAsync(int iteration);

    public Task<string> OutputDigestAsync()
    {
        var rows = new StringBuilder();
        using var conn = Db.Open();
        foreach (string sql in new[]
        {
            "SELECT doc_id || ' ' || content_hash FROM rag_documents ORDER BY doc_id",
            "SELECT rowid || ' ' || chunk_id || ' ' || content_hash FROM rag_chunks ORDER BY rowid",
            "SELECT connector || ' ' || watermark FROM rag_cursors ORDER BY connector",
        })
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read()) rows.Append(r.GetString(0)).Append('\n');
        }
        return Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(rows.ToString())));
    }

    public Task CleanupAsync()
    {
        SqliteConnection.ClearAllPools();
        return Task.CompletedTask;
    }
}

/// <summary>2,000 documents indexed again, either as they are or each with a new last paragraph.</summary>
public sealed class KliveRAGReindexBenchmark(bool changed) : KliveRAGIndexBenchmark
{
    private static readonly string Body = string.Concat(Enumerable.Range(0, 90).Select(i => $"Paragraph {i} says what the scheduler does with a job of its kind.\n\n"));

    public override string Name => "data/kliverag/reindex-2000-" + (changed ? "changed" : "unchanged");
    public override string DataSize => "2,000 documents of about 6 KB" + (changed ? ", the last paragraph of each new" : ", none changed");

    public override async Task SetupAsync(string workDirectory)
    {
        await base.SetupAsync(workDirectory);
        await UpsertAll(-1);
    }

    public override Task RunAsync(int iteration) => UpsertAll(changed ? iteration : -1);

    private async Task UpsertAll(int version)
    {
        for (int i = 0; i < 2000; i++)
        {
            string text = $"Document {i}.\n\n{Body}Version {version}.";
            await Writer.UpsertAsync(new RagDocument
            {
                DocId = "doc:" + i, Source = RagSource.RepoDocs, Title = "t", Content = text, ContentHash = RagChunker.Hash(text), CreatedAtUnixMs = 1,
            });
        }
    }
}

/// <summary>One more message in a conversation of 5,000 turns: every stored chunk is matched to its new text.</summary>
public sealed class KliveRAGLongConversationBenchmark : KliveRAGIndexBenchmark
{
    private readonly List<string> turns = Enumerable.Range(0, 5000).Select(i => $"User: question {i}\n\nAgent: the answer to question {i}").ToList();

    public override string Name => "data/kliverag/reindex-long-conversation";
    public override string DataSize => "one conversation of 5,000 turns, one added";
    public override int WarmIterations => 10;

    public override async Task SetupAsync(string workDirectory)
    {
        await base.SetupAsync(workDirectory);
        await RunAsync(-1);
    }

    public override Task RunAsync(int iteration)
    {
        turns.Add("Agent: note " + iteration);
        string text = string.Join("\n\n", turns);
        return Writer.UpsertAsync(new RagDocument
        {
            DocId = "conversation", Source = RagSource.AgentConversations, Title = "t", Content = text, ContentHash = RagChunker.Hash(text),
            CreatedAtUnixMs = 1, PreChunks = turns.ToList(),
        });
    }
}

/// <summary>The first catch-up of a Steward with 2,000 messages; each run brings a Steward of its own.</summary>
public sealed class KliveRAGStewardCatchUpBenchmark : KliveRAGIndexBenchmark
{
    private string staged = "", logs = "";
    private DemiurgeEventConnector connector = null!;

    public override string Name => "data/kliverag/steward-catch-up-2000";
    public override string DataSize => "2,000 new events of about 200 characters";

    public override async Task SetupAsync(string workDirectory)
    {
        await base.SetupAsync(workDirectory);
        OmniPaths.GlobalPaths.DemiurgeDirectory = workDirectory;
        var store = new StewardEventLogStore(_ => { });
        logs = Path.Combine(workDirectory, "EventLog");
        staged = Path.Combine(workDirectory, "staged");
        Directory.CreateDirectory(staged);
        for (int steward = 0; steward <= WarmIterations; steward++)
        {
            using var file = new StreamWriter(Path.Combine(staged, steward.ToString()), false, new UTF8Encoding(false));
            for (int i = 1; i <= 2000; i++)
                file.Write(JsonConvert.SerializeObject(new StewardEvent
                {
                    Sequence = i, EventID = i.ToString("x32"), StewardID = "bench" + steward, Author = "commander",
                    Timestamp = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i), Type = StewardEventTypes.AgentMessage,
                    Text = $"Message {i}: " + string.Concat(Enumerable.Repeat("the job is done and its result is saved. ", 5)),
                }) + "\r\n");
        }
        var demiurge = (Demiurge)RuntimeHelpers.GetUninitializedObject(typeof(Demiurge));
        typeof(Demiurge).GetProperty("EventLog", BindingFlags.Instance | BindingFlags.Public)!.SetValue(demiurge, store);
        connector = new DemiurgeEventConnector(Writer, _ => { }, () => Task.FromResult<Demiurge?>(demiurge));
    }

    public override Task RunAsync(int iteration)
    {
        File.Move(Path.Combine(staged, iteration.ToString()), Path.Combine(logs, $"bench{iteration}.log.jsonl"));
        return connector.RunIncrementalAsync(CancellationToken.None);
    }
}
