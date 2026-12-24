using System.IO.Pipelines;
using System.Net;
using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>
    /// A long answer nobody watches is received as a stream, so the time one request may take covers the wait for its first
    /// byte and no longer the whole of the writing. What the caller gets must be what the buffered path gives it.
    /// </summary>
    public class LongAnswerTests
    {
        private const int Long = LlmService.LongAnswerTokens;

        private static bool Streamed(string body) => JObject.Parse(body).Value<bool>("stream");

        // ── one answer, in both of the forms a provider gives it ──

        private static JObject Answer(string content, string finish, params (string Name, string Arguments)[] calls)
        {
            var message = new JObject { ["role"] = "assistant", ["content"] = content };
            if (calls.Length > 0)
                message["tool_calls"] = new JArray(calls.Select((c, i) => new JObject
                {
                    ["id"] = "call-" + i, ["type"] = "function", ["function"] = new JObject { ["name"] = c.Name, ["arguments"] = c.Arguments },
                }));
            return new JObject
            {
                ["id"] = "gen-1", ["model"] = "served", ["usage"] = JObject.Parse(LlmSendingKit.Usage),
                ["choices"] = new JArray(new JObject { ["index"] = 0, ["finish_reason"] = finish, ["message"] = message }),
            };
        }

        private static IEnumerable<string> Pieces(string text) => text.Chunk(7).Select(c => new string(c));

        private static List<string> Lines(JObject answer)
        {
            var lines = new List<string> { ": keep-alive\n\n" };
            void Add(JObject delta, string? finish = null) => lines.Add("data: " + new JObject
            {
                ["id"] = answer["id"], ["model"] = answer["model"], ["choices"] = new JArray(new JObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish }),
            }.ToString(Newtonsoft.Json.Formatting.None) + "\n\n");

            var choice = (JObject)answer["choices"]![0]!;
            var message = (JObject)choice["message"]!;
            Add(new JObject { ["role"] = "assistant", ["content"] = "" });
            foreach (string piece in Pieces(message.Value<string>("content")!)) Add(new JObject { ["content"] = piece });
            int index = 0;
            foreach (var call in message["tool_calls"] ?? new JArray())
            {
                Add(new JObject { ["tool_calls"] = new JArray(new JObject { ["index"] = index, ["id"] = call["id"], ["type"] = "function", ["function"] = new JObject { ["name"] = call["function"]!["name"], ["arguments"] = "" } }) });
                foreach (string piece in Pieces(call["function"]!.Value<string>("arguments")!))
                    Add(new JObject { ["tool_calls"] = new JArray(new JObject { ["index"] = index, ["function"] = new JObject { ["arguments"] = piece } }) });
                index++;
            }
            Add(new JObject(), choice.Value<string>("finish_reason"));
            lines.Add("data: " + new JObject { ["id"] = answer["id"], ["model"] = answer["model"], ["choices"] = new JArray(), ["usage"] = answer["usage"] }.ToString(Newtonsoft.Json.Formatting.None) + "\n\n");
            lines.Add("data: [DONE]\n\n");
            return lines;
        }

        private static HttpResponseMessage Sse(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "text/event-stream") };

        /// <summary>A body written line by line with a wait before each; at the end it closes, or stays open and silent.</summary>
        private static HttpResponseMessage Dribble(IEnumerable<string> lines, TimeSpan each, bool thenSilent = false)
        {
            var pipe = new Pipe();
            _ = Task.Run(async () =>
            {
                foreach (string line in lines)
                {
                    await Task.Delay(each);
                    if ((await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(line))).IsCompleted) return; // hung up on
                }
                if (!thenSilent) await pipe.Writer.CompleteAsync();
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) };
        }

        private static Task<LlmResult> Ask(LlmService service, LlmRequest request) => service.QueryAsync(request).WaitAsync(TimeSpan.FromSeconds(30));

        // ── the same answer ──

        private static readonly LlmOutputSchema Facts = new("emit_facts", "Facts.", JObject.Parse("{\"type\":\"object\",\"properties\":{\"facts\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}}}"));
        private static readonly LlmOutputSchema Verdict = new("emit_verdict", "A verdict.", JObject.Parse("{\"type\":\"object\",\"properties\":{\"ok\":{\"type\":\"boolean\"}}}"));
        private const string FactsJson = "{\"facts\":[\"plays the \\\"cello\\\"\",\"lives in Zürich\"]}";

        public static IEnumerable<object[]> Answers() => new[]
        {
            new object[] { "text", "" }, new object[] { "tool", "" }, new object[] { "family", "" }, new object[] { "truncated-text", "Truncated" },
            new object[] { "truncated-tool", "Truncated" }, new object[] { "no-answer", "NoStructuredOutput" }, new object[] { "gemma", "" },
        };

        [Theory]
        [MemberData(nameof(Answers))]
        public async Task Streamed_TheCallerGetsWhatTheBufferedPathGives_ForTheSameRequest(string kind, string error)
        {
            var request = LlmSendingKit.Request("omniscience-bg-" + kind, maxOutput: Long);
            if (!kind.EndsWith("text")) request = request with { OutputSchema = Facts };
            if (kind == "family") request = request with { SchemaFamily = new[] { Facts, Verdict } };
            var answer = kind switch
            {
                "text" => Answer("A long answer, in two sentences. This is the second.", "stop"),
                "tool" => Answer("", "tool_calls", ("emit_facts", FactsJson)),
                "family" => Answer("", "tool_calls", ("record_answer", "{\"emit_facts\":" + FactsJson + "}")),
                "truncated-text" => Answer("A long answer that was cut", "length"),
                "truncated-tool" => Answer("", "length", ("emit_facts", FactsJson[..20])),
                "no-answer" => Answer("There is nothing to say.", "stop"),
                _ => Answer("<|tool_call>call:emit_facts{facts:<|\"|>one<|\"|>}<tool_call|>", "stop"),
            };

            async Task<(LlmResult Result, string Body)> Run(bool on)
            {
                var provider = new FakeProvider((body, _) => Streamed(body) ? Sse(string.Concat(Lines(answer))) : LlmSendingKit.Json(answer.ToString()));
                var result = await Ask(LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter(), _ => on), request);
                return (result with { LatencyMs = 0, RequestBytes = 0 }, Assert.Single(provider.Bodies));
            }
            var before = await Run(false);
            var after = await Run(true);

            Assert.False(Streamed(before.Body));
            Assert.True(Streamed(after.Body));
            Assert.Equal(before.Result, after.Result);
            Assert.Equal(error.Length == 0 ? "None" : error, after.Result.ErrorKind.ToString());
            Assert.Equal((1200, 1000, 30), (after.Result.PromptTokens, after.Result.CachedTokens, after.Result.CompletionTokens));

            // The model is sent the same request: only how the answer travels differs.
            var sent = JObject.Parse(after.Body);
            Assert.True(sent["stream_options"]!.Value<bool>("include_usage"));
            sent.Remove("stream_options");
            sent["stream"] = false;
            Assert.Equal(JObject.Parse(before.Body).ToString(), sent.ToString());
        }

        /// <summary>Some routers accept stream=true and answer with one ordinary reply all the same.</summary>
        [Theory]
        [InlineData("text", true)]
        [InlineData("tool", false)]
        [InlineData("truncated-tool", true)]
        public async Task ARouterThatDoesNotStream_IsReadAsTheBufferedPathReadsIt(string kind, bool indented)
        {
            var request = LlmSendingKit.Request("omniscience-bg-plain-" + kind, maxOutput: Long);
            if (kind != "text") request = request with { OutputSchema = Facts };
            var answer = kind switch
            {
                "text" => Answer("{ not JSON, and\nnot data: either", "stop"),
                "tool" => Answer("", "tool_calls", ("emit_facts", FactsJson)),
                _ => Answer("", "length", ("emit_facts", FactsJson[..20])),
            };
            async Task<LlmResult> Run(bool on)
            {
                var provider = new FakeProvider((_, _) => LlmSendingKit.Json("\n " + answer.ToString(indented ? Newtonsoft.Json.Formatting.Indented : Newtonsoft.Json.Formatting.None)));
                var result = await Ask(LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter(), _ => on), request);
                Assert.Equal(on, Streamed(Assert.Single(provider.Bodies)));
                return result with { LatencyMs = 0, RequestBytes = 0 };
            }
            var before = await Run(false);
            Assert.Equal(before, await Run(true));
            Assert.Equal((kind != "truncated-tool", 1200), (before.Success, before.PromptTokens));
        }

        [Fact]
        public async Task HalfAnOrdinaryReply_IsAFailure()
        {
            var provider = new FakeProvider((_, _) => LlmSendingKit.Json(Answer("An answer that will not be finished.", "stop").ToString()[..200]));
            Assert.False((await Ask(LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter()), LlmSendingKit.Request("omniscience-bg-half", maxOutput: Long))).Success);
            Assert.Equal(1, provider.Count);
        }

        [Theory]
        [InlineData(1, 0)]  // neither token counts nor an end
        [InlineData(0, 1200)] // the counts came, and then nothing
        public async Task AFinishedAnswerWhoseStreamStaysOpen_IsReturned_AndItsSlotGivenBack(int withoutCounts, int counted)
        {
            var lines = Lines(Answer("All of it.", "stop"));
            var provider = new FakeProvider((_, _) => Dribble(lines.Take(lines.Count - 1 - withoutCounts), TimeSpan.Zero, thenSilent: true));
            var service = LlmSendingKit.Service(provider);
            service.LongAnswers = Limits() with { AfterFinish = TimeSpan.FromMilliseconds(200) }; // silence itself is 5 s
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var result = await Ask(service, LlmSendingKit.Request("omniscience-bg-open", maxOutput: Long));
            Assert.True(result.Success, result.ErrorMessage);
            Assert.InRange(clock.ElapsedMilliseconds, 0, 4_500);
            Assert.Equal(("All of it.", "stop", counted), (result.Text, result.FinishReason, result.PromptTokens));
            Assert.Equal(1, provider.Count);
            Assert.Equal(0, service.FairUse.Describe().InFlight);
        }

        [Fact]
        public async Task AnAnswerThatTakesLongerThanARequestMay_ComesBackFromOneSend()
        {
            // Two tenths of a second stand for the five minutes; the answer takes several times that.
            var answer = Answer("", "tool_calls", ("emit_facts", FactsJson));
            var request = LlmSendingKit.Request("omniscience-bg-slow", maxOutput: Long) with { OutputSchema = Facts };
            FakeProvider Slow() => new(async (body, _, ct) =>
            {
                if (Streamed(body)) return Dribble(Lines(answer), TimeSpan.FromMilliseconds(60));
                await Task.Delay(TimeSpan.FromSeconds(20), ct);
                return LlmSendingKit.Json(answer.ToString());
            });

            var before = Slow();
            var timedOut = await Ask(LlmSendingKit.Service(before, LlmSendingKit.OnAddedRouter(), _ => false, timeout: TimeSpan.FromMilliseconds(200)), request);
            Assert.False(timedOut.Success);
            Assert.Equal(3, before.Count);

            var after = Slow();
            var whole = await Ask(LlmSendingKit.Service(after, LlmSendingKit.OnAddedRouter(), timeout: TimeSpan.FromMilliseconds(200)), request);
            Assert.True(whole.Success, whole.ErrorMessage);
            Assert.Equal(FactsJson, whole.StructuredJson);
            Assert.Equal(1, after.Count);
        }

        // ── which calls ──

        [Theory]
        [InlineData(AIRouterWorkClass.Background, Long, true, true)]
        [InlineData(AIRouterWorkClass.Background, Long - 1, true, false)]
        [InlineData(AIRouterWorkClass.Background, null, true, false)]
        [InlineData(AIRouterWorkClass.Interactive, Long, true, false)]
        [InlineData(AIRouterWorkClass.OneShot, Long, true, false)]
        [InlineData(AIRouterWorkClass.Background, Long, false, false)] // switched off for this router
        public async Task OnlyLongBackgroundAnswers_OnARouterLeftOn_AreStreamed(AIRouterWorkClass workClass, int? maxOutput, bool on, bool streamed)
        {
            var answer = Answer("ok", "stop");
            var provider = new FakeProvider((body, _) => Streamed(body) ? Sse(string.Concat(Lines(answer))) : LlmSendingKit.Json(answer.ToString()));
            var service = LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter(), name => on || name != "KliveLLM_StreamLongAnswers_nvidia");
            Assert.True((await Ask(service, LlmSendingKit.Request("omniscience-which", workClass, maxOutput))).Success);
            Assert.Equal(streamed, Streamed(Assert.Single(provider.Bodies)));
        }

        // ── failures ──

        private static LlmService.LongAnswerLimits Limits(int silenceMs = 5_000, int ceilingMs = 20_000) =>
            new(TimeSpan.FromMilliseconds(silenceMs), TimeSpan.FromMilliseconds(ceilingMs), TimeSpan.FromSeconds(10));

        [Theory]
        [InlineData("drop")]        // the body ends before the answer does
        [InlineData("early-drop")]  // before any of the answer
        [InlineData("error")]       // the router says, in the stream, that the reply failed
        [InlineData("silence")]
        [InlineData("ceiling")]     // it never falls silent, and never ends
        [InlineData("headers")]     // it never starts
        [InlineData("400")]
        [InlineData("413")]
        [InlineData("404")]
        public async Task WhatMayLeaveTheRouterWriting_OrCannotSucceed_IsNotSentAgain(string failure)
        {
            var lines = Lines(Answer("An answer that will not be finished.", "stop"));
            var provider = new FakeProvider(async (_, _, ct) =>
            {
                switch (failure)
                {
                    case "drop": return Sse(string.Concat(lines.Take(4)));
                    case "early-drop": return Sse(lines[0]);
                    case "error": return Sse(string.Concat(lines.Take(4)) + "data: {\"error\":{\"message\":\"upstream died\"},\"choices\":[]}\n\n");
                    case "silence": return Dribble(lines.Take(4), TimeSpan.Zero, thenSilent: true);
                    case "ceiling": return Dribble(Enumerable.Repeat(": keep-alive\n", 2_000), TimeSpan.FromMilliseconds(20));
                    case "headers": await Task.Delay(TimeSpan.FromSeconds(20), ct); return LlmSendingKit.Ok();
                    case "400": return LlmSendingKit.Json("{\"error\":{\"message\":\"This model's maximum context length is 262144 tokens\"}}", HttpStatusCode.BadRequest);
                    case "413": return LlmSendingKit.Json("Request Entity Too Large", HttpStatusCode.RequestEntityTooLarge);
                    default: return LlmSendingKit.Json("{\"error\":{\"message\":\"no such model\"}}", HttpStatusCode.NotFound);
                }
            });
            var service = LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter(), timeout: failure == "headers" ? TimeSpan.FromMilliseconds(300) : null);
            service.LongAnswers = failure switch { "silence" => Limits(silenceMs: 300), "ceiling" => Limits(ceilingMs: 500), _ => Limits() };

            var result = await Ask(service, LlmSendingKit.Request("omniscience-bg-fails", maxOutput: Long));
            Assert.False(result.Success);
            Assert.True(Streamed(Assert.Single(provider.Bodies)));
            Assert.Equal(failure switch { "400" => LlmErrorKind.ContextOverflow, "413" => LlmErrorKind.RequestTooLarge, _ => LlmErrorKind.Other }, result.ErrorKind);
            if (failure == "silence") Assert.Contains("stopped sending data", result.ErrorMessage);
            if (failure == "ceiling") Assert.Contains("still answering after", result.ErrorMessage);
        }

        [Theory]
        [InlineData(HttpStatusCode.TooManyRequests)]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        public async Task ARefusalTheRouterAnswersWith_IsRetriedAsItWasBuffered_AndStaysAStream(HttpStatusCode refusal)
        {
            var provider = new FakeProvider((_, n) => n == 1
                ? LlmSendingKit.Json("{\"error\":{\"message\":\"busy\"}}", refusal, retryAfterSeconds: 1)
                : Sse(string.Concat(Lines(Answer("ok", "stop")))));
            var result = await Ask(LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter()), LlmSendingKit.Request("omniscience-bg-busy", maxOutput: Long));
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(2, provider.Count);
            Assert.All(provider.Bodies, body => Assert.True(Streamed(body)));
        }

        [Fact]
        public async Task AIRoutersRefusalOfAStream_PausesOnce_AndGivesItsSlotBack()
        {
            long ticks = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc).Ticks;
            var provider = new FakeProvider((_, n) => n == 1 ? LlmSendingKit.RateLimited(60) : Sse(string.Concat(Lines(Answer("ok", "stop")))));
            var service = LlmSendingKit.Service(provider);
            service.FairUse = new AIRouterFairUseLimiter(4, 1_000, 10_000_000, () => new DateTime(Interlocked.Read(ref ticks), DateTimeKind.Utc),
                (_, ct) => Task.Delay(5, ct), new PrefixSurvivalMeter());

            var call = service.QueryAsync(LlmSendingKit.Request("omniscience-bg-refused", maxOutput: Long));
            for (int i = 0; i < 2_000 && service.FairUse.Describe().TotalPenalties == 0; i++) await Task.Delay(5);
            await Task.Delay(100);
            Assert.Equal((1, 0), (provider.Count, service.FairUse.Describe().InFlight)); // it waits in the queue, without a slot

            Interlocked.Add(ref ticks, TimeSpan.FromSeconds(61).Ticks);
            var result = await call.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(result.Success, result.ErrorMessage);
            Assert.All(provider.Bodies, body => Assert.True(Streamed(body)));
            var after = service.FairUse.Describe();
            Assert.Equal((2, 1L, 0), (provider.Count, (long)after.TotalPenalties, after.InFlight));
            Assert.True((await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-after", maxOutput: Long)).WaitAsync(TimeSpan.FromSeconds(20))).Success);
            Assert.Equal(0, service.FairUse.Describe().InFlight);
        }

        [Fact]
        public async Task OpenRouterThatCannotFundTheRoom_IsAskedOnceMore_ForWhatItCan()
        {
            var provider = new FakeProvider((_, n) => n == 1
                ? LlmSendingKit.Json("{\"error\":{\"message\":\"This request requires more credits, or fewer max_tokens. You requested up to 20000 tokens, but can only afford 5000.\",\"code\":402}}", HttpStatusCode.PaymentRequired)
                : Sse(string.Concat(Lines(Answer("ok", "stop")))));
            var service = LlmSendingKit.Service(provider, LlmSendingKit.OnOpenRouter());
            var result = await Ask(service, LlmSendingKit.Request("omniscience-bg-poor", maxOutput: 20_000));
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(new[] { 20_000, 4_500 }, provider.Bodies.Select(b => JObject.Parse(b).Value<int>("max_tokens")));
            Assert.All(provider.Bodies, body => Assert.True(Streamed(body)));
        }

        [Fact]
        public async Task AConnectionThatFailsAtOnce_GoesOnToTheBufferedPath()
        {
            var provider = new FakeProvider((_, n) => n == 1 ? throw new HttpRequestException("connection refused") : LlmSendingKit.Ok("made it"));
            var result = await Ask(LlmSendingKit.Service(provider, LlmSendingKit.OnAddedRouter()), LlmSendingKit.Request("omniscience-bg-connect", maxOutput: Long));
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal("made it", result.Text);
            Assert.Equal(new[] { true, false }, provider.Bodies.Select(Streamed));
            Assert.Null(JObject.Parse(provider.Bodies[1])["stream_options"]);
        }

        [Fact]
        public async Task ACancelledCall_EndsAtOnce_AndGivesItsSlotBack()
        {
            var provider = new FakeProvider((_, _) => Dribble(Lines(Answer("never", "stop")).Take(3), TimeSpan.Zero, thenSilent: true));
            var service = LlmSendingKit.Service(provider);
            using var stop = new CancellationTokenSource();
            var call = service.QueryAsync(LlmSendingKit.Request("omniscience-bg-cancel", maxOutput: Long), stop.Token);
            for (int i = 0; i < 1_000 && provider.Count == 0; i++) await Task.Delay(5);
            Assert.Equal(1, service.FairUse.Describe().InFlight);
            stop.Cancel();
            Assert.Equal(LlmErrorKind.Cancelled, (await call.WaitAsync(TimeSpan.FromSeconds(10))).ErrorKind);
            Assert.Equal(0, service.FairUse.Describe().InFlight);
            Assert.Equal(1, provider.Count);
        }
    }
}
