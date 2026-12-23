using System.Net;
using System.Reflection;
using System.Text;
using Omnipotent.Services.KliveLLM;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.AuditFixes.P017_KliveLLM
{
    /// <summary>
    /// QueryLLM conversations and streamed replies: a call without a session id keeps nothing, a failed
    /// turn leaves no unanswered user message behind, and a stream that drops before the provider's
    /// finish_reason is never returned (or dispatched) as a finished turn.
    /// </summary>
    public class KliveLLMSessionAndStreamTests
    {
        private const string Reply = "{\"id\":\"gen-1\",\"model\":\"test/model\",\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"ok\"}}],"
            + "\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":1,\"total_tokens\":11}}";

        private static LlmService Service(HttpMessageHandler handler)
        {
            var service = new LlmService(new HttpClient(handler))
            {
                Routing = LlmRoutingStore.InMemory(new LlmRoutingDocument()),
                ActiveProviderOverride = LlmService.LLMProvider.OpenRouter,
            };
            service.RouterConfigurationOverride = router => router.IsLocal ? null : new LlmService.RemoteLLMProviderConfiguration(
                LlmService.LLMProvider.OpenRouter, router.Name, "https://provider.test/v1/chat/completions", "key", "test/model");
            return service;
        }

        private static int SessionCount(LlmService service)
        {
            var field = typeof(LlmService).GetField("sessions", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var map = (System.Collections.IDictionary)field.GetValue(service)!;
            lock (map) return map.Count;
        }

        [Fact]
        public async Task AQueryWithoutASessionId_KeepsNoSession()
        {
            var service = Service(new Handler((_, _) => Json(Reply)));

            for (int i = 0; i < 5; i++)
            {
                var response = await service.QueryLLM("classify this " + i, systemPrompt: "You classify.");
                Assert.True(response.Success);
                Assert.Equal("ok", response.Response);
                Assert.Null(response.SessionId);
            }

            Assert.Equal(0, SessionCount(service));
        }

        [Fact]
        public async Task AFailedTurn_IsNotSentAgainWithTheNextMessage()
        {
            var bodies = new List<string>();
            int call = 0;
            var service = Service(new Handler((_, body) =>
            {
                lock (bodies) bodies.Add(body);
                // The second message is refused outright (not retried).
                return Interlocked.Increment(ref call) == 2
                    ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":{\"message\":\"bad\"}}") }
                    : Json(Reply);
            }));

            Assert.True((await service.QueryLLM("first message", "discord-channel-1")).Success);
            await Assert.ThrowsAnyAsync<Exception>(() => service.QueryLLM("lost message", "discord-channel-1"));
            var third = await service.QueryLLM("third message", "discord-channel-1");

            Assert.True(third.Success);
            string last = bodies[^1];
            Assert.Contains("first message", last);
            Assert.Contains("third message", last);
            Assert.DoesNotContain("lost message", last);
            Assert.Equal(1, SessionCount(service));
        }

        [Theory]
        [InlineData(false)] // the connection is reset
        [InlineData(true)]  // a gateway whose upstream died closes the body normally
        public async Task AStreamThatDropsBeforeItFinishes_IsRetried_AndItsHalfWrittenToolCallIsNeverDispatched(bool endsNormally)
        {
            string partial =
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Working\"}}]}\n\n" +
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"run_code\",\"arguments\":\"{\\\"code\\\":\\\"del\"}}]}}]}\n\n";
            int requests = 0;
            var service = Service(new Handler((_, body) =>
            {
                Interlocked.Increment(ref requests);
                bool streamed = Newtonsoft.Json.Linq.JObject.Parse(body).Value<bool?>("stream") == true;
                if (!streamed) return Json(Reply);
                var content = new StreamContent(new DroppingStream(partial, endsNormally));
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }));

            service.StartToolSession("agent-1", "SYSTEM");
            service.AppendUserMessageToToolSession("agent-1", "do it");
            var dispatched = new List<HFWrapper.HFToolCall>();
            var response = await service.QueryToolSessionAsync("agent-1", new List<HFWrapper.HFTool>(),
                onToken: _ => { }, onToolCallComplete: tc => { lock (dispatched) dispatched.Add(tc); });

            Assert.Empty(dispatched);
            Assert.True(response.Success);
            Assert.Equal("ok", response.Response);
            Assert.True(response.ToolCalls == null || response.ToolCalls.Count == 0);
            Assert.Equal(2, requests);
        }

        [Theory]
        // OpenRouter's documented shape, the error alone, and finish_reason "error" alone.
        [InlineData("{\"error\":{\"code\":502,\"message\":\"Provider disconnected\"},\"choices\":[{\"index\":0,\"delta\":{\"content\":\"\"},\"finish_reason\":\"error\"}]}")]
        [InlineData("{\"error\":{\"code\":502,\"message\":\"Provider disconnected\"}}")]
        [InlineData("{\"error\":null,\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"ERROR\"}]}")]
        public async Task AStreamThatReportsAnUpstreamError_IsRetried_AndItsHalfWrittenToolCallIsNeverDispatched(string errorChunk)
        {
            string failed =
                "data: {\"error\":null,\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"run_code\",\"arguments\":\"{\\\"code\\\":\\\"del\"}}]}}]}\n\n" +
                "data: " + errorChunk + "\n\n" +
                "data: [DONE]\n\n";
            int requests = 0;
            var service = Service(new Handler((_, body) =>
            {
                Interlocked.Increment(ref requests);
                bool streamed = Newtonsoft.Json.Linq.JObject.Parse(body).Value<bool?>("stream") == true;
                if (!streamed) return Json(Reply);
                var content = new StreamContent(new DroppingStream(failed, endsNormally: true));
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }));

            service.StartToolSession("agent-4", "SYSTEM");
            service.AppendUserMessageToToolSession("agent-4", "do it");
            var dispatched = new List<HFWrapper.HFToolCall>();
            var response = await service.QueryToolSessionAsync("agent-4", new List<HFWrapper.HFTool>(),
                onToken: _ => { }, onToolCallComplete: tc => { lock (dispatched) dispatched.Add(tc); });

            Assert.Empty(dispatched);
            Assert.True(response.Success);
            Assert.Equal("ok", response.Response);
            Assert.Equal("stop", response.FinishReason);
            Assert.True(response.ToolCalls == null || response.ToolCalls.Count == 0);
            Assert.Equal(2, requests);
        }

        [Fact]
        public async Task ABufferedReplyThatReportsAnUpstreamError_IsRetried()
        {
            const string cutOff = "{\"id\":\"gen-0\",\"choices\":[{\"index\":0,\"finish_reason\":\"error\",\"error\":{\"code\":502,\"message\":\"Provider disconnected\"},"
                + "\"message\":{\"role\":\"assistant\",\"content\":\"Half an ans\"}}]}";
            int requests = 0;
            var service = Service(new Handler((_, _) => Json(Interlocked.Increment(ref requests) == 1 ? cutOff : Reply)));

            var response = await service.QueryLLM("hello");

            Assert.True(response.Success);
            Assert.Equal("ok", response.Response);
            Assert.Equal(2, requests);
        }

        [Fact]
        public async Task AStreamThatDropsAfterItsFinishReason_IsKept()
        {
            string complete =
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"All done\"},\"finish_reason\":\"stop\"}]}\n\n";
            int requests = 0;
            var service = Service(new Handler((_, _) =>
            {
                Interlocked.Increment(ref requests);
                var content = new StreamContent(new DroppingStream(complete));
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }));

            service.StartToolSession("agent-2", "SYSTEM");
            service.AppendUserMessageToToolSession("agent-2", "do it");
            var response = await service.QueryToolSessionAsync("agent-2", new List<HFWrapper.HFTool>(), onToken: _ => { });

            Assert.True(response.Success);
            Assert.Equal("All done", response.Response);
            Assert.Equal("stop", response.FinishReason);
            Assert.Equal(1, requests);
        }

        [Fact]
        public async Task AStreamThatSendsDoneWithoutAFinishReason_IsKept()
        {
            const string complete = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"All done\"}}]}\n\ndata: [DONE]\n\n";
            int requests = 0;
            var service = Service(new Handler((_, _) =>
            {
                Interlocked.Increment(ref requests);
                var content = new StreamContent(new DroppingStream(complete, endsNormally: true));
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }));

            service.StartToolSession("agent-3", "SYSTEM");
            service.AppendUserMessageToToolSession("agent-3", "do it");
            var response = await service.QueryToolSessionAsync("agent-3", new List<HFWrapper.HFTool>(), onToken: _ => { });

            Assert.Equal("All done", response.Response);
            Assert.Equal(1, requests);
        }

        [Fact]
        public async Task ARemoteCallThatSweepsAnIdleLocalSession_ReleasesItsNativeContext()
        {
            var service = Service(new Handler((_, _) => Json(Reply)));
            // Built as a remote session (no model is loaded here), then marked local and long idle.
            var idle = new LlmService.KliveLLMSession(service, false)
            {
                sessionId = "old-local-chat",
                isChat = true,
                isLocalLLM = true,
                lastUpdated = DateTime.UtcNow - TimeSpan.FromDays(3),
            };
            var field = typeof(LlmService).GetField("sessions", BindingFlags.NonPublic | BindingFlags.Instance)!;
            ((Dictionary<string, LlmService.KliveLLMSession>)field.GetValue(service)!)[idle.sessionId] = idle;

            Assert.True((await service.QueryLLM("hello", "remote-chat")).Success);

            Assert.True(idle.released);
            Assert.Equal(1, SessionCount(service));
        }

        [Fact]
        public void TheLocalModelIsWanted_WhileTheProviderIsRemote_IfTheRoutingUsesIt()
        {
            var service = Service(new Handler((_, _) => Json(Reply)));
            Assert.False(service.LocalModelWanted());

            void Route(Action<LlmRoutingDocument> change)
            {
                var doc = new LlmRoutingDocument();
                change(doc);
                service.Routing = LlmRoutingStore.InMemory(doc);
            }
            var local = new LlmRoutePolicy { Router = LlmRouterIds.Local };

            Route(d => d.Lanes["OmniscienceV3/background"] = local);
            Assert.True(service.LocalModelWanted());
            Route(d => d.Services["OmniscienceV3"] = local);
            Assert.True(service.LocalModelWanted());
            Route(d => d.Default = local);
            Assert.True(service.LocalModelWanted());
            Route(d => d.Services["OmniscienceV3"] = new LlmRoutePolicy { Router = LlmRouterIds.OpenRouterFree });
            Assert.False(service.LocalModelWanted());
        }

        [Fact]
        public void TheDefaultLlamaArchive_HasABuiltInHash_AndACustomOneNeedsTheSetting()
        {
            Assert.Equal(LlmService.DefaultLlamaBinariesSha256, LlmService.ExpectedLlamaBinariesSha256(LlmService.DefaultLlamaBinariesUrl, ""));
            Assert.Null(LlmService.ExpectedLlamaBinariesSha256("https://example.test/llama.zip", " "));
            Assert.Equal("abc", LlmService.ExpectedLlamaBinariesSha256("https://example.test/llama.zip", " abc "));

            // The default URL serves the archive tracked in this repository.
            using var archive = File.OpenRead(Path.Combine(RepoRoot(), "OldCPULLamaBinaries.zip"));
            Assert.Equal(LlmService.DefaultLlamaBinariesSha256, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(archive)), ignoreCase: true);
        }

        private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string here = "")
        {
            string? folder = Path.GetDirectoryName(here);
            while (folder != null && !File.Exists(Path.Combine(folder, "Omnipotent.sln"))) folder = Path.GetDirectoryName(folder);
            return folder ?? throw new InvalidOperationException("Omnipotent.sln was not found above " + here);
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        private sealed class Handler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, string, HttpResponseMessage> answer;
            public Handler(Func<HttpRequestMessage, string, HttpResponseMessage> answer) => this.answer = answer;
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
                return answer(request, body);
            }
        }

        /// <summary>Serves a prefix, then fails the next read as a reset connection would, or ends the body.</summary>
        private sealed class DroppingStream : Stream
        {
            private readonly byte[] prefix;
            private readonly bool endsNormally;
            private int position;

            public DroppingStream(string prefix, bool endsNormally = false)
            {
                this.prefix = Encoding.UTF8.GetBytes(prefix);
                this.endsNormally = endsNormally;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (position >= prefix.Length && endsNormally) return ValueTask.FromResult(0);
                if (position >= prefix.Length) throw new IOException("The connection was reset.");
                int n = Math.Min(buffer.Length, prefix.Length - position);
                prefix.AsMemory(position, n).CopyTo(buffer);
                position += n;
                return ValueTask.FromResult(n);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("async only");
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
