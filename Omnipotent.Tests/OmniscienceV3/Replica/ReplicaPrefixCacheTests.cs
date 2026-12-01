using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3.Replica;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Tests.OmniscienceV3.Knowledge;
using Xunit.Abstractions;

namespace Omnipotent.Tests.OmniscienceV3.Replica
{
    /// <summary>
    /// How much of what a replica evaluation sends a prefix cache can serve, replayed from the fake gateway's journal with
    /// the tools laid out ahead of the conversation and a forced call shown its forced tool only (as AIRouter does). From 24
    /// to 29 Nov 2026 Omniscience's background lane ran at 38.0% of its prompt tokens cached; one evaluation job sent 41.6M
    /// of the week's 58M at 36.8% and the key lost access to the model mid-run. Invented people and text only.
    /// </summary>
    public class ReplicaPrefixCacheTests
    {
        private readonly ITestOutputHelper output;

        public ReplicaPrefixCacheTests(ITestOutputHelper output) => this.output = output;

        private static readonly string[] Purposes = { "replica.eval.compose", "replica.judge", "replica.discriminate" };

        /// <summary>A compose request's prompt without the per-candidate burst instruction: what every call made for one
        /// held-out reply shares.</summary>
        private static string PromptOf(LlmRequest r)
        {
            string last = r.Turns[^1].Content;
            int cut = last.LastIndexOf("\n(Write ", StringComparison.Ordinal);
            return (r.SystemPrompt ?? "") + "\u0001" + string.Join("\u0001", r.Turns.Take(r.Turns.Count - 1).Select(t => t.Content)) + "\u0001" + (cut < 0 ? last : last[..cut]);
        }

        [Fact]
        public async Task WhatAReplicaEvaluationSends_AndHowMuchOfItACacheHolds()
        {
            // A window the synthetic archive overfills from its second quarter on, so the core has to choose its exemplars (live,
            // 262,144 tokens against years of messages); the shares below are for prompts of about 8,000 tokens, where a
            // judge's own question is a larger part of its prompt than it is live (about 195,000).
            await using var h = await ReplicaHarness.StartAsync(configure: x => x.Llm.ContextWindow = 14_000);
            await h.Runtime.Host.Settings.SetAsync("replica.eval_pairs", 12, "test");
            await h.Runtime.Host.Settings.SetAsync("replica.tune_pairs", 12, "test");
            await h.Runtime.Host.Settings.SetAsync("replica.candidates_interactive", 3, "test");
            var v = await h.TrainAsync(Personas.Lena);
            Assert.Equal(VersionStates.Ready, v.State);

            var journal = h.Llm.Journal.Where(e => e.Request == null || Purposes.Contains(e.Request.Purpose)).ToList();
            var requests = journal.Where(e => e.Request != null).Select(e => e.Request!).ToList();
            var replay = PrefixCacheReplay.Of(journal);
            Assert.Equal(requests.Count, replay.Calls.Count);

            // Which compose is the first of its prompt (a reply under one config prefills what follows the shared part of its
            // prompt), which one comes back to a prompt sent before.
            var firstSeen = new HashSet<string>(StringComparer.Ordinal);
            var kinds = new List<string>();
            foreach (var r in requests)
            {
                if (r.Purpose != "replica.eval.compose") { kinds.Add(r.Purpose); continue; }
                kinds.Add(firstSeen.Add(PromptOf(r)) ? "replica.eval.compose (new prompt)" : "replica.eval.compose (prompt again)");
            }
            string Table(PrefixCacheReplay rp)
            {
                var kindOf = rp.Calls.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => kinds[x.i], ReferenceEqualityComparer.Instance);
                return rp.Table(c => kindOf[c]);
            }
            output.WriteLine(Table(replay));
            // The replay above forgets nothing, which flatters any order of work. The provider's cache is shared with other
            // tenants and drops what was sent long ago: with only the last 8 requests held, a prompt sent again after a
            // whole pass over the other replies (one config after another, as until 1 Dec 2026) is cold again.
            var bounded = PrefixCacheReplay.Of(journal, capacity: 8);
            output.WriteLine("with a cache that holds only the last 8 requests:");
            output.WriteLine(Table(bounded));
            var metrics = RJson.Read<ReplicaMetricsDto>(v.MetricsJson)!;
            output.WriteLine($"{metrics.Evaluated} test replies judged, {metrics.Tuning.Count} configs tuned on the tuning split");

