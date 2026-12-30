using Omnipotent.Services.KliveLink;

namespace Omnipotent.Tests.KliveLink
{
    /// <summary>
    /// POST /klivelink/agent/killprocess (KliveLinkRoutes.cs:174-198, upstream 8135f269) parsed its
    /// query value with an unguarded
    ///     int processId = int.Parse(req.userParameters.Get("processId") ?? "0");
    /// so a non-numeric or out-of-range value threw FormatException/OverflowException and the
    /// handler's own catch (:194-197) turned that into HTTP 500 with the exception text echoed
    /// back. The parse also ran BEFORE the agentId check.
    ///
    /// KliveLinkRoutes.ParseProcessId is that parse as a pure, HTTP-free rule:
    ///   - absent (null)     -> pid 0, accepted: exactly what the old `?? "0"` default made it
    ///   - integer           -> accepted with that pid
    ///   - anything else     -> rejected, so the route answers the family's 400. That includes a
    ///     bare '?processId=', which NameValueCollection answers as "" (not null) and which threw.
    /// Every value that parsed before still parses to the same pid.
    /// </summary>
    public sealed class KliveLinkProcessIdTests
    {
        [Fact]
        public void AnOrdinaryProcessId_IsAccepted()
        {
            Assert.True(KliveLinkRoutes.ParseProcessId("1234", out int pid));
            Assert.Equal(1234, pid);

            Assert.True(KliveLinkRoutes.ParseProcessId("0", out int zero));
            Assert.Equal(0, zero);
        }

        [Fact]
        public void SurroundingWhitespace_DoesNotReject_AProcessIdThatParsedBefore()
        {
            // int.Parse(" 42 ") accepted; NumberStyles.Integer still allows the whitespace we trim.
            Assert.True(KliveLinkRoutes.ParseProcessId(" 42 ", out int pid));
            Assert.Equal(42, pid);
        }

        [Fact]
        public void AMissingProcessId_IsZero_AsTheOldDefaultArgumentDid()
        {
            Assert.True(KliveLinkRoutes.ParseProcessId(null, out int pid));
            Assert.Equal(0, pid);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void ABlankProcessId_IsRejected_NotAZeroPidAndNotA500(string raw)
        {
            // '?processId=' -> userParameters returns "" (not null) -> old code read "" then threw.
            // Blank is a SUPPLIED value, so it is a 400; only an absent parameter takes the 0 default.
            Assert.False(KliveLinkRoutes.ParseProcessId(raw, out int pid));
            Assert.Equal(0, pid);
        }

        [Theory]
        [InlineData("abc")]
        [InlineData("12abc")]
        [InlineData("1.5")]
        [InlineData("0x10")]
        [InlineData("1,234")]
        [InlineData("null")]
        [InlineData("NaN")]
        [InlineData("-")]
        [InlineData("+")]
        [InlineData("2147483648")]   // int.MaxValue + 1 -> was OverflowException -> 500
        [InlineData("-2147483649")]  // int.MinValue - 1 -> was OverflowException -> 500
        [InlineData("99999999999999999999")]
        [InlineData("1e3")]
        [InlineData("\uFF11\uFF12\uFF13\uFF14")]  // full-width digits: int.Parse throws FormatException
        public void ANonNumericOrOutOfRangeProcessId_IsRejected_SoTheRouteCanAnswer400(string raw)
        {
            Assert.False(KliveLinkRoutes.ParseProcessId(raw, out int pid));
            Assert.Equal(0, pid);
        }

        [Fact]
        public void NegativeAndBoundaryProcessIds_StillParse_BehaviourUnchanged()
        {
            // The old int.Parse accepted these; the fix is only about not throwing. Whether a
            // negative pid means anything is the agent's decision, not the router's.
            Assert.True(KliveLinkRoutes.ParseProcessId("-1", out int neg));
            Assert.Equal(-1, neg);

            Assert.True(KliveLinkRoutes.ParseProcessId("2147483647", out int max));
            Assert.Equal(int.MaxValue, max);

            Assert.True(KliveLinkRoutes.ParseProcessId("-2147483648", out int min));
            Assert.Equal(int.MinValue, min);
        }
    }
}
