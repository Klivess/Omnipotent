using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.DataHandling
{
    /// <summary>
    /// Temporal grounding: every message an agent reads and every event/memory/artifact rendering
    /// carries a readable UTC timestamp. These tests pin the shared format and the key surfaces
    /// (LLM transport stamps, wake-seed clock, event lines) so the guarantee can't silently regress.
    /// </summary>
    public class TemporalFormatTests
    {
        private static readonly DateTime KnownUtc = new(2026, 7, 12, 18, 4, 33, DateTimeKind.Utc);

        [Fact]
        public void Stamp_RendersUtcWithExplicitSuffix()
        {
            Assert.Equal("2026-07-12 18:04:33 UTC", TemporalFormat.Stamp(KnownUtc));
            Assert.Equal("2026-07-12 18:04 UTC", TemporalFormat.StampMinute(KnownUtc));
        }

        [Fact]
        public void Stamp_TreatsUnspecifiedKindAsUtc_NotLocal()
        {
            var unspecified = DateTime.SpecifyKind(KnownUtc, DateTimeKind.Unspecified);
            Assert.Equal(TemporalFormat.Stamp(KnownUtc), TemporalFormat.Stamp(unspecified));
        }

        [Theory]
        [InlineData(0, "just now")]
        [InlineData(59, "just now")]
        [InlineData(5 * 60, "5m ago")]
        [InlineData(3 * 3600 + 20 * 60, "3h 20m ago")]
        [InlineData(12 * 86400 + 4 * 3600, "12d 4h ago")]
        public void Age_ScalesHumanReadably(int secondsAgo, string expected)
        {
            var now = KnownUtc;
            Assert.Equal(expected, TemporalFormat.Age(now.AddSeconds(-secondsAgo), now));
        }

        [Fact]
        public void Age_FutureInstants_RenderAsIn()
        {
            var now = KnownUtc;
            Assert.Equal("in 5m", TemporalFormat.Age(now.AddMinutes(5), now));
        }

        [Fact]
        public void ClockLine_CarriesWeekdayAndUtcMarker()
        {
            DateTime before = DateTime.UtcNow;
            var line = TemporalFormat.ClockLine();
            DateTime after = DateTime.UtcNow;

            // ParseExact rejects a weekday that is not the one of the date beside it, so the line is
            // judged on its own and not against a second clock read that may fall on the next day.
            var shown = DateTime.ParseExact(line, "dddd yyyy-MM-dd HH:mm:ss 'UTC'", null);
            Assert.InRange(shown, before.AddSeconds(-1), after);
        }

        [Fact]
        public void LlmTransport_StampsIncomingMessagesWithCurrentUtc()
        {
            string stamped = LlmService.StampIncoming("hello");
            Assert.Matches(@"^\[\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} UTC\] hello$", stamped);
        }

        [Fact]
        public void CommanderEventLines_CarryFullDateStamps()
        {
            var line = StewardCommanderPrompts.DescribeEvent(new StewardEvent
            {
                Sequence = 7,
                Timestamp = KnownUtc,
                Type = StewardEventTypes.Status,
                Author = "commander",
                Text = "checkpoint reached",
            });
            Assert.Contains("2026-07-12 18:04", line);
        }

        [Fact]
        public void CommanderWakeSeed_AnchorsOnCurrentClockAndStewardCreation()
        {
            var steward = new Steward
            {
                StewardID = "p1",
                Name = "Test",
                Goal = "Do the thing",
                CreatedAt = KnownUtc,
            };
            string seed = StewardCommanderPrompts.BuildWakeSeed(
                steward,
                new StewardDigest { StewardID = "p1" },
                new List<StewardEvent>(),
                new List<StewardRetrievalIndex.RetrievalHit>(),
                "keepalive");

            Assert.Contains("Now: ", seed);
            Assert.Contains("UTC", seed);
            // The creation stamp is ABSOLUTE, not "(3d 4h ago)". A recomputed age in the seed header
            // changes bytes on every wake and costs the provider's prefix cache the entire seed behind
            // it — see PromptPrefixStabilityTests. Elapsed time is read off the 'Now:' line instead.
            Assert.Contains("Steward created 2026-07-12 18:04 UTC", seed);
        }
    }
}