            // Judge and discriminator ask over the prompt the candidates were composed on, with no tool ahead of it: all of it
            // is served from cache but their own question.
            string? lastCompose = null;
            for (int i = 0; i < requests.Count; i++)
            {
                var call = replay.Calls[i];
                string last = requests[i].Turns[^1].Content;
                if (requests[i].Purpose == "replica.eval.compose") lastCompose = last;
                else
                {
                    Assert.Null(requests[i].OutputSchema);
                    Assert.NotNull(lastCompose);
                    int common = 0;
                    while (common < Math.Min(last.Length, lastCompose!.Length) && last[common] == lastCompose[common]) common++;
                    int own = (last.Length - common) / 4;
                    Assert.True(call.PromptTokens - call.CachedTokens <= own + 16, $"{requests[i].Purpose} prefilled {call.PromptTokens - call.CachedTokens:N0} tokens for a question of {own:N0}");
                    // About 99.9% at the live prompt size; the smallest prompts here (an early cutoff, ~4,000 tokens) still 95%.
                    Assert.True(call.CachedTokens >= 0.95 * call.PromptTokens, $"{requests[i].Purpose}: {call.CachedTokens:N0} of {call.PromptTokens:N0} cached");
                }
                // Every compose after the first of its prompt (the next candidate, the next config) is served whole.
                if (kinds[i] == "replica.eval.compose (prompt again)")
                    Assert.True(call.CachedTokens >= 0.99 * call.PromptTokens, $"{kinds[i]}: {call.CachedTokens:N0} of {call.PromptTokens:N0} cached");
            }

            // Pair-major: every config of one held-out reply is sent back to back, so no prompt comes back after another one.
            var composes = requests.Where(r => r.Purpose == "replica.eval.compose").Select(PromptOf).ToList();
            var closed = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 1; i < composes.Count; i++)
            {
                if (composes[i] == composes[i - 1]) continue;
                closed.Add(composes[i - 1]);
                Assert.False(closed.Contains(composes[i]), $"compose {i} returns to a prompt sent before another one");
            }
            Assert.Contains(requests, r => r.Purpose == "replica.eval.compose" && r.Sampling?.Temperature != requests.First(x => x.Purpose == "replica.eval.compose").Sampling?.Temperature);

            // A new held-out reply re-reads only what follows the shared layer of its cutoff's core; one with the same addressee
            // and context as the reply before it, only what follows the core.
            int sharedChanges = 0, sameGroup = 0;
            string? previousCore = null, previousGroup = null;
            for (int i = 0; i < requests.Count; i++)
            {
                if (kinds[i] != "replica.eval.compose (new prompt)") continue;
                string first = requests[i].Turns[0].Content;
                int shared = first.IndexOf(ReplicaComposer.AddresseeLayerMark, StringComparison.Ordinal);
                int end = first.IndexOf(ReplicaComposer.EndOfArchive, StringComparison.Ordinal);
                Assert.True(shared > 0 && end > shared, "the core has its two layers");
                string core = first[..shared], group = first[..end];
                int rest = requests[i].Turns.Sum(t => t.Content.Length) + 200;
                var call = replay.Calls[i];
                int prefilled = call.PromptTokens - call.CachedTokens;
                if (core == previousCore)
                {
                    sharedChanges++;
                    Assert.True(prefilled <= (rest - shared) / 4, $"a new reply on the same shared layer prefilled {prefilled:N0} tokens of {call.PromptTokens:N0}; {(rest - shared) / 4:N0} follow the shared layer");
                }
                if (group == previousGroup)
                {
                    sameGroup++;
                    Assert.True(prefilled <= (rest - end) / 4, $"a new reply on the same core prefilled {prefilled:N0} tokens of {call.PromptTokens:N0}; {(rest - end) / 4:N0} follow the core");
                }
                previousCore = core;
                previousGroup = group;
            }
            output.WriteLine($"{sharedChanges} new replies began on the shared layer of the reply before them, {sameGroup} on its whole core");
            Assert.True(sharedChanges > 0 && sameGroup > 0, $"{sharedChanges} shared-layer and {sameGroup} same-core changes of reply");

