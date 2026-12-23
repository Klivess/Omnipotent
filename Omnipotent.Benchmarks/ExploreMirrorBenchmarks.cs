using System.Security.Cryptography;
using System.Text;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Explore;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Llm;
using Omnipotent.Services.OmniscienceV3.Ml.Encoders;
using Omnipotent.Services.OmniscienceV3.Modules.Classification;
using Omnipotent.Services.OmniscienceV3.Modules.Explore;
using Omnipotent.Services.OmniscienceV3.Modules.Rollups;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Benchmarks;

/// <summary>The Explore mirror's five-minute engine pass, with the knowledge layer's facts dataset offered as in production.</summary>
public sealed class ExploreEnginePassBenchmark : IBenchmark
{
    private const int Hits = 20_000, Facts = 50_000, Runs = 5_000, Jobs = 90_000, Notes = 5_000;
    private readonly FixedClock clock = new(1_750_000_000_000);
    private V3Runtime runtime = null!;
    private ExploreModule explore = null!;

    public string Name => "data/v3-explore/engine-pass";
    public string DataSize => $"{Hits:N0} concept hits, {Facts:N0} facts, {Runs:N0} tactic runs, {Jobs:N0} jobs, {Notes:N0} rows of a module without a change column";
    public int WarmIterations => 15;

    public async Task SetupAsync(string workDirectory)
    {
        var modules = new List<IIntelModule> { new ClassificationModule(), new RollupModule(), new FactsModule() };
        explore = new ExploreModule(() => modules);
        modules.Add(explore);
        runtime = await V3Runtime.StartAsync(new V3RuntimeOptions
        {
            Paths = new StorePaths(workDirectory), Clock = clock, LlmClient = new NoLlm(), Log = _ => { }, LogError = (m, ex) => Console.Error.WriteLine(m + " " + ex),
            Kernel = new KernelOptions { StartWorkers = false, StartLoop = false },
            Modules = modules,
            Encoder = new HashingTextEncoder(64),
        });
        static string Count(int n) => $"WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {n - 1})";
        await runtime.Stores.Corpus.WriteAsync((c, tx) =>
        {
            c.Exec(tx, $"{Count(500)} INSERT INTO identities(identity_id, platform, platform_user_id, person_id, kind, first_seen_ms, last_seen_ms) SELECT 'discord:u' || i, 'discord', 'u' || i, 'person-' || i, 'user', 0, 0 FROM n");
            c.Exec(tx, $"""
                {Count(Hits)}
                INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, guild_id, author_identity_id, sent_at_ms, time_quality, order_key, current_version, content,
                    first_source_kind, best_source_id, best_source_rank, ingested_at_ms, ingest_seq)
                SELECT printf('discord:%019d', 1000000000000000000 + i), 'discord', 'm' || i, 'discord:c' || (i % 200), 'discord:g' || (i % 10), 'discord:u' || (i % 500), 1700000000000 + i * 1000, 0, i, 1,
                    'an ordinary message of a few words, number ' || i, 'live', 'bench', 0, 0, i FROM n
                """);
        });
        await runtime.Stores.Intel.WriteAsync((c, tx) =>
        {
            c.Exec(tx, $"{Count(5)} INSERT INTO classify_concepts(concept_id, name, examples_json, state, created_by, created_at_ms, updated_at_ms) SELECT 'k' || i, 'Concept ' || i, '[]', 'active', 'bench', 0, 0 FROM n");
            c.Exec(tx, $"""
                {Count(Hits)}
                INSERT INTO labels(item_kind, item_id, item_version, task, label, probability, model, model_version, as_of_ms, source_seq)
                SELECT 'message', printf('discord:%019d', 1000000000000000000 + i), 1, 'concept:k' || (i % 5), 'yes', 0.5 + (i % 50) / 100.0, 'bench', '1', 0, 0 FROM n
                """);
            c.Exec(tx, $"""
                {Count(Facts)}
                INSERT INTO assertions(assertion_id, natural_key, subject_kind, subject_id, attribute, attr_class, value_json, value_text, recorded_at_ms, status, module_id, module_version, source_seq, probability)
                SELECT 'assertion-' || i, 'key-' || i, 'person', 'person-' || (i % 500), 'attribute-' || (i % 80), 'plain', json_object('text', 'the value of fact number ' || i), 'the value of fact number ' || i,
                    1700000000000 + i, 'stated', 'deduction', 1, 0, 0.8 FROM n
                """);
            c.Exec(tx, $"""
                {Count(Runs)}
                INSERT INTO tactic_runs(run_id, tactic_key, tactic_version, actor, state, input_json, watermark_seq, created_at_ms, started_at_ms, finished_at_ms, outputs_json)
                SELECT printf('run-%06d', i), 'tactic-' || (i % 60), 1, 'bench', 'succeeded', json_object(), 0, 1700000000000 + i, 1700000000000 + i, 1700000001000 + i * 2, hex(zeroblob(500)) FROM n
                """);
            c.Exec(tx, $"""
                {Count(Jobs)}
                INSERT INTO jobs(module_id, kind, priority, lane, state, attempts, max_attempts, not_before_ms, created_at_ms, started_at_ms, finished_at_ms)
                SELECT 'module-' || (i % 20), 'kind-' || (i % 40), 100, 'cpu', 'succeeded', 1, 5, 0, 1700000000000 + i, 1700000000000 + i, 1700000000500 + i FROM n
                """);
            c.Exec(tx, $"{Count(Notes)} INSERT INTO bench_facts SELECT 'note-' || i, 1700000000000 + i, 'person-' || (i % 500), 'attribute-' || (i % 80), 0.5 FROM n");
        });
        await PassAsync(); // the first copy is written by any version: what is timed is the pass after it
    }

