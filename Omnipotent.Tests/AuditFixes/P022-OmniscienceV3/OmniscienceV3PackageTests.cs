using System.Text;
using Omnipotent.Services.OmniscienceV3.Knowledge.Evidence;
using Omnipotent.Services.OmniscienceV3.Knowledge.Plans;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Tests.AuditFixes.P022_OmniscienceV3
{
    public class OmniscienceV3PackageTests
    {
        private static long Utc(int y, int m, int d, int h = 0, int min = 0) => Instant.FromUtc(new DateTime(y, m, d, h, min, 0, DateTimeKind.Utc));

        [Fact]
        public void DiscordTimestamp_OutOfRange_IsLeftAsTyped_AndInRangeIsResolved()
        {
            string far = EvidenceRenderer.Content("see you <t:999999999999> ok", _ => null, 1_000);
            Assert.Contains("<t:999999999999>", far);
            string past = EvidenceRenderer.Content("<t:-999999999999:R>", _ => null, 1_000);
            Assert.Contains("<t:-999999999999:R>", past);
            string ok = EvidenceRenderer.Content("<t:1700000000:F>", _ => null, 1_000);
            Assert.Contains("(time 2023-11-14T22:13:20.000Z)", ok);
        }

        private static string Words(int count, int seed)
        {
            var rng = new Random(seed);
            var sb = new StringBuilder();
            for (int i = 0; i < count; i++)
            {
                int len = rng.Next(3, 11);
                for (int k = 0; k < len; k++) sb.Append((char)('a' + rng.Next(26)));
                sb.Append(' ');
            }
            return sb.ToString().TrimEnd();
        }

        private static string Reword(string s, int every)
        {
            var chars = s.ToCharArray();
            for (int i = 0; i < chars.Length; i += every) if (chars[i] != ' ') chars[i] = chars[i] == 'z' ? 'y' : 'z';
            return new string(chars);
        }

        [Theory]
        [InlineData(2_000, 5_000)]
        [InlineData(1_700, 10_000)]
        [InlineData(6_000, 20_000)]
        public void LongInexactQuote_IsScoredWithoutRecursingForever(int quoteChars, int textChars)
        {
            string text = Words(textChars / 7, 7);
            text = text[..Math.Min(text.Length, textChars)];
            int start = Math.Max(0, (text.Length - quoteChars) / 2);
            string quote = Reword(text.Substring(start, Math.Min(quoteChars, text.Length - start)), 60);
            double sim = TextMatch.BestSubstringSimilarity(quote, text);
            Assert.InRange(sim, 0.92, 1.0);
            Assert.True(TextMatch.BestSubstringSimilarity(Words(quoteChars / 7, 99), text) < 0.92);
        }

        [Fact]
        public void TimeOnlyRange_FallsOnTheMessagesDay_NotTheServersToday()
        {
            long sent = Utc(2024, 5, 3, 12);
            var r = TemporalResolver.Resolve("from 7 to 9pm", sent, TimeZoneInfo.Utc).First(x => x.Interval != null);
            var day = DateOnly.FromDateTime(Instant.ToUtcDateTime(r.Interval!.Value.EarliestMs));
            Assert.Equal(new DateOnly(2024, 5, 3), day);
            Assert.True(r.Interval.Value.LatestMs > r.Interval.Value.EarliestMs);
        }

        [Fact]
        public void ImpossibleBirthdays_AreNotYearlyDates_AndNeverLoop()
        {
            Assert.False(PlansModule.IsYearlyDate(2, 30));
            Assert.False(PlansModule.IsYearlyDate(4, 31));
            Assert.False(PlansModule.IsYearlyDate(13, 1));
            Assert.False(PlansModule.IsYearlyDate(1, 0));
            Assert.True(PlansModule.IsYearlyDate(2, 29));
            Assert.True(PlansModule.IsYearlyDate(12, 31));
            Assert.Throws<ArgumentOutOfRangeException>(() => PlansModule.NextYearly(2, 30, Utc(2026, 1, 1), TimeZoneInfo.Utc, "feb28"));
        }
    }
}
