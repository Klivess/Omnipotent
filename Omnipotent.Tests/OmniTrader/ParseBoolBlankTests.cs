using Omnipotent.Services.OmniTrader.Api;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// A blank query value is an absent one — the boolean twin of DefaultFallbackTests.
    /// NameValueCollection answers "" for a bare '?starred=' / '?intraday=' / '?archived=' and null
    /// when the parameter is absent. The old ParseBool was
    ///     raw == null ? fallback : raw is "1" or "true" or "yes" or "on"
    /// so a BLANK value skipped the fallback and fell through to the (case-sensitive) pattern, which
    /// is false: the route's `true` default was only ever honoured for a missing parameter, and
    /// '?starred=TRUE' was false too. ParseBool now returns the fallback for null/empty/whitespace,
    /// matches the recognised tokens case-insensitively (trimmed), and keeps today's behaviour for a
    /// non-blank token it does not recognise: false, never the fallback.
    /// </summary>
    public sealed class ParseBoolBlankTests
    {
        [Fact]
        public void AbsentOrBlank_TakesTheFallback_ForEitherDefault()
        {
            // default true (the three harm sites)
            Assert.True(TerminalRoutes.ParseBool(null, true));
            Assert.True(TerminalRoutes.ParseBool("", true));
            Assert.True(TerminalRoutes.ParseBool("   ", true));
            Assert.True(TerminalRoutes.ParseBool("\t", true));

            // default false (studio/list, deploy/catalog — unchanged behaviour)
            Assert.False(TerminalRoutes.ParseBool(null, false));
            Assert.False(TerminalRoutes.ParseBool("", false));
            Assert.False(TerminalRoutes.ParseBool("   ", false));

            // the parameter's own default is false
            Assert.False(TerminalRoutes.ParseBool(null));
            Assert.False(TerminalRoutes.ParseBool(""));
        }

        [Fact]
        public void RecognisedTrueTokens_AreCaseInsensitive_AndTrimmed()
        {
            Assert.True(TerminalRoutes.ParseBool("1", true));
            Assert.True(TerminalRoutes.ParseBool("true", true));
            Assert.True(TerminalRoutes.ParseBool("TRUE", true));
            Assert.True(TerminalRoutes.ParseBool("True", true));
            Assert.True(TerminalRoutes.ParseBool("yes", true));
            Assert.True(TerminalRoutes.ParseBool("YES", true));
            Assert.True(TerminalRoutes.ParseBool("on", true));
            Assert.True(TerminalRoutes.ParseBool("On", true));
            Assert.True(TerminalRoutes.ParseBool(" true ", true));

            // the same tokens still mean true when the default is false
            Assert.True(TerminalRoutes.ParseBool("TRUE", false));
            Assert.True(TerminalRoutes.ParseBool("yeS", false));
        }

        [Fact]
        public void FalseTokens_StillMeanFalse_EvenWhenTheDefaultIsTrue()
        {
            Assert.False(TerminalRoutes.ParseBool("0", true));
            Assert.False(TerminalRoutes.ParseBool("false", true));
            Assert.False(TerminalRoutes.ParseBool("FALSE", true));
            Assert.False(TerminalRoutes.ParseBool("False", true));
            Assert.False(TerminalRoutes.ParseBool("no", true));
            Assert.False(TerminalRoutes.ParseBool("OFF", true));
        }

        [Fact]
        public void AnUnrecognisedNonBlankToken_IsStillFalse_NotTheFallback()
        {
            // Documented as unchanged: only an absent/blank value takes the default.
            Assert.False(TerminalRoutes.ParseBool("junk", true));
            Assert.False(TerminalRoutes.ParseBool("2", true));
            Assert.False(TerminalRoutes.ParseBool("maybe", true));
            Assert.False(TerminalRoutes.ParseBool("trueish", true));
            Assert.False(TerminalRoutes.ParseBool("junk", false));
        }
    }
}
