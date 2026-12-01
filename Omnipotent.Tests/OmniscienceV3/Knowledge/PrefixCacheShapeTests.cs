using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Omnipotent.Services.OmniscienceV3.Knowledge.Deduction;
using Omnipotent.Services.OmniscienceV3.Temporal;
using Xunit.Abstractions;

namespace Omnipotent.Tests.OmniscienceV3.Knowledge
{
    /// <summary>
    /// How much of what the extraction pipeline sends a prefix cache can serve. On 20 Nov 2026, two days after v3 began
    /// reading the archive, the fleet's cache-hit rate fell from 80.9% to 48.5% with v3's background lane the largest
    /// sender (7.8M of 13.6M tokens). Invented people and text only.
    /// </summary>
    public class PrefixCacheShapeTests
    {
        private static readonly long Now = Instant.FromUtc(new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc));
        private const long Minute = 60_000L;

        private readonly ITestOutputHelper output;

        public PrefixCacheShapeTests(ITestOutputHelper output) => this.output = output;

        private static bool IsCritic(string question) => question.Contains("sceptical reviewer", StringComparison.Ordinal);

        /// <summary>A model that finds "I have taken up X" in the subject's own messages, and a critic that agrees with every fact.
        /// A third of the subject's messages state something, so an answer is about as long as the evidence it was read from,
        /// as on the server (0.4 to 2.6 output tokens per evidence token).</summary>
        private static void Wire(KnowledgeHarness h)
        {
            h.Llm.On("deduction.extract", call =>
            {
                if (IsCritic(call.Question))
                    return JsonSerializer.Serialize(new { verdicts = Regex.Matches(call.Question, @"^(f\d+):", RegexOptions.Multiline).Select(m => new { id = m.Groups[1].Value, verdict = "supported", reason = "stated" }) });
                var roster = FakeLlm.Roster(call.Prompt);
                string subject = roster["Dee Marsh"];
                var claims = new List<object>();
                foreach (var (reference, (handle, text)) in FakeLlm.EvidenceLines(call.Prompt))
                {
                    var m = Regex.Match(text, @"I have taken up (Pastime\d+)");
                    if (handle != subject || !m.Success) continue;
                    claims.Add(new
                    {
                        id = "c" + (claims.Count + 1).ToString(CultureInfo.InvariantCulture), subject, attribute = "hobby", value = m.Groups[1].Value, polarity = "affirmed",
                        modality = "literal", source_kind = "self_disclosure", speech_act = "statement", sincerity = "sincere",
                        evidence = new[] { new { @ref = reference, quote = m.Value } }, probability = 0.9,
                    });
                }
                return JsonSerializer.Serialize(new { claims });
            });
            h.Llm.On("deduction.values", call => JsonSerializer.Serialize(new
            {
                groups = Regex.Matches(call.Prompt, @"^- (.+)$", RegexOptions.Multiline).Select(m => m.Groups[1].Value.Trim()).Select(v => new { canonical = v, members = new[] { v } }),
            }));
            h.Llm.On("deduction.detective", _ => """{"inferences":[],"hypotheses":[]}""");
            h.Llm.On("deduction.hypothesis", _ => """{"outcome":"no_change","cites":[]}""");
        }

        private static async Task SeedAsync(KnowledgeHarness h, int messages)
        {
            var corpus = new CorpusBuilder(h.Stores);
            await corpus.PersonAsync("me", "Klives", self: true);
            await corpus.PersonAsync("dee", "Dee Marsh", tier: "tracked");
            await corpus.ConversationAsync("discord:c-dee", "dm", "me", "dee");
            const string filler = "the weather has been all over the place again this week and nobody on the street can agree what to wear in the morning";
            for (int i = 0; i < messages; i++)
            {
                long at = Now - 400L * 86_400_000 + i * 20 * Minute;
                string text = i % 3 == 1 ? $"by the way I have taken up Pastime{i} now, started last month" : $"{filler} ({i})";
                await corpus.MessageAsync(i % 3 == 0 ? "me" : "dee", "discord:c-dee", at, i % 3 == 0 ? $"right, {filler}" : text);
            }
        }

        private static string Kind(PrefixCacheReplay.Sent call) => call.Purpose != "deduction.extract" ? call.Purpose
            : IsCritic(call.Question) ? "deduction.extract (critic)"
            : call.Question.Contains("could not be used", StringComparison.Ordinal) ? "deduction.extract (asked again)"
            : "deduction.extract (reading)";

        /// <summary>How long the opening all of a session's questions share is: everything up to where they begin to differ.</summary>
        private static int SharedOpening(IReadOnlyList<PrefixCacheReplay.Sent> session)
        {
            int n = session[0].Question.Length;
            foreach (var call in session.Skip(1))
            {
                int i = 0, max = Math.Min(n, call.Question.Length);
                while (i < max && session[0].Question[i] == call.Question[i]) i++;
                n = i;
            }
            return n;
        }

        [Fact]
        public async Task WhatAnExtractionRunSends_AndHowMuchOfItACacheHolds()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            Wire(h);
            await SeedAsync(h, 900);

            // Job after job until everything is read (900 messages fit one context: one job reads them all).
            for (int round = 0; round < 12; round++)
            {
                int before = h.Llm.Requests.Count(r => r.Purpose == "deduction.extract");
                while (await h.Runtime.Host.PumpChangesOnceAsync() > 0) { }
                await h.Runtime.Host.PlanOnceAsync();
                var failures = await InquiryTests.DriveAsync(h);
                Assert.True(failures.Count == 0, string.Join("\n", failures));
                if (h.Llm.Requests.Count(r => r.Purpose == "deduction.extract") == before) break;
                h.Clock.Advance(TimeSpan.FromMinutes(20));
            }

