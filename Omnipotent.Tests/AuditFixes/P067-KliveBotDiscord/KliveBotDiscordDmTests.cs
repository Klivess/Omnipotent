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
        public void ACodeBlockThatIsCut_GoesOnAsOne_AndLinesKeepTheirIndentation()
        {
            string code = string.Join("\n", Enumerable.Range(0, 120).Select(i => new string(' ', 4 * (i % 4)) + $"line_{i} = call({i});"));
            var parts = Bot.SplitForDiscord($"Here it is:\n```python\n{code}\n```\nThat is all.");
            Assert.True(parts.Count > 1);
            Assert.All(parts, p =>
            {
                Assert.InRange(p.Length, 1, Bot.DiscordMessageLimit);
                Assert.Equal(0, p.Split("```").Length % 2 - 1); // every block that begins in a message ends in it
            });
            Assert.All(parts.Skip(1), p => Assert.StartsWith("```python\n", p));
            var lines = parts.SelectMany(p => p.Split('\n')).Where(l => l.Contains("line_"));
            Assert.Equal(code, string.Join("\n", lines));
            Assert.EndsWith("That is all.", parts[^1]);

            // A block that ends at the end of a line of code ends there, and what follows is no code.
            string plain = string.Join("\n", Enumerable.Range(0, 120).Select(i => $"Sentence {i} is not code."));
            Assert.All(Bot.SplitForDiscord($"```cs\nif (a) {{ b(); }}```\n{plain}").Skip(1), p => Assert.DoesNotContain("```", p));
        }

        /// <summary>A message made by a builder notifies nobody unless it says so, and Klives missed what mentioned him.</summary>
        [Fact]
        public void WhoeverAMessageMentions_IsNotified()
        {
            string longer = string.Join("\n", Enumerable.Range(0, 200).Select(i => $"line {i} of a long agent report"));
            foreach (string text in new[] { "<@1> look", "<@1> " + longer, "<@1> " + string.Join("\n", Enumerable.Repeat(longer, 10)) })
                Assert.All(Bot.InMessages(text), m => Assert.Equal(DSharpPlus.Entities.Mentions.All, m.Mentions));
        }

        [Fact]
        public void ALongText_BecomesSeveralMessages_AndAVeryLongOneAFile()
        {
            Assert.Equal("  as it is ", Assert.Single(Bot.InMessages("  as it is ")).Content);

            string report = string.Join("\n", Enumerable.Range(0, 200).Select(i => $"line {i} of a long agent report"));
            var parts = Bot.InMessages(report);
            Assert.InRange(parts.Count, 2, Bot.MostParts);
            Assert.All(parts, p => { Assert.InRange(p.Content.Length, 1, Bot.DiscordMessageLimit); Assert.Empty(p.Files); });
            Assert.Equal(report.Replace("\n", ""), string.Concat(parts.Select(p => p.Content)).Replace("\n", ""));

            string book = string.Join("\n", Enumerable.Repeat(report, 10));
            var only = Assert.Single(Bot.InMessages(book));
            Assert.InRange(only.Content.Length, 1000, Bot.DiscordMessageLimit);
            Assert.Equal(book, TextOf(Assert.Single(only.Files)));
        }

        [Fact]
        public void AnEmbedThatIsTooLong_KeepsAllOfItsText()
        {
            string title = "Approval needed: " + new string('t', 400), why = string.Join(" ", Enumerable.Range(0, 1500).Select(i => "reason" + i));
            foreach (var card in new[]
            {
                Bot.MakeSimpleEmbed(title, why, DSharpPlus.Entities.DiscordColor.Orange),
                Bot.MakeSimpleEmbed(title, why, DSharpPlus.Entities.DiscordColor.Orange, new Uri("https://example.com/a.png")),
            })
            {
                var embed = Assert.Single(card.Embeds);
                Assert.InRange(embed.Title.Length, 100, 256);
                Assert.InRange(embed.Description.Length, 3000, 4096);
                string all = TextOf(Assert.Single(card.Files));
                Assert.Contains(title, all);
                Assert.EndsWith(why, all);
            }
            var small = Bot.MakeSimpleEmbed("a", "b", DSharpPlus.Entities.DiscordColor.Orange);
            Assert.Empty(small.Files);
            Assert.Equal("b", Assert.Single(small.Embeds).Description);
        }

        private static string TextOf(DSharpPlus.Entities.DiscordMessageFile file) => new StreamReader(file.Stream).ReadToEnd();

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
