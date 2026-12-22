using System.Collections.Concurrent;
using Omnipotent.Services.OmniscienceV3.Ingest;
using Omnipotent.Services.OmniscienceV3.Ingest.Discord;
using Omnipotent.Services.OmniscienceV3.Ingest.Imports;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;
using static Omnipotent.Tests.OmniscienceV3.Ingest.DiscordFixtures;
using Omnipotent.Tests.OmniscienceV3.Ingest;

namespace Omnipotent.Tests.AuditFixes.P052_OmniscienceV3
{
    /// <summary>Corpus writer place handling and Discord history/deletion fixes. Synthetic data only.</summary>
    public class IngestFixesTests : IAsyncLifetime
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_p052_" + Guid.NewGuid().ToString("N"));
        private static readonly long Now = Instant.FromUtc(new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc));
        private readonly FixedClock clock = new(Now);
        private readonly FakeDiscord discord = new();
        private readonly FakeFeed feed = new();
        private readonly ConcurrentQueue<string> errors = new();
        private OmniscienceStores stores = null!;

        private static readonly long T0 = Instant.FromUtc(new DateTime(2024, 3, 10, 9, 0, 0, DateTimeKind.Utc));
        private const long Day = 86_400_000;
        private static readonly IngestSource Import = new("import:test:1", "testnet", "import", "Test export", IngestSource.ImportRank);
        private static readonly IngestSource Platform = new("bot:test", "testnet", "bot", "Test bot", IngestSource.PlatformRank);
        private static readonly IngestIdentity Ada = new("testnet", "u-ada", "ada", "Ada Example");
        private static readonly IngestSource Source = new(DiscordBotModule.SourceId, "discord", "bot", "KliveBot", IngestSource.PlatformRank);

        public async Task InitializeAsync() => stores = await OmniscienceStores.OpenAsync(new StorePaths(Path.Combine(root, "v3")), clock);

        public async Task DisposeAsync()
        {
            await stores.DisposeAsync();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { /* a reader handle may linger on Windows; the temp dir is unique per test */ }
        }

        private static IngestConversation Room(string? title, string? guild, string? guildName = null) =>
            new("testnet", "room-1", ConversationKinds.Text, title, guild, guildName);

        private static IngestMessage Msg(string id, long at, IngestConversation room) => new()
        {
            PlatformMessageId = id, Conversation = room, Author = Ada, SentAtMs = at, OrderKey = at, Content = "text " + id,
        };

        private Task<IngestStats> Write(IngestSource source, string kind, params IngestMessage[] messages) =>
            stores.Corpus.WriteAsync((c, tx) =>
            {
                using var w = new CorpusWriter(c, tx, source, kind, clock.NowMs);
                foreach (var m in messages) w.Message(m);
                return w.Complete();
            });

        private T One<T>(string sql, params (string, object?)[] args)
        {
            using var c = stores.Corpus.OpenRead();
            return c.Scalar<T>(null, sql, args)!;
        }

        private List<T> Rows<T>(string sql, Func<Microsoft.Data.Sqlite.SqliteDataReader, T> map)
        {
            using var c = stores.Corpus.OpenRead();
            return c.Query(null, sql, map);
        }

        [Fact]
        public async Task EveryMessageOfABatch_GetsTheStoredServer_WhenTheRecordOmitsIt()
        {
            await Write(Platform, SourceKinds.Live, Msg("m1", T0, Room("general", "g1", "Server")));
            var bare = Room("general", null);
            await Write(Import, SourceKinds.Import, Msg("m2", T0 + 1000, bare), Msg("m3", T0 + 2000, bare), Msg("m4", T0 + 3000, bare));

            Assert.Equal(0L, One<long>("SELECT COUNT(*) FROM messages WHERE guild_id IS NULL"));
            Assert.Equal(1L, One<long>("SELECT COUNT(DISTINCT guild_id) FROM messages"));
        }

        [Fact]
        public async Task AnOlderTitle_IsKeptAsHistory_AndNeverRenamesTheConversation()
        {
            await Write(Platform, SourceKinds.Live, Msg("m1", T0 + Day, Room("new name", null)));
            await Write(Import, SourceKinds.Import, Msg("m0", T0, Room("old name", null)));

            Assert.Equal("new name", One<string>("SELECT title FROM conversations"));
            Assert.Equal(new[] { ("old name", T0, (long?)(T0 + Day)), ("new name", T0 + Day, (long?)null) },
                Rows("SELECT name, valid_from_ms, valid_to_ms FROM conversation_names ORDER BY valid_from_ms", r => (r.GetString(0), r.GetInt64(1), r.IsDBNull(2) ? (long?)null : r.GetInt64(2))));

            long upserts = One<long>("SELECT COUNT(*) FROM change_log WHERE kind=$k", ("$k", ChangeKinds.ConversationUpsert));
            await Write(Platform, SourceKinds.Live, Msg("m2", T0 + 2 * Day, Room("new name", null)));
            Assert.Equal(upserts, One<long>("SELECT COUNT(*) FROM change_log WHERE kind=$k", ("$k", ChangeKinds.ConversationUpsert)));
            Assert.Equal(2L, One<long>("SELECT COUNT(*) FROM conversation_names"));
        }

        [Fact]
        public async Task AServersLastSeen_FollowsItsLatestMessage_AndAnOlderNameDoesNotRenameIt()
        {
            await Write(Platform, SourceKinds.Live, Msg("m1", T0 + Day, Room("general", "g1", "Now")));
            await Write(Platform, SourceKinds.Live, Msg("m2", T0 + 3 * Day, Room("general", "g1", "Now")));
            Assert.Equal(T0 + 3 * Day, One<long>("SELECT last_seen_ms FROM guilds"));

            await Write(Import, SourceKinds.Import, Msg("m0", T0, Room("general", "g1", "Before")));
            Assert.Equal("Now", One<string>("SELECT name FROM guilds"));
            Assert.Equal(new[] { ("Before", T0, (long?)(T0 + Day)), ("Now", T0 + Day, (long?)null) },
                Rows("SELECT name, valid_from_ms, valid_to_ms FROM guild_names ORDER BY valid_from_ms", r => (r.GetString(0), r.GetInt64(1), r.IsDBNull(2) ? (long?)null : r.GetInt64(2))));
            Assert.Equal(T0 + 3 * Day, One<long>("SELECT last_seen_ms FROM guilds"));
        }

        private DiscordHistory History() => new(stores, clock, discord, () => Source, () => Reader, () => TimeSpan.FromMinutes(5));

        [Fact]
        public async Task AChannelFirstSeenEmpty_IsStillReadBackAfterABurst()
        {
            var empty = await History().ForwardAsync(GeneralChannel, 5, default);
            Assert.Equal(0, empty.Messages);
            Assert.True(History().Cursor(General)!.BackwardComplete);

            long start = Now - 2 * Day;
            for (int i = 0; i < 250; i++)
                discord.Put(General, Message(Snow(start + i * 1000), User(Sam, "sam", "Sam W."), "burst " + i));

            var forward = await History().ForwardAsync(GeneralChannel, 25, default);
            Assert.Equal(100, forward.Messages);
            Assert.False(History().Cursor(General)!.BackwardComplete);

            var back = await History().BackwardAsync(GeneralChannel, () => true, null, default);
            Assert.True(back.Complete);
            Assert.Equal(250L, One<long>("SELECT COUNT(*) FROM messages"));
            Assert.True(History().Cursor(General)!.BackwardComplete);
        }

        private ModuleHost Host(params IIntelModule[] modules)
        {
            var lease = TimeSpan.FromSeconds(5);
            var poll = TimeSpan.FromMilliseconds(20);
            var host = new ModuleHost(stores, clock, new KernelOptions
            {
                StartLoop = false,
                Lanes = new[]
                {
                    new LaneOptions(Lane.Cpu, 1, lease, poll), new LaneOptions(Lane.Io, 2, lease, poll), new LaneOptions(Lane.LlmBackground, 1, lease, poll),
                    new LaneOptions(Lane.LlmInteractive, 1, lease, poll), new LaneOptions(Lane.Coordinator, 1, lease, poll),
                },
            }, _ => { }, (message, ex) => errors.Enqueue(message + " " + ex?.Message));
            foreach (var module in modules) host.Register(module);
            return host;
        }

        private Task<ModuleHost> StartDiscordAsync() =>
            StartDiscordAsync(new DiscordBotModule(feed, () => Task.FromResult<string?>("unused"), Owner, discord), GeneralChannel);

        private async Task<ModuleHost> StartDiscordAsync(DiscordBotModule module, DiscordChannelInfo channel)
        {
            feed.ChannelList.Add(channel);
            var host = Host(module);
            await host.Settings.SetAsync(DiscordBotModule.EnabledSetting, true, "test");
            await host.StartAsync();
            await Until(() => feed.Sink != null, "the module to listen");
            feed.Sink!(new BotChannelSeen(channel));
            return host;
        }

        private static async Task Until(Func<bool> condition, string what)
        {
            long deadline = Environment.TickCount64 + 15_000;
            while (!condition())
            {
                if (Environment.TickCount64 > deadline) Assert.Fail("Timed out waiting for: " + what);
                await Task.Delay(20);
            }
        }

        private static IngestMessage Copy(string id, string text) => new()
        {
            PlatformMessageId = id, Conversation = GeneralChannel.ToConversation(), Author = new IngestIdentity("discord", Sam, "sam"),
            SentAtMs = Instant.FromDiscordSnowflake(ulong.Parse(id)), OrderKey = long.Parse(id), Content = text,
        };

        private const string DeletedCount = "SELECT COUNT(*) FROM messages WHERE deleted_at_ms IS NOT NULL";

        [Fact]
        public async Task AMessageDeletedBeforeItsPull_IsKeptFromTheRelayedCopy_MarkedDeleted()
        {
            await using var host = await StartDiscordAsync();
            // Discord no longer has it by the time the pull asks: only the relayed copy knows what was said.
            string id = Snow(Now - 2000);
            feed.Sink!(new BotMessageSignal(General, id, false, Copy(id, "posted and deleted")));
            feed.Sink!(new BotMessagesDeleted(General, new[] { id }));

            await Until(() => One<long>(DeletedCount) == 1, "the deleted message");
            Assert.Equal("posted and deleted", One<string>("SELECT content FROM messages WHERE deleted_at_ms IS NOT NULL"));
            Assert.Empty(errors);
        }

        [Fact]
        public async Task ADeletionHeardAfterThePullMissedTheMessage_StillKeepsIt()
        {
            await using var host = await StartDiscordAsync();
            string id = Snow(Now - 2000);
            feed.Sink!(new BotMessageSignal(General, id, false, Copy(id, "gone before the pull")));
            // The pull runs to its end, finds nothing, and only then does the deletion arrive.
            await Until(() => host.Jobs.List(JobStates.Succeeded, DiscordBotModule.ModuleId, 10).Any(j => j.Kind == DiscordBotModule.PullKind), "the pull");
            Assert.Equal(0L, One<long>("SELECT COUNT(*) FROM messages"));
            feed.Sink!(new BotMessagesDeleted(General, new[] { id }));

            await Until(() => One<long>(DeletedCount) == 1, "the deleted message");
            Assert.Equal("gone before the pull", One<string>("SELECT content FROM messages"));
            Assert.Empty(errors);
        }

        [Fact]
        public async Task JobsQueuedBeforeARefusedToken_AskDiscordNothingMore()
        {
            discord.Unauthorised = true;
            await using var host = await StartDiscordAsync();
            feed.Sink!(new BotMessageSignal(General, Snow(Now - 1000), false));
            await Until(() => One<long>("SELECT COUNT(*) FROM sources WHERE status='unauthorised'") == 1, "the token to be marked refused");
            await Until(() => host.Jobs.List(JobStates.Queued, DiscordBotModule.ModuleId, 10).Count + host.Jobs.List(JobStates.Leased, DiscordBotModule.ModuleId, 10).Count == 0, "the queue to empty");

            int asked = discord.Calls.Count;
            for (int i = 0; i < 5; i++)
                await host.Jobs.EnqueueAsync(new JobRequest { ModuleId = DiscordBotModule.ModuleId, Kind = DiscordBotModule.BackfillKind, SubjectKind = "channel", SubjectId = Snow(Now - 5000, i), Lane = Lane.Io });
            await Until(() => host.Jobs.List(JobStates.Succeeded, DiscordBotModule.ModuleId, 50).Count(j => j.Kind == DiscordBotModule.BackfillKind) == 5, "the queued jobs to be let go");
            Assert.Equal(asked, discord.Calls.Count);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ARefusalThatPasses_IsNoticedByTheNextDiscover_AndReadingResumes(bool inAServer)
        {
            var channel = inAServer ? GeneralChannel : new DiscordChannelInfo(General, ConversationKinds.Dm, null, null);
            discord.Unauthorised = true;
            var module = new DiscordBotModule(feed, () => Task.FromResult<string?>("unused"), Owner, discord);
            await using var host = await StartDiscordAsync(module, channel);
            string id = Snow(Now - 1000);
            discord.Put(General, Message(id, User(Sam, "sam", "Sam W."), "sent during the refusal"));
            feed.Sink!(new BotMessageSignal(General, id, false));
            await Until(() => module.Status().SourceStatus == "unauthorised", "the token to be marked refused");
            await Until(() => host.Jobs.List(JobStates.Queued, DiscordBotModule.ModuleId, 10).Count + host.Jobs.List(JobStates.Leased, DiscordBotModule.ModuleId, 10).Count == 0, "the queue to empty");
            int asked = discord.Calls.Count;

            async Task Run(string kind)
            {
                long job = await host.Jobs.EnqueueAsync(new JobRequest { ModuleId = DiscordBotModule.ModuleId, Kind = kind, Lane = Lane.Io,
                    SubjectKind = kind == DiscordBotModule.BackfillKind ? "channel" : null, SubjectId = kind == DiscordBotModule.BackfillKind ? General : null });
                await Until(() => host.Jobs.Get(job)!.State == JobStates.Succeeded, "the " + kind + " job");
            }

            // Still refused: the discover asks once and queues nothing; a backfill asks nothing.
            await Run(DiscordBotModule.DiscoverKind);
            Assert.Equal(asked + 1, discord.Calls.Count);
            await Run(DiscordBotModule.BackfillKind);
            Assert.Equal(asked + 1, discord.Calls.Count);
            Assert.Equal("unauthorised", module.Status().SourceStatus);

            // Discord accepts it again. Only the discover finds out: a backfill before it still asks nothing.
            discord.Unauthorised = false;
            await Run(DiscordBotModule.BackfillKind);
            Assert.Equal(asked + 1, discord.Calls.Count);
            await Run(DiscordBotModule.DiscoverKind);
            Assert.Equal("active", module.Status().SourceStatus);
            Assert.Equal("active", One<string>("SELECT status FROM sources WHERE source_id='" + DiscordBotModule.SourceId + "'"));
            await Until(() => One<long>("SELECT COUNT(*) FROM messages WHERE content='sent during the refusal'") == 1, "the message to be pulled");

            // A second refusal is noticed like the first.
            discord.Unauthorised = true;
            feed.Sink!(new BotMessageSignal(General, Snow(Now - 500), false));
            await Until(() => module.Status().SourceStatus == "unauthorised", "the second refusal to be marked");
        }

        [Fact]
        public async Task AStopWhileABatchWaitsToBeWritten_StillWritesIt()
        {
            string id = Snow(Now - 60_000);
            discord.Put(General, Message(id, User(Sam, "sam", "Sam W."), "stored"));
            var host = await StartDiscordAsync();
            feed.Sink!(new BotMessageSignal(General, id, false));
            await Until(() => One<long>("SELECT COUNT(*) FROM messages") == 1, "the message to be pulled");
            await Until(() => host.Jobs.List(JobStates.Queued, DiscordBotModule.ModuleId, 10).Count + host.Jobs.List(JobStates.Leased, DiscordBotModule.ModuleId, 10).Count == 0, "the queue to empty");

            // Another write holds the corpus, so the event loop has taken the deletion and is waiting when the stop comes.
            using var release = new ManualResetEventSlim();
            using var holding = new ManualResetEventSlim();
            var held = Task.Run(() => stores.Corpus.WriteAsync((c, tx) => { holding.Set(); release.Wait(TimeSpan.FromSeconds(20)); }));
            await Until(() => holding.IsSet, "the corpus to be held");
            feed.Sink!(new BotMessagesDeleted(General, new[] { id }));
            await Task.Delay(1000);
            var stopping = Task.Run(async () => await host.DisposeAsync());
            await Task.Delay(500);
            release.Set();
            await held;
            await stopping;

            Assert.Equal(1L, One<long>(DeletedCount));
            Assert.Empty(errors);
        }

        [Fact]
        public async Task AnImportCutOffByACrash_RunsOnceMore_AndAStaleLedgerRowIsClosed()
        {
            var module = new ImportModule();
            await using var host = Host(module);
            await host.StartAsync();
            // Not valid JSON for its format: a failure, which waits for Klives and is not retried.
            await File.WriteAllTextAsync(Path.Combine(module.InboxPath, "bad.json"), "{ not json");
            long failed = await module.EnqueueAsync(ImportModule.CommitKind, new ImportJobPayload("bad.json"), default);
            await Until(() => host.Jobs.Get(failed)!.State == JobStates.Dead, "the bad import to fail");
            Assert.Equal((2, 1), (host.Jobs.Get(failed)!.MaxAttempts, host.Jobs.Get(failed)!.Attempts));

            await stores.Corpus.WriteAsync((c, tx) => c.Exec(tx,
                "INSERT INTO import_ledger(import_id, format, file_sha256, state, created_at_ms) VALUES('imp_x','whatsapp','x','running',0)"));
            long scan = await host.Jobs.EnqueueAsync(new JobRequest { ModuleId = ImportModule.ModuleId, Kind = ImportModule.ScanKind, Lane = Lane.Io });
            await Until(() => host.Jobs.Get(scan)!.State == JobStates.Succeeded, "the scan");
            Assert.Equal("failed", One<string>("SELECT state FROM import_ledger WHERE import_id='imp_x'"));
        }
    }
}
