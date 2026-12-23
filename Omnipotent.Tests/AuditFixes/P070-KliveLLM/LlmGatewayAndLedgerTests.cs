using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.KliveLLM.Telemetry;
using Llm = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.AuditFixes.P070KliveLLM
{
    /// <summary>Cut-off tool calls, error classes, stateless sessions, and budgets while the ledger is down.</summary>
    public class LlmGatewayAndLedgerTests : IDisposable
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "klivellm-p070-" + Guid.NewGuid().ToString("N"));

        public LlmGatewayAndLedgerTests() => Directory.CreateDirectory(dir);

        public void Dispose()
        {
            TestSqlitePools.ClearUnder(dir);
            try { Directory.Delete(dir, true); } catch { }
        }

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<string, Task<string>> answer;
            public Handler(Func<string, Task<string>> answer) => this.answer = answer;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => new(HttpStatusCode.OK) { Content = new StringContent(await answer(await request.Content!.ReadAsStringAsync(cancellationToken)), Encoding.UTF8, "application/json") };
        }

        private static string Reply(string content, string? finish) => new JObject
        {
            ["id"] = "gen-1", ["model"] = "m",
            ["choices"] = new JArray(new JObject { ["index"] = 0, ["finish_reason"] = finish, ["message"] = new JObject { ["role"] = "assistant", ["content"] = content } }),
            ["usage"] = new JObject { ["prompt_tokens"] = 10, ["completion_tokens"] = 5 },
        }.ToString();

        private static Llm Service(Func<string, Task<string>> answer, LlmRoutingDocument? doc = null, Func<LlmRouterDefinition, bool>? configured = null) =>
            new(new HttpClient(new Handler(answer)))
            {
                Routing = LlmRoutingStore.InMemory(doc ?? new LlmRoutingDocument()),
                ActiveProviderOverride = Llm.LLMProvider.CustomOpenAI,
                RouterConfigurationOverride = router => configured?.Invoke(router) == false ? null
                    : new Llm.RemoteLLMProviderConfiguration(Llm.LLMProvider.CustomOpenAI, router.Name, $"https://{router.Id}.test/v1/chat/completions", "test-key", "m"),
            };

        // ── textual tool calls ──

        private static readonly List<HFWrapper.HFTool> Tools = new()
        {
            new HFWrapper.HFTool { function = new HFWrapper.HFFunctionDefinition { name = "execute_csharp",
                parameters = JObject.Parse("""{"type":"object","properties":{"code":{"type":"string"}}}""") } },
        };

        // Ended by the output limit straight after the '}' of an inner block.
        private const string CutOffCall = "<|tool_call>call:execute_csharp{code:foreach (var f in files) { if (f.Old) { f.Delete(); }";

        [Theory]
        [InlineData("length", false)]
        [InlineData("content_filter", false)]
        [InlineData("abort", false)]
        [InlineData(null, false)]
        [InlineData("stop", true)]
        [InlineData("eos", true)]
        public async Task AToolCallWithoutItsClosingToken_RunsOnlyWhenTheModelStoppedByItself(string? finish, bool runs)
        {
            string content = runs ? "<|tool_call>call:execute_csharp{code:files.Count()}" : CutOffCall;
            var llm = Service(_ => Task.FromResult(Reply(content, finish)));
            llm.StartToolSession("s", "system");
            llm.AppendUserMessageToToolSession("s", "go");
            var result = await llm.QueryToolSessionAsync("s", Tools, maxTokensOverride: 50);
            Assert.Equal(runs, result.Success);
            Assert.Equal(runs ? 1 : 0, result.ToolCalls?.Count ?? 0);
            if (!runs) Assert.Contains("cut off", result.ErrorMessage);
            Assert.Equal(finish == "length", result.ErrorMessage?.Contains("output limit") == true);
        }

        /// <summary>A body that gives its text and then ends, or fails as a dropped connection does.</summary>
        private sealed class StreamedBody(string text, bool drops) : MemoryStream(Encoding.UTF8.GetBytes(text))
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                int read = await base.ReadAsync(buffer, cancellationToken);
                return read == 0 && drops ? throw new IOException("The connection was reset.") : read;
            }
        }

        private sealed class StreamingHandler(Func<Stream> body) : HttpMessageHandler
        {
            public int Requests;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests++;
                var content = new StreamContent(body());
                content.Headers.ContentType = new("text/event-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
        }

        // A stream that ended early is asked for again as a whole (it never reaches the refusal), so the half-written
        // call cannot run and the model need not spend a turn repeating it. [DONE] alone ends the reply but does not
        // say the model stopped by itself, so there the unclosed call is refused.
        [Theory]
        [InlineData(false)] // the body ends
        [InlineData(true)]  // the connection is reset
        public async Task AStreamedToolCall_CutOffByTheStreamIsAskedForAgainAndNeverRuns(bool drops)
        {
            string sse = "data: " + new JObject { ["choices"] = new JArray(new JObject { ["index"] = 0, ["delta"] = new JObject { ["content"] = CutOffCall } }) }
                .ToString(Newtonsoft.Json.Formatting.None) + "\n\n";
            int requests = 0;
            var handler = new StreamOrReplyHandler(body => JObject.Parse(body).Value<bool?>("stream") == true
                ? new StreamContent(new StreamedBody(sse, drops))
                : new StringContent(Reply("<|tool_call>call:execute_csharp{code:files.Count()}<tool_call|>", "stop"), Encoding.UTF8, "application/json"), () => requests++);
            var llm = StreamingService(handler);
            var result = await llm.QueryToolSessionAsync("s", Tools, maxTokensOverride: 50, onToken: _ => { });

            Assert.Equal(2, requests);
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Contains("files.Count()", Assert.Single(result.ToolCalls!).function.arguments);
        }

        private sealed class StreamOrReplyHandler(Func<string, HttpContent> answer, Action onRequest) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                onRequest();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = answer(await request.Content!.ReadAsStringAsync(cancellationToken)) };
            }
        }

        private static Llm StreamingService(HttpMessageHandler handler)
        {
            var llm = new Llm(new HttpClient(handler))
            {
                Routing = LlmRoutingStore.InMemory(new LlmRoutingDocument()),
                ActiveProviderOverride = Llm.LLMProvider.CustomOpenAI,
                RouterConfigurationOverride = router => new Llm.RemoteLLMProviderConfiguration(Llm.LLMProvider.CustomOpenAI, router.Name, $"https://{router.Id}.test/v1/chat/completions", "test-key", "m"),
            };
            llm.StartToolSession("s", "system");
            llm.AppendUserMessageToToolSession("s", "go");
            return llm;
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("stop", true)]
        public async Task AStreamedToolCallWithoutItsClosingToken_IsRefusedWhenDoneCameWithoutAFinishReason(string? finish, bool runs)
        {
            string call = runs ? "<|tool_call>call:execute_csharp{code:files.Count()}" : CutOffCall;
            string Chunk(string? text, string? reason) => "data: " + new JObject { ["id"] = "gen-1", ["model"] = "m",
                ["choices"] = new JArray(new JObject { ["index"] = 0, ["finish_reason"] = reason, ["delta"] = new JObject { ["content"] = text } }) }
                .ToString(Newtonsoft.Json.Formatting.None) + "\n\n";
            string sse = Chunk(call[..30], null) + Chunk(call[30..], null) + (finish == null ? "" : Chunk(null, finish)) + "data: [DONE]\n\n";
            var handler = new StreamingHandler(() => new StreamedBody(sse, drops: false));
            var llm = StreamingService(handler);
            var streamed = new StringBuilder();
            var result = await llm.QueryToolSessionAsync("s", Tools, maxTokensOverride: 50, onToken: t => streamed.Append(t));

            Assert.Equal(call, streamed.ToString());
            Assert.Equal(1, handler.Requests);
            Assert.Equal(runs, result.Success);
            Assert.Equal(runs ? 1 : 0, result.ToolCalls?.Count ?? 0);
            if (runs) return;
            Assert.Contains("cut off", result.ErrorMessage);
            Assert.DoesNotContain("output limit", result.ErrorMessage);
        }

        [Fact]
        public void ACompleteCall_IsKeptEvenWhenTheReplyWasCutOffLater()
        {
            var result = GemmaToolCallCompatibility.Normalize("<|tool_call>call:execute_csharp{code:files.Count()}<tool_call|> and then", null, Tools, "length");
            Assert.True(result.Success, result.Error);
            Assert.Single(result.ToolCalls!);
        }

        [Theory]
        [InlineData('[', ']')]
        [InlineData('{', '}')]
        public void DeeplyNestedArguments_AreRefusedInsteadOfOverflowingTheStack(char open, char close)
        {
            string level = open == '{' ? "{a:" : "[";
            string Nested(int depth) => "<|tool_call>call:execute_csharp{x:" + string.Concat(Enumerable.Repeat(level, depth)) + "yes"
                + new string(close, depth) + "}<tool_call|>";
            var result = GemmaToolCallCompatibility.Normalize(Nested(200_000), null, Tools);
            Assert.False(result.Success);
            Assert.Contains("nested", result.Error);
            Assert.True(GemmaToolCallCompatibility.Normalize(Nested(20), null, Tools).Success);
        }

        // ── error classes ──

        [Theory]
        [InlineData("AIRouter request failed with status 500 (Internal Server Error). Body: {\"ts\":1765440312,\"id\":\"4134294010\"}", LlmErrorKind.Other)]
        [InlineData("AIRouter streaming request failed with status 502 (Bad Gateway). Body: status 401 from upstream, Unauthorized", LlmErrorKind.Other)]
        [InlineData("AIRouter request failed with status 401 (Unauthorized). Body: ", LlmErrorKind.Unauthorized)]
        [InlineData("AIRouter request failed with status 403 (Forbidden). Body: ", LlmErrorKind.Unauthorized)]
        [InlineData("AIRouter request failed with status 413 (Request Entity Too Large). Body: ", LlmErrorKind.RequestTooLarge)]
        [InlineData("AIRouter request failed with status 429 (Too Many Requests). Body: ", LlmErrorKind.RateLimited)]
        [InlineData("Gemma textual tool-call protocol error: Gemma tool-call marker at character 413 has no closing sentinel.", LlmErrorKind.Other)]
        [InlineData("Demiurge has reached its daily spend budget ($4.01 of $4.00 today).", LlmErrorKind.Other)]
        public void GatewayErrors_AreClassedByTheirStatus_NotByDigitsInTheBody(string message, LlmErrorKind expected)
            => Assert.Equal(expected, Llm.ClassifyGatewayError(message));

        [Fact]
        public void GatewayErrors_PreferTheStatusTheExceptionCarries()
        {
            Assert.Equal(LlmErrorKind.Unauthorized, Llm.ClassifyGatewayError(new RemoteLLMException(RemoteLLMFailureKind.Authentication, "refused", "x", "m", HttpStatusCode.Unauthorized)));
            Assert.Equal(LlmErrorKind.Other, Llm.ClassifyGatewayError(new RemoteLLMException(RemoteLLMFailureKind.ProviderUnavailable, "upstream said 401 unauthorized", "x", "m", HttpStatusCode.InternalServerError)));
            // Not allowed to use this one model: the key itself is fine.
            Assert.Equal(LlmErrorKind.Other, Llm.ClassifyGatewayError(new RemoteLLMException(RemoteLLMFailureKind.ModelUnavailable, "no access", "x", "m", HttpStatusCode.Forbidden)));
            Assert.Equal(LlmErrorKind.RateLimited, Llm.ClassifyGatewayError(new RemoteLLMException(RemoteLLMFailureKind.RateLimited, "AIRouter requested a 413s pause.", "x", "m")));
        }

        // ── stateless gateway calls ──

        [Fact]
        public async Task OverlappingStatelessCalls_WithOneSessionKey_EachKeepTheirOwnTurns()
        {
            var bothSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int sent = 0;
            var llm = Service(async body =>
            {
                if (Interlocked.Increment(ref sent) == 2) bothSent.SetResult();
                await bothSent.Task.WaitAsync(TimeSpan.FromSeconds(20));
                return Reply(string.Join("+", JObject.Parse(body)["messages"]!.Where(m => (string?)m["role"] == "user").Select(m => (string?)m["content"])), "stop");
            });
            LlmRequest Ask(string text) => new() { Purpose = "translate", SessionKey = "omniscience-translate-en", Turns = new[] { new LlmTurn("user", text) } };

            var first = llm.QueryAsync(Ask("one"));
            var second = llm.QueryAsync(Ask("two"));
            // Each has a session of its own while both are out.
            await bothSent.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("one", (await first).Text);
            Assert.Equal("two", (await second).Text);
            Assert.Empty(Sessions(llm));

            // Nor does one wipe a kept session of the same name.
            llm.StartToolSession("omniscience-translate-en", "kept");
            sent = 1;
            bothSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.Equal("three", (await llm.QueryAsync(Ask("three"))).Text);
            Assert.Equal("omniscience-translate-en", Assert.Single(Sessions(llm)));
        }

        private static List<string> Sessions(Llm llm)
        {
            var sessions = (Dictionary<string, Llm.KliveLLMSession>)typeof(Llm).GetField("sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(llm)!;
            lock (sessions) return sessions.Keys.ToList();
        }

        // ── the free model, switched off ──

        [Fact]
        public async Task FreeModelSwitchedOff_WithTheFreeRouterAsDefault_IsRefusedWithTheReason()
        {
            using var protector = new OmniSettingsProtector(Path.Combine(dir, "keys"));
            var settings = new OmniGlobalSettingsManager(Path.Combine(dir, "settings"), protector);
            await settings.InitializeAsync();
            typeof(OmniService).GetField("ServiceActive", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(settings, true);
            var manager = (OmniServiceManager)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
            manager.activeServices = new List<OmniService> { settings };
            var doc = new LlmRoutingDocument();
            doc.Default.Router = LlmRouterIds.OpenRouterFree;
            var llm = Service(_ => Task.FromResult(Reply("no", "stop")), doc, router => router.Id != LlmRouterIds.OpenRouterFree);
            llm.ReplaceDataManager(manager);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                llm.PlanCallAsync(new LlmCaller("OmniscienceV3", "background"), forceFreeModel: true, toolSession: false));
            Assert.Contains("free model is switched off", error.Message);
        }

        // ── routers ──

        [Fact]
        public async Task Routers_NeverKeepsAnOldDocumentsRoutersUnderTheNewRevision()
        {
            var llm = new Llm();
            for (int revision = 1; revision <= 300; revision++)
            {
                llm.Routing = LlmRoutingStore.InMemory(new LlmRoutingDocument { Revision = 2 * revision, Routers = Only($"old{revision}") });
                using var ready = new Barrier(5);
                var readers = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() => { ready.SignalAndWait(); for (int i = 0; i < 20; i++) llm.Routers(); }, TaskCreationOptions.LongRunning)).ToArray();
                ready.SignalAndWait();
                llm.Routing = LlmRoutingStore.InMemory(new LlmRoutingDocument { Revision = 2 * revision + 1, Routers = Only($"new{revision}") });
                await Task.WhenAll(readers);
                Assert.True(llm.Routers().ContainsKey($"new{revision}"));
            }

            static List<LlmRouterDefinition> Only(string id) => new() { new LlmRouterDefinition { Id = id, Name = id, BaseUrl = "https://" + id + ".test/v1" } };
        }

        // ── the ledger ──

        private LlmTelemetry NewLedger()
        {
            var ledger = new LlmTelemetry(new LlmTelemetryDb(Path.Combine(dir, "klivellm.db")), new LlmTelemetryOptions { FlushInterval = TimeSpan.FromMilliseconds(40) });
            ledger.Start();
            return ledger;
        }

        [Fact]
        public async Task AVoiceSessionWithoutFinalUsage_StillCountsAfterARestart()
        {
            var llm = new Llm { Ledger = NewLedger() };
            var now = DateTimeOffset.UtcNow;
            llm.RecordLiveSession("v1", "gpt-live", now.AddMinutes(-10), now, null, usageFinal: false, activePerMinute: 0.3, standbyPerMinute: 0.1, "error", "connection_lost");
            await llm.Ledger.FlushAsync();
            double before = llm.Ledger.Usage("KliveAgent").MonthCostUsd;
            Assert.True(before > 0);
            var row = Assert.Single(llm.Ledger.Db.QueryCalls(new LlmCallFilter { FromMs = 0, ToMs = long.MaxValue }, out _));
            Assert.True(row.Has(LlmCallFlags.Estimated));
            await llm.Ledger.DisposeAsync();

            await using var restarted = NewLedger();
            Assert.Equal(before, restarted.Usage("KliveAgent").MonthCostUsd, 6);
        }

        private static LlmCallRecord Spent(double usd) => new()
        {
            Service = "Stratum", Lane = "engineer", Router = "paid", ModelServed = "m", Billing = "per_token", CostUsd = usd, PromptTokens = 100, CompletionTokens = 10,
            StartedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), EndedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Attempts = 1,
        };

        [Fact]
        public async Task WithoutALedger_ABudgetStopsAtItsLimit_AndTheCallsReachTheLedgerOnceItIsUp()
        {
            var doc = new LlmRoutingDocument();
            doc.Services["Stratum"] = new LlmRoutePolicy { Budget = new LlmBudget { MonthlyUsd = 10, Action = "block" } };
            var stratum = LlmConsumerCatalog.Callers.StratumEngineer;
            Llm Start() => new() { Routing = LlmRoutingStore.InMemory(doc), ActiveProviderOverride = Llm.LLMProvider.OpenRouter, Standby = new LlmLedgerStandby(dir) };

            // A run with a ledger that spent $6, and saved the totals behind its budget.
            var llm = Start();
            llm.Ledger = NewLedger();
            llm.Book(Spent(6));
            await llm.Ledger.FlushAsync();
            llm.SyncStandby();
            await llm.Ledger.DisposeAsync();

            // The next run cannot open it: under the limit work goes on, at the limit it stops.
            llm = Start();
            Assert.Equal(6, llm.UsageNow("Stratum")!.MonthCostUsd, 6);
            Assert.False(llm.ResolveRouteNow(stratum).IsBlocked);
            llm.Book(Spent(1.5));
            Assert.False(llm.ResolveRouteNow(stratum).IsBlocked);
            llm.Book(Spent(3));
            Assert.True(llm.ResolveRouteNow(stratum).IsBlocked);

            // Another restart, still without a ledger, forgets nothing.
            llm = Start();
            // (the $6 behind the service's budget was saved; the lane has no budget of its own)
            Assert.Equal(10.5, llm.UsageNow("Stratum")!.MonthCostUsd, 6);
            Assert.True(llm.ResolveRouteNow(stratum).IsBlocked);

            // The ledger comes up: every call is booked once, however often the hand-over is asked for.
            llm.Ledger = NewLedger();
            for (int i = 0; i < 3; i++) { llm.SyncStandby(); await llm.Ledger.FlushAsync(); }
            Assert.Equal(10.5, llm.UsageNow("Stratum")!.MonthCostUsd, 6);
            Assert.Equal(3, llm.Ledger.Db.QueryCalls(new LlmCallFilter { FromMs = 0, ToMs = long.MaxValue }, out _).Count);
            Assert.False(File.Exists(Path.Combine(dir, "unrecorded-calls.jsonl")));
            Assert.False(File.Exists(Path.Combine(dir, "unrecorded-calls.handover.jsonl")));
            await llm.Ledger.DisposeAsync();
            Assert.Equal(10.5, new LlmLedgerStandby(dir).Usage("Stratum").MonthCostUsd, 6);
        }

        [Fact]
        public async Task AHandOverCutOffByARestart_BooksNoCallTwice()
        {
            var standby = new LlmLedgerStandby(dir);
            standby.Record(Spent(1), null);
            standby.Record(Spent(2), null);
            var ledger = NewLedger();
            Assert.False(standby.HandOver(ledger)); // the file is still there when the process dies
            await ledger.FlushAsync();
            await ledger.DisposeAsync();

            ledger = NewLedger();
            var next = new LlmLedgerStandby(dir);
            Assert.False(next.HandOver(ledger));
            await ledger.FlushAsync();
            Assert.True(next.HandOver(ledger));
            Assert.Equal(3, ledger.Usage("Stratum").MonthCostUsd, 6);
            await ledger.DisposeAsync();
        }
    }
}
