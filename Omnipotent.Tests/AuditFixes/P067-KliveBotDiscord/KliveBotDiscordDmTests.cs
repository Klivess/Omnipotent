using LLama.Common;
using Bot = Omnipotent.Services.KliveBot_Discord.KliveBotDiscord;

namespace Omnipotent.Tests.AuditFixes.P067_KliveBotDiscord
{
    public sealed class KliveBotDiscordDmTests
    {
        [Fact]
        public void SplitForDiscord_KeepsEveryPartWithinTheLimitAndLosesNoText()
        {
            string text = string.Join("\n", Enumerable.Range(0, 400).Select(i => $"line {i} of a long agent report"));
            var parts = Bot.SplitForDiscord(text);

            Assert.True(parts.Count > 1);
            Assert.All(parts, p => Assert.InRange(p.Length, 1, Bot.DiscordMessageLimit));
            Assert.Equal(text.Replace("\n", ""), string.Concat(parts).Replace("\n", ""));
        }

        [Fact]
        public void SplitForDiscord_CutsUnbrokenTextAndNeverReturnsNothing()
        {
            var parts = Bot.SplitForDiscord(new string('x', 4500));
            Assert.Equal(new[] { 2000, 2000, 500 }, parts.Select(p => p.Length));

            Assert.Equal(new[] { "(no reply)" }, Bot.SplitForDiscord(null));
            Assert.Equal(new[] { "short" }, Bot.SplitForDiscord("short"));
        }

        [Fact]
        public void TrimChatHistory_KeepsTheSystemPromptAndStartsOnAUserTurn()
        {
            var history = new ChatHistory();
            history.AddMessage(AuthorRole.System, "system");
            for (int i = 0; i < 30; i++)
            {
                history.AddMessage(AuthorRole.User, $"u{i}");
                history.AddMessage(AuthorRole.Assistant, $"a{i}");
            }

            Bot.TrimChatHistory(history, 5);

            Assert.Equal(AuthorRole.System, history.Messages[0].AuthorRole);
            Assert.Equal(AuthorRole.User, history.Messages[1].AuthorRole);
            Assert.True(history.Messages.Count <= 6);
            Assert.Equal("a29", history.Messages[^1].Content);
        }

        [Fact]
        public void StrangerDmLimiter_CapsEachPersonAndEveryoneForAnHour()
        {
            var limiter = new Bot.StrangerDmLimiter();
            var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

            Assert.True(limiter.TryTake(1, now, 2, 3));
            Assert.True(limiter.TryTake(1, now, 2, 3));
            Assert.False(limiter.TryTake(1, now, 2, 3));
            Assert.True(limiter.TryTake(2, now, 2, 3));
            Assert.False(limiter.TryTake(3, now, 2, 3));

            Assert.True(limiter.TryTake(1, now.AddHours(1), 2, 3));
            Assert.False(limiter.TryTake(4, now.AddHours(2), 0, 3));
        }
    }
}
