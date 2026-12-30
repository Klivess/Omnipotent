using Omnipotent.Services.OmniTrader.Api;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// GET /api/omnitrader/deploy/plan?capital=1e309 answered HTTP 500
    /// {"Error":"Value was either too large or too small for a Decimal."} on the deployed host klive.dev
    /// (upstream 8135f269), measured 2026-12-29 00:33-00:44 UTC; also -1e309, 1e400, 1e29 and NaN.
    /// The route read the capital with ParseDouble (double.TryParse, no range check) and cast the result
    /// to decimal without checking: (decimal)double throws OverflowException for anything past decimal's
    /// range, and the route's Guard echoed the message as a 500 before strategy validation ever ran.
    /// The rule pinned here: absent or blank capital is "not given" (null, planner default, as before);
    /// a supplied capital that is not a finite in-range number is an ArgumentException, which Guard
    /// answers as 400 {"Error": ...}.
    /// </summary>
    public class DeployCapitalTests
    {
        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void Absent_or_blank_capital_is_not_given(string? raw)
        {
            Assert.Null(TerminalRoutes.ParseCapital(raw));
        }

        [Theory]
        [InlineData("1000", 1000)]
        [InlineData("0", 0)]
        [InlineData("-5", -5)]
        [InlineData(" 10000 ", 10000)]
        [InlineData("1.5", 1.5)]
        [InlineData("1e12", 1e12)]
        [InlineData("1e13", 1e13)]
        public void A_finite_in_range_capital_keeps_its_value(string raw, double expected)
        {
            decimal? actual = TerminalRoutes.ParseCapital(raw);
            Assert.NotNull(actual);
            Assert.Equal((decimal)expected, actual!.Value);
        }

        [Theory]
        [InlineData("1e309")]  // the measured 500: double.TryParse gives +Infinity
        [InlineData("-1e309")]
        [InlineData("1e400")]
        [InlineData("Infinity")]
        [InlineData("-Infinity")]
        [InlineData("NaN")]    // the measured 500: (decimal)double.NaN throws OverflowException
        [InlineData("1e29")]   // the measured 500: a finite double above decimal.MaxValue (~7.9e28)
        [InlineData("-1e29")]
        public void An_infinite_or_out_of_range_capital_is_rejected_not_500(string raw)
        {
            var ex = Assert.Throws<ArgumentException>(() => TerminalRoutes.ParseCapital(raw));
            Assert.Contains("capital", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData("abc")]
        [InlineData("10,000")] // thousands separators are not accepted (NumberStyles.Float)
        [InlineData("1e")]
        [InlineData("$1000")]
        public void A_non_numeric_capital_is_rejected_not_silently_dropped(string raw)
        {
            var ex = Assert.Throws<ArgumentException>(() => TerminalRoutes.ParseCapital(raw));
            Assert.Contains("capital", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }
}