            var replay = PrefixCacheReplay.Of(h.Llm.Journal);
            output.WriteLine(replay.Table(Kind));

            // Before 20 Nov 2026 this run read: critic calls 33.8% cached, 37.9% of what was sent a second time served from
            // cache, and 20 of 20 later questions counted by the scheduler as a warm prefix lost (45.4% over all calls).
            var later = replay.Calls.Where(c => c.Continuation).ToList();
            Assert.NotEmpty(later);
            // Nothing the provider had already been sent is prefilled again: every later question begins with the bytes of
            // the one before it, tool definitions included, and none of them is scored as a lost prefix (which is what
            // shortens the cache lifetime AIRouter's scheduler plans every service around).
            Assert.DoesNotContain(later, c => c.CountsAsLostPrefix);
            long resent = later.Sum(c => (long)c.ReusableTokens), served = later.Sum(c => (long)Math.Min(c.CachedTokens, c.ReusableTokens));
            Assert.True(served >= 0.99 * resent, $"{served:N0} of {resent:N0} re-sent tokens were served from cache");

            // One context per job, and every question of the job is asked over it: the readings of every slice, the critics,
            // and consolidation's value groupings. Until 29 Nov 2026 each slice was a prefix of its own and each reading
            // prefilled its slice: readings ran at about a tenth cached, the value groupings were calls of their own.
            var deduction = replay.Calls.Where(c => c.Purpose.StartsWith("deduction.", StringComparison.Ordinal) && c.Purpose is not ("deduction.detective" or "deduction.hypothesis")).ToList();
            var sessions = deduction.GroupBy(c => c.SessionKey).Select(g => g.ToList()).ToList();
            Assert.All(deduction.Where(c => c.Purpose == "deduction.values"), v => Assert.Contains(sessions, s => s.Count > 1 && s.Contains(v) && s.Any(c => Kind(c) == "deduction.extract (reading)")));
            var readings = deduction.Where(c => Kind(c) == "deduction.extract (reading)").ToList();
            var critics = deduction.Where(c => Kind(c) == "deduction.extract (critic)").ToList();
            Assert.Equal(readings.Count, critics.Count);
            Assert.True(readings.Count >= 4, $"{readings.Count} readings");
            foreach (var session in sessions)
            {
                // The first question of a context prefills it. Every question after it prefills its own question and nothing
                // else: the rules, the tool, the subject and all of the evidence come out of the cache.
                int opening = SharedOpening(session);
                foreach (var call in session.Skip(1))
                {
                    int own = (call.Question.Length - opening) / 4;
                    Assert.True(call.PromptTokens - call.CachedTokens <= own + 60,
                        $"{Kind(call)} prefilled {call.PromptTokens - call.CachedTokens:N0} tokens for a question of {own:N0}");
                }
            }
            // Per call, then: every question after a context's first is served at least 95% from cache, the readings and value
            // groupings (a line each) 99% and more. What no cache can serve is the first sight of the evidence, once per job.
            Assert.All(sessions.SelectMany(s => s.Skip(1)), c => Assert.True(c.CachedTokens >= 0.95 * c.PromptTokens, $"{Kind(c)}: {c.CachedTokens:N0} of {c.PromptTokens:N0} cached"));
            Assert.All(sessions.SelectMany(s => s.Skip(1)).Where(c => Kind(c) is "deduction.extract (reading)" or "deduction.values"),
                c => Assert.True(c.CachedTokens >= 0.99 * c.PromptTokens, $"{Kind(c)}: {c.CachedTokens:N0} of {c.PromptTokens:N0} cached"));
            Assert.True(PrefixCacheReplay.Share(deduction) >= 0.9, $"deduction calls were {PrefixCacheReplay.Share(deduction):P1} cached");

            // The same run with the tools as they went out from 20 to 22 Nov 2026: each schema a tool of its own, all of them
            // sent with every question, the question's own one forced. A provider that shows a forced call its one tool
            // (AIRouter does) reads a different tool block for a critic than for the reading before it, and the evidence
            // behind it is prefilled again (live, with a prefix per slice, 18% of re-sent tokens were served). Over one context
            // per job a critic still finds the critic before it, but the first critic and the first value grouping of a
            // context each prefill it again, and the scheduler counts them as lost: one tool for the whole family is still
            // what makes every question after the first begin with the same bytes.
            var separate = PrefixCacheReplay.Of(h.Llm.Journal, PrefixCacheReplay.SeparateTools);
            output.WriteLine("with the tools as sent from 20 to 22 Nov 2026 (a tool per schema, the call's own one forced):");
            output.WriteLine(separate.Table(Kind));
            var separateLater = separate.Calls.Where(c => c.Continuation).ToList();
            long separateResent = separateLater.Sum(c => (long)c.ReusableTokens), separateServed = separateLater.Sum(c => (long)Math.Min(c.CachedTokens, c.ReusableTokens));
            Assert.True(separateServed < served, $"the old tool layout served {separateServed:N0} of {separateResent:N0} re-sent tokens, the current one {served:N0} of {resent:N0}");
            Assert.Contains(separateLater, c => c.CountsAsLostPrefix);
        }
    }
}
