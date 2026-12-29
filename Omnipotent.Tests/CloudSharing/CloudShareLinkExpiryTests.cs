using Omnipotent.Services.KliveCloud;

namespace Omnipotent.Tests.CloudSharing
{
    /// <summary>
    /// POST /KliveCloud/CreateShareLink (KliveCloudRoutes.cs:1302-1306, upstream 8135f269) parsed its
    /// query value with
    ///     double.TryParse(expirationHoursStr, NumberStyles.Float, InvariantCulture, out double hours) && hours > 0
    /// then called DateTime.Now.AddHours(hours). NumberStyles.Float accepts exponent forms, so
    /// "1e309" parses to PositiveInfinity, hours > 0 is TRUE, and AddHours(Infinity) throws
    /// ArgumentOutOfRangeException; the route's catch-all (:1348-1351) answered HTTP 500 with
    /// new ErrorInformation(ex).FullFormattedMessage - exception type, source, target site and the
    /// full stack trace reflected to the caller. "1e20", "999999999999" and "Infinity" throw the
    /// same way, and "abc" / "-5" were silently ignored instead of being reported.
    ///
    /// KliveCloudRoutes.TryParseExpirationHours is that parse as a pure, HTTP-free rule, and it is
    /// the rule the sibling POST /KliveCloud/UpdateShareLink (:1530-1544) already applied to the
    /// same parameter: a finite number of hours in [0, 24 * 3650], where 0 means "never" and an
    /// absent or blank value means "no expiry".
    ///
    /// No network, no database, no itemID: the helper is a static decision, so these tests run
    /// everywhere (the route itself needs a real itemID and was not probe-measured - see the PR
    /// body). The file lives in Omnipotent.Tests/CloudSharing/, beside KliveCloudAccessTests.cs;
    /// KliveCloudRoutes is internal-visible through InternalsVisibleTo("Omnipotent.Tests") in
    /// Omnipotent/Properties/AssemblyInfo.cs:3.
    /// </summary>
    public sealed class CloudShareLinkExpiryTests
    {
        [Fact]
        public void AnOrdinaryNumberOfHours_IsAccepted()
        {
            Assert.True(KliveCloudRoutes.TryParseExpirationHours("24", out double hours));
            Assert.Equal(24d, hours);

            Assert.True(KliveCloudRoutes.TryParseExpirationHours("1.5", out double fractional));
            Assert.Equal(1.5d, fractional);

            Assert.True(KliveCloudRoutes.TryParseExpirationHours("1e2", out double exponent));
            Assert.Equal(100d, exponent);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void AnAbsentOrBlankExpirationHours_MeansNoExpiry_NotA400(string? raw)
        {
            // Unchanged behaviour: the old code skipped the whole block, so no expiry was set.
            Assert.True(KliveCloudRoutes.TryParseExpirationHours(raw, out double hours));
            Assert.Equal(0d, hours);
        }

        [Fact]
        public void ZeroHours_IsAccepted_AsTheUpdateShareLinkSiblingTreatsIt()
        {
            // UpdateShareLink: hours == 0 -> clearExpiry ("never"). Accepted here too; the route
            // only calls AddHours when hours > 0, so a zero produces no expiry date.
            Assert.True(KliveCloudRoutes.TryParseExpirationHours("0", out double hours));
            Assert.Equal(0d, hours);
            Assert.True(KliveCloudRoutes.TryParseExpirationHours("0.0", out double decimalZero));
            Assert.Equal(0d, decimalZero);
        }

        [Fact]
        public void TheCeilingIsTheSiblings_24Times3650_AndItIsInclusive()
        {
            Assert.Equal(24d * 3650d, KliveCloudRoutes.MaxShareLinkExpirationHours);

            Assert.True(KliveCloudRoutes.TryParseExpirationHours("87600", out double atCeiling));
            Assert.Equal(24d * 3650d, atCeiling);

            Assert.False(KliveCloudRoutes.TryParseExpirationHours("87601", out double justOver));
            Assert.Equal(0d, justOver);
        }

        [Theory]
        // The exact defect: NumberStyles.Float exponent forms that outrun DateTime's range, plus
        // the non-finite spellings. Every one of these parsed and then threw from AddHours -> 500.
        [InlineData("1e309")]
        [InlineData("1e20")]
        [InlineData("1e308")]
        [InlineData("999999999999")]
        [InlineData("Infinity")]
        [InlineData("infinity")]
        [InlineData("+Infinity")]
        [InlineData("1e4000")]
        // Not a number at all, or outside the accepted range: rejected rather than silently ignored.
        [InlineData("NaN")]
        [InlineData("abc")]
        [InlineData("24hours")]
        [InlineData("1,5")]
        [InlineData("-5")]
        [InlineData("-0.5")]
        [InlineData("-1e309")]
        [InlineData("never")]
        public void AnOutOfRangeNonFiniteOrNonNumericExpirationHours_IsRejected_SoTheRouteAnswers400InvalidExpiry(string raw)
        {
            Assert.False(KliveCloudRoutes.TryParseExpirationHours(raw, out double hours));
            Assert.Equal(0d, hours);
        }

        [Fact]
        public void EveryValueTheOldCodeAcceptedAndDidNotThrowOn_StillProducesTheSameExpiry()
        {
            // Behaviour parity for the values that never threw: a positive finite number of hours
            // within the ceiling resolves to exactly the same DateTime offset as before.
            string[] unchanged = { "24", "1", "0.5", "168", "8760", "1e2", "1E2" };
            foreach (string raw in unchanged)
            {
                Assert.True(double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double oldHours));
                Assert.True(KliveCloudRoutes.TryParseExpirationHours(raw, out double newHours));
                Assert.Equal(oldHours, newHours);
                Assert.True(newHours > 0);
            }
        }
    }
}
