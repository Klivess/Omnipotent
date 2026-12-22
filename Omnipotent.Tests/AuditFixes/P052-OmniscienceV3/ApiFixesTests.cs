using System.Collections.Specialized;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Api;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Kernel.Tactics;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Services.OmniscienceV3.Temporal;
using static Omnipotent.Tests.Profiles.AccessEvaluatorTests;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using KMProfile = Omnipotent.Profiles.KMProfileManager.KMProfile;

namespace Omnipotent.Tests.AuditFixes.P052_OmniscienceV3
{
    /// <summary>Permission, live-stream and LLM-summary fixes of the v3 API.</summary>
    public class ApiFixesTests : IAsyncLifetime
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "omniv3_p052api_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(Instant.FromUtc(new DateTime(2025, 6, 1, 12, 0, 0, DateTimeKind.Utc)));
        private readonly ApiService api = new();
        private V3Runtime rt = null!;
        private V3Host host = null!;
        private EngineQueries queries = null!;

        private sealed class NoLlm : Omnipotent.Services.OmniscienceV3.Llm.ILlmClient
        {
            public Task<LlmResult> QueryAsync(LlmRequest request, CancellationToken ct) => throw new InvalidOperationException("No LLM here.");
            public Task<ModelContextInfo> GetContextAsync(string? model, CancellationToken ct) => throw new InvalidOperationException("No LLM here.");
            public void EndSession(string sessionKey) { }
        }

        private sealed class TestTactics : IntelModuleBase
        {
            public override ModuleManifest Manifest { get; } = new() { Id = "test.p052", Version = 1, Title = "Test tactics" };
            public override Task<string?> ExecuteAsync(JobContext job) => Task.FromResult<string?>(null);
            public override IReadOnlyList<ITactic> Tactics => new ITactic[] { new One("test.open", "omniscience.persons.read"), new One("test.engine", "omniscience.engine.manage") };

            private sealed class One : TacticBase
            {
                public One(string key, string permission) => Descriptor = new TacticDescriptor
                {
                    Key = key, Code = "T", Title = key, Category = TacticCategory.Inquiry, Accepts = new[] { SelectionKind.Person }, MinSelections = 0, MaxSelections = 1,
                    Outputs = new[] { TacticOutputKind.Answer }, RequiredPermission = permission,
                };

                public override TacticDescriptor Descriptor { get; }

                public override Task<IReadOnlyList<TacticOutput>> RunAsync(TacticRunContext context) => Task.FromResult<IReadOnlyList<TacticOutput>>(Array.Empty<TacticOutput>());
            }
        }

        public async Task InitializeAsync()
        {
            rt = await V3Runtime.StartAsync(new V3RuntimeOptions
            {
                Paths = new StorePaths(root), Clock = clock, LlmClient = new NoLlm(), Log = _ => { }, LogError = (_, _) => { },
                Kernel = new KernelOptions { StartWorkers = false, StartLoop = false }, Modules = new IIntelModule[] { new TestTactics() },
                LockWait = TimeSpan.FromSeconds(2),
            });
            host = new V3Host();
            host.Begin(clock.NowMs);
            Assert.True(host.SetReady(rt, clock.NowMs));
            queries = new EngineQueries(host, clock, () => Array.Empty<string>());
            await new V3Routes(host, new RouteRegistrar(api, () => Array.Empty<object>(), (_, _) => { }), queries).RegisterAsync(default);
        }

        public async Task DisposeAsync()
        {
            await host.StopAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { /* lingering handle on Windows; unique temp dir */ }
        }

        private async Task<(int Status, JsonElement Body)> Call(KMProfile user, HttpMethod method, string path, object? body = null, NameValueCollection? query = null)
        {
            string route = "/omniscience/v3/" + path;
            var info = api.ControllerLookup.TryGetValue(route, out var first) && first.method == method ? first : api.AdditionalMethodRoutes[method.Method + " " + route];
            var capture = new ApiService.CapturedResponse();
            await info.action(new ApiService.UserRequest
            {
                user = user, route = route, capture = capture, userParameters = query ?? new NameValueCollection(),
                userMessageContent = body == null ? "" : JsonSerializer.Serialize(body, ApiJson.Options),
            });
            return (capture.StatusCode, JsonDocument.Parse(capture.Body).RootElement);
        }