            // The scheduler never sees a warm prefix lost: a key is one composed prompt, so every later call on it shares
            // nine tenths of the one before.
            Assert.DoesNotContain(replay.Calls, c => c.CountsAsLostPrefix);
            Assert.True(PrefixCacheReplay.Share(replay.Calls) >= 0.85, $"the evaluation was {PrefixCacheReplay.Share(replay.Calls):P1} cached");
        }

        private static async Task<ReplicaHarness> StartAsync(Func<LlmRequest, LlmResult?>? provider = null)
        {
            var h = await ReplicaHarness.StartAsync(configure: x => { x.Llm.ContextWindow = 14_000; x.Llm.Override = provider; });
            await h.Runtime.Host.Settings.SetAsync("replica.eval_pairs", 12, "test");
            await h.Runtime.Host.Settings.SetAsync("replica.tune_pairs", 12, "test");
            await h.Runtime.Host.Settings.SetAsync("replica.candidates_interactive", 3, "test");
            return h;
        }

        /// <summary>
        /// A prompt that overflows the provider's real window is repacked once, and the rest of the run uses the size that
        /// fit. On 28 Nov 2026 each of a reply's candidates sent the overflowing prompt again before repacking, and the judge
        /// and discriminator sent it un-shrunk and overflowed too, leaving those replies unjudged.
        /// </summary>
        [Fact]
        public async Task APromptThatOverflowsShrinksOnce_ForTheRestOfTheRun()
        {
            // The largest core the run composes, measured on a run whose provider takes everything. (The core, not the whole
            // prompt: a judge's question adds to the prompt, never to the core, and a repack shrinks the core.)
            static int Core(LlmRequest r)
            {
                string first = r.Turns[0].Content;
                int end = first.IndexOf(ReplicaComposer.EndOfArchive, StringComparison.Ordinal);
                return end < 0 ? first.Length : end;
            }
            int largest;
            await using (var probe = await StartAsync())
            {
                await probe.TrainAsync(Personas.Lena);
                largest = probe.Llm.Requests.Where(r => Purposes.Contains(r.Purpose)).Max(Core);
            }

            // The same run against a provider whose real window is a little smaller than the one it states.
            var overflowed = new List<LlmRequest>();
            await using var h = await StartAsync(r =>
            {
                if (!Purposes.Contains(r.Purpose) || Core(r) <= 0.97 * largest) return null;
                lock (overflowed) overflowed.Add(r);
                return ScriptedLlm.Error(LlmErrorKind.ContextOverflow, "This model's maximum context length is 14000 tokens (test).");
            });
            var v = await h.TrainAsync(Personas.Lena);
            Assert.Equal(VersionStates.Ready, v.State);
            var metrics = RJson.Read<ReplicaMetricsDto>(v.MetricsJson)!;
            output.WriteLine($"{overflowed.Count} request(s) overflowed; {metrics.Evaluated} test replies judged, {metrics.Failed} failed");

            Assert.Single(overflowed);
            Assert.Equal("replica.eval.compose", overflowed[0].Purpose);
            // Nothing was left unjudged by an overflow: the judge and the discriminator asked over the prompt that fit.
            using var c = h.Runtime.Stores.Intel.OpenRead();
            var outcomes = c.Query(null, "SELECT outcome FROM replica_eval_items WHERE version_id=$v", r => r.GetString(0), ("$v", v.VersionId));
            Assert.DoesNotContain("unjudged", outcomes);
            Assert.DoesNotContain("failed", outcomes);
            var sent = h.Llm.Requests.Where(r => Purposes.Contains(r.Purpose)).ToList();
            int first = sent.IndexOf(overflowed[0]);
            Assert.All(sent.Skip(first + 1), r => Assert.True(Core(r) <= 0.97 * largest, $"{r.Purpose} sent a core of {Core(r):N0} characters after the overflow"));
        }
    }
}
