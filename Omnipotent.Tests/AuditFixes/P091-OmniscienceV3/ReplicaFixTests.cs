using System.Text.Json;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3.Replica;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Tests.OmniscienceV3.Replica;

namespace Omnipotent.Tests.AuditFixes.P091_OmniscienceV3
{
    public class ReplicaFixTests
    {
        // ── I0278 ──

        [Fact]
        public async Task WhenOldChatLinesCannotBeSummarised_ThePromptAndTheLogSaySo()
        {
            await using var h = await ReplicaHarness.StartAsync();
            await h.TrainAsync(Personas.Lena);
            string chatId = (await h.R.Chat.CreateAsync(new ReplicaChatCreateRequest(Personas.Lena, Title: "test"), "tester", CancellationToken.None)).ChatId;
            var history = Enumerable.Range(0, 400).Select(i => (i % 2 == 0 ? "user" : "assistant", $"line {i:D3} " + new string('x', 120),
                (object)new { turnId = "old" + i / 2, status = TurnStatuses.Answered, simulated = i % 2 == 1 })).ToList();
            await h.R.Chat.Chats.AppendAsync(chatId, history, h.Clock.NowMs, CancellationToken.None);
            h.Llm.Override = r => r.Purpose != "replica.chat-summary" ? null
                : new LlmResult(false, null, null, LlmErrorKind.Refused, "refused", null, "test", "test", 0, 0, 0, 0, 1);
            int before = h.Llm.Requests.Count;
            var (turnId, _) = await h.R.Chat.SendAsync(chatId, "so what now", "tester", CancellationToken.None);
            await h.DrainAsync();
            string text = ScriptedLlm.FullText(h.Llm.Requests.Skip(before).First(r => r.Purpose == "replica.compose"));
            using var c = h.Runtime.Stores.Intel.OpenRead();
            string coverage = c.Scalar<string>(null, "SELECT coverage_json FROM replica_generations WHERE turn_id=$t", ("$t", turnId))!;
            int uncovered = JsonDocument.Parse(coverage).RootElement.GetProperty("uncoveredHistory").GetInt32();
            Assert.InRange(uncovered, 1, 400);
            Assert.Contains($"({uncovered} earlier messages are not shown here", text);
        }

        [Fact]
        public void AChatMemoryWithoutAGap_IsPassedOnUnchanged()
        {
            var none = Array.Empty<ChatLine>();
            Assert.Null(new ChatMemory.Prepared(null, none, 0).WithGap);
            Assert.Equal("They talked.", new ChatMemory.Prepared("They talked.", none, 0).WithGap);
            Assert.Equal("They talked. (1 earlier message is not shown here and may be missing from this summary.)", new ChatMemory.Prepared("They talked.", none, 1).WithGap);
        }

        // ── I0279 ──

        [Fact]
        public async Task ABlindTest_KeepsEveryAnswerGivenAtOnce_AndOneGoldLabelEach()
        {
            await using var h = await ReplicaHarness.StartAsync();
            await h.TrainAsync(Personas.Lena);
            var session = await h.R.Blind.StartAsync(Personas.Lena, 6, "tester", CancellationToken.None);
            int n = session.Items.Count;
            Assert.True(n > 1);
            // Every item answered twice, differently, all at once.
            var answers = await Task.WhenAll(Enumerable.Range(0, n * 2).Select(i => Task.Run(() => h.R.Blind.AnswerAsync(session.SessionId, i / 2, i % 2 == 0 ? "A" : "B", "tester", CancellationToken.None))));
            var stored = h.R.Blind.Get(session.SessionId)!;
            Assert.Equal(n, stored.Answered);
            // Both callers of an item are told the one answer that was kept.
            for (int i = 0; i < n; i++) Assert.Equal(answers[2 * i].Correct, answers[2 * i + 1].Correct);
            Assert.Equal(stored.Correct, Enumerable.Range(0, n).Count(i => answers[2 * i].Correct));
            using var op = h.Runtime.Stores.Operator.OpenRead();
            Assert.Equal((long)n, op.Scalar<long>(null, "SELECT COUNT(*) FROM gold_labels WHERE kind='replica.blind_test'"));
            Assert.Equal((long)stored.Correct, op.Scalar<long>(null, "SELECT COUNT(*) FROM gold_labels WHERE kind='replica.blind_test' AND verdict='told_apart'"));
        }
    }
}
