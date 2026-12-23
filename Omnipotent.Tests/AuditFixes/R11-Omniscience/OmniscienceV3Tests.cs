using System.Collections.Specialized;
using System.Text.Json;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Api;
using Omnipotent.Services.OmniscienceV3.Ingest;
using Omnipotent.Services.OmniscienceV3.Ingest.Media;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Kernel.Tactics;
using Omnipotent.Services.OmniscienceV3.Llm;
using Omnipotent.Services.OmniscienceV3.Ml;
using Omnipotent.Services.OmniscienceV3.Ml.Vectors;
using Omnipotent.Services.OmniscienceV3.Ml.Vision;
using Omnipotent.Services.OmniscienceV3.Modules.Transforms;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Legacy;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;
using Omnipotent.Tests.OmniscienceV3.WsC;
using SkiaSharp;
using static Omnipotent.Tests.Profiles.AccessEvaluatorTests;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using LegacyDb = Omnipotent.Services.OmniscienceCapture.OmniscienceDb;

namespace Omnipotent.Tests.AuditFixes.R11Omniscience;

/// <summary>Forgotten people in stored payloads (I0244), playbook permissions (I0156), the image index (I0222) and bundle text (I0275).</summary>
public sealed class OmniscienceV3Tests : IAsyncLifetime
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_r11_" + Guid.NewGuid().ToString("N"));
    private readonly FixedClock clock = new(Instant.FromUtc(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc)));
    private V3Runtime? rt;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (rt != null) await rt.DisposeAsync();
        try { Directory.Delete(root, true); }
        catch (Exception ex) when (ex is IOException or DirectoryNotFoundException) { /* lingering handle on Windows; unique temp dir */ }
    }

    // ── I0244 ──

    /// <summary>Someone else's message that mentions the forgotten account (555) and quotes its text.</summary>
    private static string Payload(string version) => """
        {"id":"31","author":{"id":"200","username":"alice"},"content":"@V","mentions":[{"id":"555","username":"gone-name"},{"id":"300","username":"bobby"}],
         "referenced_message":{"id":"30","author":{"id":"555","username":"gone-name"},"content":"their old words"}}
        """.Replace("@V", version);

    private static void AssertScrubbed(string? stored, string version)
    {
        using var doc = JsonDocument.Parse(stored!);
        Assert.Equal(version, doc.RootElement.GetProperty("content").GetString());
        Assert.Equal("bobby", Assert.Single(doc.RootElement.GetProperty("mentions").EnumerateArray()).GetProperty("username").GetString());
        Assert.DoesNotContain("555", stored);
        Assert.DoesNotContain("gone-name", stored);
        Assert.DoesNotContain("their old words", stored);
    }

    [Fact]
    public async Task AMessageThatNamesAForgottenPerson_IsStoredWithoutThem_AlsoWhenEditedOrReadAgain()
    {
        await using var stores = await OmniscienceStores.OpenAsync(new StorePaths(Path.Combine(root, "v3")), clock);
        var gone = new ForgottenSet(new(StringComparer.Ordinal) { "discord:555" }, new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        var import = new IngestSource("import:test", "discord", "import", "Export", IngestSource.ImportRank);
        var bot = new IngestSource("bot:test", "discord", "bot", "Bot", IngestSource.PlatformRank);
        long at = clock.NowMs - 60_000;
        async Task<string?> Store(IngestSource source, string text, long? editedAt, ForgottenSet? forgotten)
        {
            await stores.Corpus.WriteAsync((c, tx) =>
            {
                using var w = new CorpusWriter(c, tx, source, SourceKinds.Live, clock.NowMs, forgotten);
                w.Message(new IngestMessage
                {
                    PlatformMessageId = "31", Conversation = new IngestConversation("discord", "9", ConversationKinds.GroupDm), Author = new IngestIdentity("discord", "200", "alice"),
                    SentAtMs = at, OrderKey = at, Content = text, EditedAtMs = editedAt, RawJson = Payload(text),
                });
                return w.Complete();
            });
            using var read = stores.Corpus.OpenRead();
            return read.Scalar<string>(null, "SELECT raw_json FROM messages WHERE message_id='discord:31'");
        }

        AssertScrubbed(await Store(import, "first", null, gone), "first");
        AssertScrubbed(await Store(bot, "first", null, gone), "first");            // the platform's own payload replaces the export's
        AssertScrubbed(await Store(bot, "second", at + 5_000, gone), "second");    // an edit
        Assert.Contains("gone-name", await Store(bot, "third", at + 9_000, null)); // nobody forgotten: kept as it came
    }

    [Fact]
    public async Task TheOldDatabasesImport_LeavesForgottenPeopleOutOfOthersPayloads()
    {
        Directory.CreateDirectory(root);
        string legacyPath = Path.Combine(root, "omniscience.db");
        var legacy = new LegacyDb(legacyPath);
        legacy.Migrate();
        long at = clock.NowMs - 60_000;
        using (var c = legacy.Open())
        {
            c.Exec(null, "INSERT INTO persons(person_id, display_name, created_at, updated_at) VALUES('p','Alice',0,0)");
            c.Exec(null, "INSERT INTO platform_identities(identity_id, person_id, platform, platform_user_id, platform_username) VALUES('i','p','discord','200','alice')");
            c.Exec(null, "INSERT INTO conversations(conversation_id, platform, kind, channel_id) VALUES('discord:9','discord','guild_channel','9')");
            c.Exec(null, "INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, author_identity_id, sent_at, content, raw_json, captured_at) VALUES('discord:31','discord','31','discord:9','i',$t,'old',$r,$t)",
                ("$t", at), ("$r", Payload("old")));
        }
        await using var stores = await OmniscienceStores.OpenAsync(new StorePaths(Path.Combine(root, "v3")), clock);
        await stores.Operator.WriteAsync((c, tx) => Forgotten.Add(c, tx, new[] { "discord:555" }, Array.Empty<string>(), Array.Empty<string>(), clock.NowMs));
        using (var db = LegacyDatabase.OpenReadOnly(legacyPath))
            await new LegacyImporter(stores, clock, TimeZoneInfo.Utc, _ => { }).RunAsync(db, LegacyImportMode.Snapshot, null, default);

        using (var read = stores.Corpus.OpenRead())
            AssertScrubbed(read.Scalar<string>(null, "SELECT raw_json FROM messages WHERE message_id='discord:31'"), "old");
        TestSqlitePools.ClearUnder(legacyPath);
    }

    // ── I0156 ──

    private sealed class NoLlm : ILlmClient
    {
        public Task<LlmResult> QueryAsync(LlmRequest request, CancellationToken ct) => throw new InvalidOperationException("No LLM here.");
        public Task<ModelContextInfo> GetContextAsync(string? model, CancellationToken ct) => throw new InvalidOperationException("No LLM here.");
        public void EndSession(string sessionKey) { }
    }

    private sealed class TestTactics : IntelModuleBase
    {
        public override ModuleManifest Manifest { get; } = new() { Id = "test.r11", Version = 1, Title = "Test tactics" };
        public override Task<string?> ExecuteAsync(JobContext job) => Task.FromResult<string?>(null);
        public override IReadOnlyList<ITactic> Tactics => new ITactic[] { new One("test.open", OmnisciencePerms.PersonsRead.Key), new One("test.engine", OmniscienceV3Perms.EngineManage.Key) };

        private sealed class One(string key, string permission) : TacticBase
        {
            public override TacticDescriptor Descriptor { get; } = new()
            {
                Key = key, Code = "T", Title = key, Category = TacticCategory.Inquiry, Accepts = new[] { SelectionKind.Person }, MinSelections = 0, MaxSelections = 1,
                Outputs = new[] { TacticOutputKind.Answer }, RequiredPermission = permission,
            };

            public override Task<IReadOnlyList<TacticOutput>> RunAsync(TacticRunContext context) => Task.FromResult<IReadOnlyList<TacticOutput>>(Array.Empty<TacticOutput>());
        }
    }

    private readonly Dictionary<string, HashSet<string>> holds = new(StringComparer.Ordinal);
    private bool profilesLoaded = true;

    private Func<string, bool>? PermissionsOf(string actor)
    {
        if (ApiBody.ActorUserId(actor) is not { } id) return null;
        if (!profilesLoaded) throw new JobFailureException(ErrorClass.Transient, "not loaded") { DeferFor = TimeSpan.FromSeconds(15) };
        return key => holds.TryGetValue(id, out var keys) && keys.Contains(key);
    }

    private static HashSet<string> All() => new(StringComparer.Ordinal) { OmniscienceV3Perms.TacticsRun.Key, OmnisciencePerms.PersonsRead.Key, OmniscienceV3Perms.EngineManage.Key };

    private async Task<PlaybookEngine> PlaybooksAsync(bool workers)
    {
        rt = await V3Runtime.StartAsync(new V3RuntimeOptions
        {
            Paths = new StorePaths(root), Clock = clock, LlmClient = new NoLlm(), Log = _ => { }, LogError = (_, _) => { },
            Kernel = new KernelOptions { StartWorkers = workers, StartLoop = false }, Modules = new IIntelModule[] { new TestTactics() }, ActorPermissions = PermissionsOf,
        });
        return rt.Tactics.Playbooks;
    }

    private static readonly PlaybookDefinition TwoSteps = new(new[] { new PlaybookStep("test.open"), new PlaybookStep("test.engine") });
    private static readonly PlaybookTrigger Hourly = new(PlaybookTriggerKind.Every, EveryMs: 3_600_000);

    private static async Task<PlaybookRunRecord> RunAsync(PlaybookEngine playbooks, string id, string actor)
    {
        string run = await playbooks.StartAsync(id, actor);
        long deadline = Environment.TickCount64 + 30_000;
        while (true)
        {
            var record = playbooks.GetRun(run)!;
            if (record.State is "succeeded" or "failed") return record;
            Assert.True(Environment.TickCount64 < deadline, "the run did not end in time: " + record.State);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task APlaybook_RunsWithWhatItsAuthorMayDoNow_StepByStep()
    {
        var playbooks = await PlaybooksAsync(workers: true);
        holds["1"] = All();
        holds["2"] = All();
        string id = (await playbooks.SaveAsync(null, "Nightly", TwoSteps, Hourly, true, "Ann (1)")).Id;
        Assert.Equal("succeeded", (await RunAsync(playbooks, id, "schedule")).State);

        holds["1"] = All();
        holds["1"].Remove(OmniscienceV3Perms.EngineManage.Key);
        foreach (string trigger in new[] { "schedule", "event:12", "Ann (1)" })
        {
            var refused = await RunAsync(playbooks, id, trigger);
            Assert.Equal("failed", refused.State);
            Assert.StartsWith("Step 2 (test.engine) was refused:", refused.Error);
            Assert.Contains(OmniscienceV3Perms.EngineManage.Title, refused.Error);
            Assert.Single(JsonDocument.Parse(refused.StepsJson!).RootElement.EnumerateArray()); // the step they may still run did run
        }
        Assert.Equal("succeeded", (await RunAsync(playbooks, id, "Bo (2)")).State); // somebody who may runs it by hand

        holds.Remove("1"); // the profile is deleted
        Assert.StartsWith("Step 1 (test.open) was refused:", (await RunAsync(playbooks, id, "schedule")).Error);
        await playbooks.SaveAsync(id, "Nightly", TwoSteps, Hourly, true, "Bo (2)"); // taken over by someone who may
        Assert.Equal("succeeded", (await RunAsync(playbooks, id, "schedule")).State);
    }

    [Fact]
    public async Task APlaybookWithNoAuthorOnRecord_IsRefused()
    {
        var playbooks = await PlaybooksAsync(workers: true);
        string id = (await playbooks.SaveAsync(null, "Nightly", TwoSteps, Hourly, true, "unknown")).Id;
        var run = await RunAsync(playbooks, id, "schedule");
        Assert.Equal("failed", run.State);
        Assert.Contains("Save it again", run.Error);
    }

    [Fact]
    public async Task WhileTheProfilesAreNotLoaded_ThePlaybookWaits_EvenOnItsLastAttempt()
    {
        var playbooks = await PlaybooksAsync(workers: false);
        holds["1"] = All();
        profilesLoaded = false;
        string id = (await playbooks.SaveAsync(null, "Nightly", TwoSteps, Hourly, true, "Ann (1)")).Id;
        string run = await playbooks.StartAsync(id, "schedule");
        var job = new JobRecord(1, TacticRunner.ModuleId, TacticRunner.PlaybookKind, "playbook_run", run, null, 150, Lane.Coordinator, JobStates.Leased, 3, 3, 0, "test", null, null, null, null, null, null, clock.NowMs, clock.NowMs, null, null, null);
        var failure = await Assert.ThrowsAsync<JobFailureException>(() => playbooks.ExecuteRunAsync(new JobContext(job, clock, CancellationToken.None, _ => Task.FromResult(true))));
        Assert.NotNull(failure.DeferFor);
        Assert.Equal("running", playbooks.GetRun(run)!.State);
    }

    // ── I0222 ──

    private sealed class Embedder : IImageTextEmbedder
    {
        public string ModelVersion => "test.1";
        public Task<float[][]> EmbedImagesAsync(IReadOnlyList<SKBitmap> images, CancellationToken ct) => Task.FromResult(images.Select(_ => new float[] { 1, 0 }).ToArray());
        public Task<float[][]> EmbedTextsAsync(IReadOnlyList<string> texts, CancellationToken ct) => Task.FromResult(texts.Select(_ => new float[] { 1, 0 }).ToArray());
    }

    [Fact]
    public async Task ManyImages_GetAVectorIndex_BuiltOnce()
    {
        rt = await V3Runtime.StartAsync(new V3RuntimeOptions
        {
            Paths = new StorePaths(root), Clock = clock, LlmClient = new NoLlm(), Log = _ => { }, LogError = (_, _) => { },
            Kernel = new KernelOptions { StartWorkers = false, StartLoop = false }, Modules = new IIntelModule[] { new MediaModule(), new MediaVisualModule(new Embedder()) },
        });
        async Task Run(string kind)
        {
            var job = new JobRecord(1, MediaVisualModule.ModuleId, kind, null, null, null, 70, Lane.Io, JobStates.Leased, 1, 2, 0, "test", null, null, null, null, null, null, clock.NowMs, clock.NowMs, null, null, null);
            await rt.Host.Resolve(MediaVisualModule.ModuleId, kind)!(new JobContext(job, clock, CancellationToken.None, _ => Task.FromResult(true)));
        }
        long Queued()
        {
            using var c = rt.Stores.Intel.OpenRead();
            return c.Scalar<long>(null, "SELECT COUNT(*) FROM jobs WHERE module_id=$m AND kind=$k AND state='queued'", ("$m", MediaVisualModule.ModuleId), ("$k", MediaVisualModule.IndexKind));
        }
        VectorItem Image(int i) => new("img" + i, VectorMath.Normalized(new[] { MathF.Cos(i * 0.01f), MathF.Sin(i * 0.01f) }), 1, "discord:c" + i % 7);
        await rt.Vectors!.UpsertAsync(VectorSpaces.Image, "test.1", Enumerable.Range(1, MediaVisualModule.IndexFrom - 1).Select(Image).ToList());

        await Run(MediaVisualModule.SweepKind);
        Assert.Equal(0, Queued()); // few enough to score each one
        await rt.Vectors.UpsertAsync(VectorSpaces.Image, "test.1", new[] { Image(0) });
        await Run(MediaVisualModule.SweepKind);
        await Run(MediaVisualModule.SweepKind);
        Assert.Equal(1, Queued());

        await Run(MediaVisualModule.IndexKind);
        Assert.Equal((1, 0L), (rt.Vectors.Status(VectorSpaces.Image, "test.1")!.ActiveVersion, rt.Vectors.Status(VectorSpaces.Image, "test.1")!.UnassignedOrStale));
        Assert.False(rt.Vectors.IndexDue(VectorSpaces.Image, "test.1", MediaVisualModule.IndexFrom));
        Assert.Equal(1f, rt.Vectors.Search(VectorSpaces.Image, "test.1", Image(5).Vector, 1)[0].Score, 2);
    }

    // ── I0275 ──

    [Fact]
    public async Task TheBundleExportRoute_GivesMessageText_OnlyToAProfileThatMayReadMessages()
    {
        await using var h = await SignalsHarness.StartAsync(transforms: true);
        string message = await h.PostAsync(SignalsHarness.General, SignalsHarness.Ana, "the secret plan");
        string id = (await h.Transforms!.SaveBundleAsync(null, "Case", null, new[] { new BundleItemDto("message", message, null) }, "tester", default)).BundleId;
        var host = new V3Host();
        host.Begin(h.Clock.NowMs);
        Assert.True(host.SetReady(h.Runtime, h.Clock.NowMs));
        var api = new ApiService();
        await new TransformsRoutes(host, new RouteRegistrar(api, () => Array.Empty<object>(), (_, _) => { })).RegisterAsync(default);

        async Task<string> Export(string format, params string[] permissions)
        {
            var capture = new ApiService.CapturedResponse();
            await api.ControllerLookup["/omniscience/v3/bundles/export"].action(new ApiService.UserRequest
            {
                user = Profile(ProfileRank.Guest, permissions), route = "/omniscience/v3/bundles/export", capture = capture,
                userParameters = new NameValueCollection { ["id"] = id, ["format"] = format }, userMessageContent = "",
            });
            Assert.Equal(200, capture.StatusCode);
            return System.Text.Encoding.UTF8.GetString(capture.Body);
        }
        foreach (string format in new[] { "markdown", "json" })
        {
            Assert.DoesNotContain("secret", await Export(format, OmniscienceV3Perms.DataExport.Key));
            Assert.Contains("the secret plan", await Export(format, OmniscienceV3Perms.DataExport.Key, OmnisciencePerms.MessagesRead.Key));
        }
    }
}