    public Task RunAsync(int iteration) => PassAsync();

    private async Task PassAsync()
    {
        clock.Advance(TimeSpan.FromMinutes(5));
        var job = new JobRecord(1, ExploreModule.ModuleId, "engine", null, null, null, 60, Lane.Cpu, "leased", 1, 5, 0, null, null, null, null, null, null, null, clock.NowMs, clock.NowMs, null, null, null);
        await explore.ExecuteAsync(new JobContext(job, clock, CancellationToken.None, _ => Task.FromResult(true)));
    }

    /// <summary>Every row of every table a query can read.</summary>
    public Task<string> OutputDigestAsync()
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var connection = explore.OpenReader();
        foreach (string table in new[] { "concepts", "tactic_runs", "jobs", "x_knowledge_assertions" })
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {table} ORDER BY 1";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                for (int i = 0; i < reader.FieldCount; i++)
                    sha.AppendData(Encoding.UTF8.GetBytes((reader.IsDBNull(i) ? "null" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)) + "|"));
        }
        return Task.FromResult(Convert.ToHexString(sha.GetHashAndReset())[..16]);
    }

    public async Task CleanupAsync() => await runtime.DisposeAsync();

    private sealed class FactsModule : IntelModuleBase, IExploreSourceProvider
    {
        public override ModuleManifest Manifest { get; } = new()
        {
            Id = "bench_facts", Version = 1, Title = "Facts",
            Datasets = new[]
            {
                new DatasetDescriptor("knowledge.assertions", "Facts",
                    new DimensionBinding[] { new("time.occurred", "at_ms"), new("person.subject", "person_id"), new("content.attribute", "attribute"), new("prov.confidence", "score") },
                    new MeasureDescriptor[] { new("count", "Facts", "count", null) }, "fact", "omniscience.persons.read", MinorFiltered: true),
            },
        };

        public override IReadOnlyList<Migration> IntelMigrations { get; } = new[]
        {
            new Migration("bench_facts", 1, "facts", "CREATE TABLE bench_facts(fact_id TEXT PRIMARY KEY, at_ms INTEGER, person_id TEXT, attribute TEXT, score REAL);"),
        };

        public IReadOnlyList<ExploreSource> ExploreSources { get; } = new[] { new ExploreSource("knowledge.assertions", "bench_facts", "fact_id", "at_ms") };

        public override Task<string?> ExecuteAsync(JobContext job) => Task.FromResult<string?>(null);
    }

    private sealed class NoLlm : ILlmClient
    {
        public Task<LlmResult> QueryAsync(LlmRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task<ModelContextInfo> GetContextAsync(string? model, CancellationToken ct) => throw new NotSupportedException();
        public void EndSession(string sessionKey) { }
    }
}