        [Fact]
        public async Task ATacticsOwnPermission_HoldsForRunsRerunsAndPlaybooks()
        {
            var limited = Profile(ProfileRank.Guest, OmniscienceV3Perms.TacticsRun.Key);
            var manager = Profile(ProfileRank.Guest, OmniscienceV3Perms.TacticsRun.Key, OmniscienceV3Perms.EngineManage.Key);
            string engineRun = await rt.Tactics.StartAsync("test.engine", new TacticInput(Array.Empty<Selection>(), null), "Klives");
            string openRun = await rt.Tactics.StartAsync("test.open", new TacticInput(Array.Empty<Selection>(), null), "Klives");
            object Save(string? id, string tactic) => new PlaybookSaveRequest(id, "p", new PlaybookDefinition(new[] { new PlaybookStep(tactic) }), new PlaybookTrigger(PlaybookTriggerKind.Manual), true);

            Assert.Equal(403, (await Call(limited, HttpMethod.Post, "tactics/runs/rerun", new RerunRequest(engineRun))).Status);
            Assert.Equal(403, (await Call(limited, HttpMethod.Post, "tactics/runs/cancel", new RunActionRequest(engineRun))).Status);
            Assert.Equal(403, (await Call(limited, HttpMethod.Get, "tactics/runs/get", query: new NameValueCollection { ["id"] = engineRun })).Status);
            Assert.Equal(403, (await Call(limited, HttpMethod.Post, "playbooks/save", Save(null, "test.engine"))).Status);
            Assert.Equal(200, (await Call(limited, HttpMethod.Get, "tactics/runs/get", query: new NameValueCollection { ["id"] = openRun })).Status);
            Assert.InRange((await Call(limited, HttpMethod.Post, "tactics/runs/rerun", new RerunRequest(openRun))).Status, 200, 202);
            var listed = (await Call(limited, HttpMethod.Get, "tactics/runs")).Body.GetProperty("items").EnumerateArray().Select(r => r.GetProperty("tactic").GetString()).ToList();
            Assert.Equal(new[] { "test.open", "test.open" }, listed);

            var (status, saved) = await Call(manager, HttpMethod.Post, "playbooks/save", Save(null, "test.engine"));
            Assert.Equal(200, status);
            string playbook = saved.GetProperty("id").GetString()!;
            Assert.Equal(403, (await Call(limited, HttpMethod.Post, "playbooks/run", new PlaybookRunRequest(playbook))).Status);
            // Nor may it be replaced by something harmless, which would switch off what it does.
            Assert.Equal(403, (await Call(limited, HttpMethod.Post, "playbooks/save", Save(playbook, "test.open"))).Status);
            Assert.Equal(202, (await Call(manager, HttpMethod.Post, "playbooks/run", new PlaybookRunRequest(playbook))).Status);
            Assert.InRange((await Call(manager, HttpMethod.Post, "tactics/runs/rerun", new RerunRequest(engineRun))).Status, 200, 202);
        }

        [Fact]
        public void DeletingABundle_NeedsAnActPermission() =>
            Assert.Equal(PermissionTier.Act, api.ControllerLookup["/omniscience/v3/bundles/delete"].permission.Tier);

        // ── live stream ──────────────────────────────────────────────────────────

        private sealed class FakeSocket : WebSocket
        {
            private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private WebSocketState state = WebSocketState.Open;
            public readonly System.Collections.Concurrent.ConcurrentQueue<string> Sent = new();
            public WebSocketCloseStatus? ServerClose;
            public override WebSocketCloseStatus? CloseStatus => ServerClose;
            public override string? CloseStatusDescription => null;
            public override WebSocketState State => state;
            public override string? SubProtocol => null;
            public override void Abort() => state = WebSocketState.Aborted;
            public override void Dispose() { }
            public void ClientCloses() => closed.TrySetResult();
            public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => CloseOutputAsync(status, description, ct);

            public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
            {
                ServerClose = status;
                state = WebSocketState.CloseSent;
                closed.TrySetResult();
                return Task.CompletedTask;
            }

            public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
            {
                await closed.Task.WaitAsync(ct);
                state = WebSocketState.CloseReceived;
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }

            public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken ct)
            {
                Sent.Enqueue(Encoding.UTF8.GetString(buffer));
                return Task.CompletedTask;
            }

