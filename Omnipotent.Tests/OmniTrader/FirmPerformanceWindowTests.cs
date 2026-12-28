using Omnipotent.Services.OmniTrader.Performance;

namespace Omnipotent.Tests.OmniTrader
{
    /// <summary>
    /// GET /api/omnitrader/firm/performance?from=&lt;extreme date&gt; answered 500 because BuildAsync did
    ///     var span = to - from;
    ///     var previousFrom = from - span;
    /// with no range check on `from` (ParseUtc is a bare DateTime.TryParse). A `from` of 0001-01-01
    /// (DateTime.MinValue) makes `from - span` underflow DateTime.MinValue; a `from` of 9999-12-31
    /// (DateTime.MaxValue) makes the span negative and `from - span` overflow DateTime.MaxValue.
    /// Both throw ArgumentOutOfRangeException before any repository is read.
    ///
    /// PerformanceService.Window(fromUtc, now) is that arithmetic as a pure, database-free helper:
    /// a `from` later than now collapses the window (from = to, span 0), and previousFrom is clamped
    /// at DateTime.MinValue when the subtraction would underflow. Every value that used to work
    /// (from = now - 30 d, from = 1900-01-01, from = 1753-01-01) produces the SAME predecessor it did:
    /// previousFrom = from - (to - from).
    /// </summary>
    public sealed class FirmPerformanceWindowTests
    {
        private static readonly DateTime Now = new(2026, 12, 27, 12, 43, 0, DateTimeKind.Utc);

        [Fact]
        public void NullFrom_IsTheThirtyDayWindow_WithTheSameWindowBeforeIt()
        {
            var w = PerformanceService.Window(null, Now);
            Assert.Equal(Now.AddDays(-30), w.From);
            Assert.Equal(Now, w.To);
            Assert.Equal(Now.AddDays(-60), w.PreviousFrom);
            Assert.True(w.PreviousFrom <= w.From && w.From <= w.To);
        }

        [Fact]
        public void FromDateTimeMinValue_DoesNotOverflow_PreviousFromIsClampedAtMinValue()
        {
            // '?from=0001-01-01' -> DateTime.MinValue -> used to throw at `from - span`.
            var w = PerformanceService.Window(DateTime.MinValue, Now);
            Assert.Equal(DateTime.MinValue, w.From);
            Assert.Equal(Now, w.To);
            Assert.Equal(DateTime.MinValue, w.PreviousFrom);
            Assert.True(w.PreviousFrom <= w.From);
            Assert.True(w.From <= w.To);
        }

        [Fact]
        public void FromDateTimeMaxValue_IsClampedToNow_SoTheSpanIsZero()
        {
            // '?from=9999-12-31' -> DateTime.MaxValue -> negative span -> overflow at `from - span`.
            var w = PerformanceService.Window(DateTime.MaxValue, Now);
            Assert.Equal(Now, w.From);
            Assert.Equal(Now, w.To);
            Assert.Equal(TimeSpan.Zero, w.To - w.From);
            Assert.Equal(Now, w.PreviousFrom);
            Assert.True(w.PreviousFrom <= w.From && w.From <= w.To);
        }

        [Fact]
        public void FromEqualToNow_GivesAnEmptyWindow()
        {
            var w = PerformanceService.Window(Now, Now);
            Assert.Equal(Now, w.From);
            Assert.Equal(Now, w.To);
            Assert.Equal(Now, w.PreviousFrom);
            Assert.Equal(TimeSpan.Zero, w.To - w.From);
        }

        [Fact]
        public void FromInTheFuture_IsClampedToNow_NotALongerWindow()
        {
            var w = PerformanceService.Window(Now.AddYears(1), Now);
            Assert.Equal(Now, w.From);
            Assert.Equal(Now, w.To);
            Assert.Equal(Now, w.PreviousFrom);
        }

        [Fact]
        public void FromThirtyDaysBack_PreviousFromIsSixtyDaysBack()
        {
            var from = Now.AddDays(-30);
            var w = PerformanceService.Window(from, Now);
            Assert.Equal(from, w.From);
            Assert.Equal(Now, w.To);
            Assert.Equal(Now.AddDays(-60), w.PreviousFrom);
            // The baseline is exactly as long as the window.
            Assert.Equal(w.To - w.From, w.From - w.PreviousFrom);
        }

        [Fact]
        public void AnOldButSafeFrom_KeepsItsPredecessor_UnchangedByTheClamp()
        {
            // from=1753-01-01 and from=1900-01-01 answered 200 (measured), so those must be untouched:
            // previousFrom is still from - (to - from), not clamped.
            var from = new DateTime(1753, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var w = PerformanceService.Window(from, Now);
            Assert.Equal(from, w.From);
            Assert.Equal(Now, w.To);
            Assert.Equal(from - (Now - from), w.PreviousFrom);
            Assert.True(w.PreviousFrom > DateTime.MinValue);
            Assert.True(w.PreviousFrom <= w.From && w.From <= w.To);

            var y1900 = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var w1900 = PerformanceService.Window(y1900, Now);
            Assert.Equal(y1900 - (Now - y1900), w1900.PreviousFrom);
        }

        [Fact]
        public void TheUnderflowBoundary_IsTheMidpoint_AndEitherSideIsSafe()
        {
            // previousFrom = from - (to - from) needs (now - from) <= (from - MinValue), i.e.
            // from >= (MinValue + now) / 2 — for this `now` that is 1013-12-30.
            // from = 1013-01-01 measured 500; from = 1014-01-01 measured 200.
            var bad = new DateTime(1013, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var wb = PerformanceService.Window(bad, Now);
            Assert.Equal(DateTime.MinValue, wb.PreviousFrom);
            Assert.True(Now - bad > bad - DateTime.MinValue);
            Assert.True(wb.PreviousFrom <= wb.From && wb.From <= wb.To);

            var ok = new DateTime(1014, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var wo = PerformanceService.Window(ok, Now);
            Assert.Equal(ok - (Now - ok), wo.PreviousFrom);
            Assert.True(wo.PreviousFrom > DateTime.MinValue);
            Assert.True(wo.PreviousFrom <= wo.From && wo.From <= wo.To);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("0001-01-01")]
        [InlineData("1000-01-01")]
        [InlineData("1012-01-01")]
        [InlineData("1013-01-01")]
        [InlineData("1014-01-01")]
        [InlineData("1753-01-01")]
        [InlineData("1900-01-01")]
        [InlineData("2026-01-01")]
        [InlineData("2026-12-27")]
        [InlineData("9999-12-31")]
        public void EveryProbedDate_GivesAnOrderedWindow_ThatCannotThrow(string? raw)
        {
            DateTime? from = raw == null ? null
                : DateTime.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var dt) ? dt : null;

            // Must not throw ArgumentOutOfRangeException (this is the regression the fix targets).
            var w = PerformanceService.Window(from, Now);
            Assert.True(w.PreviousFrom <= w.From);
            Assert.True(w.From <= w.To);
            Assert.Equal(Now, w.To);
        }
    }
}