            public int Count(string topic) => Sent.Count(f => f.Contains("\"topic\":\"" + topic + "\""));
        }

        private static async Task Until(Func<bool> condition)
        {
            long deadline = Environment.TickCount64 + 10_000;
            while (!condition())
            {
                Assert.True(Environment.TickCount64 < deadline, "condition not met in time");
                await Task.Delay(10);
            }
        }

        [Fact]
        public async Task AStream_StopsATopic_SoonAfterItsPermissionIsTakenAway()
        {
            var hub = new LiveStreamHub(rt.Host.Events, clock, (_, _) => { }, TimeSpan.FromMinutes(5));
            var socket = new FakeSocket();
            var user = Profile(ProfileRank.Guest, OmnisciencePerms.MessagesRead.Key, OmnisciencePerms.OverviewView.Key);
            KMProfile? current = user;
            var handler = hub.HandleAsync(socket, new NameValueCollection(), V3Routes.TopicFilterFor(() => current), default);
            await Until(() => rt.Host.Events.SubscriberCount == 1);
            await rt.Host.Events.PublishAsync("live.message", new { i = 1 });
            await Until(() => socket.Count("live.message") == 1);

            current = Profile(ProfileRank.Guest, OmnisciencePerms.OverviewView.Key);
            clock.Advance(TimeSpan.FromSeconds(31));
            await rt.Host.Events.PublishAsync("live.message", new { i = 2 });
            await rt.Host.Events.PublishAsync("job.progress", new { i = 3 });
            await Until(() => socket.Count("job.progress") == 1);
            Assert.Equal(1, socket.Count("live.message"));
            socket.ClientCloses();
            await handler.WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Fact]
        public async Task AStream_EndsAfterItsLifetime_SoTheClientSignsInAgain()
        {
            var hub = new LiveStreamHub(rt.Host.Events, clock, (_, _) => { }, TimeSpan.FromMinutes(5), maxLifetime: TimeSpan.FromMilliseconds(200));
            var socket = new FakeSocket();
            await hub.HandleAsync(socket, new NameValueCollection(), _ => true, default).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.ServerClose);
        }

        [Fact]
        public void TheCurrentProfile_IsGone_OnceItsSessionIsRevoked()
        {
            var manager = new KMProfileManager();
            var user = Profile(ProfileRank.Guest, OmnisciencePerms.OverviewView.Key);
            manager.InitializeForTests(new[] { user }, Path.Combine(root, "profiles"));
            var registrar = new RouteRegistrar(api, () => new object[] { manager }, (_, _) => { });
            var issued = manager.Sessions.Issue(user.UserID, "127.0.0.1", "test");

            Assert.Equal(user.UserID, registrar.CurrentProfile(user, "Bearer " + issued.Token)?.UserID);
            manager.Sessions.Revoke(issued.Session.SessionId, null, "test");
            Assert.Null(registrar.CurrentProfile(user, "Bearer " + issued.Token));
            Assert.Equal(user.UserID, registrar.CurrentProfile(user, "a-password")?.UserID); // not a session: the profile decides
        }

        // ── LLM summary ──────────────────────────────────────────────────────────

        [Fact]
        public async Task LatencyPercentiles_AreNearestRank_OverRepeatedValuesAndAnOpenWindow()
        {
            await rt.Stores.Intel.WriteAsync((c, tx) =>
            {
                void Row(string model, long? latency) => c.Exec(tx,
                    "INSERT INTO llm_calls(at_ms, module_id, purpose, model, latency_ms, outcome) VALUES($a,'m','p',$m,$l,'ok')", ("$a", clock.NowMs), ("$m", model), ("$l", latency));
                for (int i = 100; i >= 1; i--) Row("a", i <= 50 ? 10 : i);     // 50 × 10, then 51..100
                Row("b", 7);
                Row("c", null);
            });
            var rows = queries.LlmSummary(new EngineQueries.LlmSummaryFilter(null, null, LlmGroupBy.Model, null, null)).Rows.ToDictionary(r => r.Key);
            Assert.Equal((10L, 95L), (rows["a"].P50LatencyMs, rows["a"].P95LatencyMs));
            Assert.Equal((7L, 7L), (rows["b"].P50LatencyMs, rows["b"].P95LatencyMs));
            Assert.Null(rows["c"].P50LatencyMs);
        }
    }
}
