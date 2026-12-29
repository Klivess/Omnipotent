using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>
    /// POST /demiurge/create (DemiurgeRoutes.cs:271-321, upstream Klivess/Omnipotent 8135f269) read
    /// its JSON body as <c>dynamic</c> and cast each field:
    ///     string name = (string?)body?.name ?? "";
    ///     double tokenBudget = (double?)body?.tokenBudgetUsd ?? 0;
    ///     int agentCap = (int?)body?.subAgentCap ?? 12;
    /// A wrong-typed field therefore threw FormatException / OverflowException / a Newtonsoft
    /// conversion error straight into the handler's catch-all (Err, :2285-2295), which answered
    /// HTTP 500 echoing the raw .NET message (measured 2026-12-29 11:38 UTC):
    ///   {"name":"","goal":"","subAgentCap":"abc"}   -> 500 {"error":"The input string 'abc' was not in a correct format.","route":"/demiurge/create"}
    ///   {"name":"","goal":"","subAgentCap":1e309}   -> 500 {"error":"Value was either too large or too small for an Int32.","route":"/demiurge/create"}
    ///   {"name":{"a":1},"goal":"x"}                 -> 500 {"error":"Can not convert Object to String.","route":"/demiurge/create"}
    /// The route's own validation (:284-300) never ran.
    ///
    /// DemiurgeRoutes.BodyString / BodyDouble / BodyInt are those reads as pure, HTTP-free rules:
    /// a field of the wrong JSON type is REJECTED (false + a message naming the field) instead of
    /// coerced or thrown on, so the route can answer its existing 400. The valid path is unchanged:
    /// an absent or null field still takes the same default ("" / 0 / 12), and every number that
    /// parsed before still parses to the same value.
    /// </summary>
    public sealed class DemiurgeCreateBodyTests
    {
        private static JObject Body(string json) => JObject.Parse(json);

        // ---- absent / null: the same defaults the (T?)body?.x ?? default casts produced ----------

        [Fact]
        public void AnEmptyBody_TakesTheOldDefaults()
        {
            var body = new JObject();

            Assert.True(DemiurgeRoutes.BodyString(body, "name", false, out string name, out string? err1));
            Assert.Equal("", name);
            Assert.Null(err1);

            Assert.True(DemiurgeRoutes.BodyString(body, "goal", false, out string goal, out string? err2));
            Assert.Equal("", goal);
            Assert.Null(err2);

            Assert.True(DemiurgeRoutes.BodyDouble(body, "tokenBudgetUsd", 0, out double budget, out string? err3));
            Assert.Equal(0d, budget);
            Assert.Null(err3);

            Assert.True(DemiurgeRoutes.BodyInt(body, "subAgentCap", 12, out int cap, out string? err4));
            Assert.Equal(12, cap);
            Assert.Null(err4);
        }

        [Fact]
        public void AJsonNullField_TakesTheOldDefault_NotAnError()
        {
            // (int?)body?.subAgentCap ?? 12 answered 12 for a JSON null before; it still does.
            var body = Body("{\"name\":null,\"goal\":null,\"tokenBudgetUsd\":null,\"subAgentCap\":null}");

            Assert.True(DemiurgeRoutes.BodyString(body, "name", false, out string name, out _));
            Assert.Equal("", name);
            Assert.True(DemiurgeRoutes.BodyDouble(body, "tokenBudgetUsd", 0, out double budget, out _));
            Assert.Equal(0d, budget);
            Assert.True(DemiurgeRoutes.BodyInt(body, "subAgentCap", 12, out int cap, out _));
            Assert.Equal(12, cap);
        }

        [Fact]
        public void ANullBody_IsTreatedAsEmpty()
        {
            Assert.True(DemiurgeRoutes.BodyString(null, "name", false, out string name, out _));
            Assert.Equal("", name);
            Assert.True(DemiurgeRoutes.BodyInt(null, "subAgentCap", 12, out int cap, out _));
            Assert.Equal(12, cap);
        }

        // ---- the valid path: numbers, numeric strings and the booleans a client already sent ------

        [Fact]
        public void AValidCreateBody_ReadsExactlyAsBefore()
        {
            var body = Body("{\"name\":\"Widget cleanup\",\"goal\":\"Tidy work/widgets\",\"tokenBudgetUsd\":25.5," +
                            "\"moneyBudgetUsd\":10,\"moneyAutonomousThresholdUsd\":2.5,\"subAgentCap\":4," +
                            "\"initialUploadSessionID\":\"  up-1  \"}");

            Assert.True(DemiurgeRoutes.BodyString(body, "name", false, out string name, out _));
            Assert.Equal("Widget cleanup", name);
            Assert.True(DemiurgeRoutes.BodyString(body, "goal", false, out string goal, out _));
            Assert.Equal("Tidy work/widgets", goal);
            Assert.True(DemiurgeRoutes.BodyDouble(body, "tokenBudgetUsd", 0, out double tokenBudget, out _));
            Assert.Equal(25.5d, tokenBudget);
            Assert.True(DemiurgeRoutes.BodyDouble(body, "moneyBudgetUsd", 0, out double moneyBudget, out _));
            Assert.Equal(10d, moneyBudget);
            Assert.True(DemiurgeRoutes.BodyDouble(body, "moneyAutonomousThresholdUsd", 0, out double threshold, out _));
            Assert.Equal(2.5d, threshold);
            Assert.True(DemiurgeRoutes.BodyInt(body, "subAgentCap", 12, out int cap, out _));
            Assert.Equal(4, cap);
            Assert.True(DemiurgeRoutes.BodyString(body, "initialUploadSessionID", true, out string upload, out _));
            Assert.Equal("up-1", upload);   // the route's Trim() is the helper's trim:true
        }

        [Fact]
        public void ANumericString_StillReadsAsThatNumber_AsTheDynamicCastDid()
        {
            // (int?)"7" and (double?)"5" both succeeded before; they still do, to the same value.
            var body = Body("{\"tokenBudgetUsd\":\"5\",\"subAgentCap\":\"7\"}");

            Assert.True(DemiurgeRoutes.BodyDouble(body, "tokenBudgetUsd", 0, out double budget, out _));
            Assert.Equal(5d, budget);
            Assert.True(DemiurgeRoutes.BodyInt(body, "subAgentCap", 12, out int cap, out _));
            Assert.Equal(7, cap);
        }

        [Fact]
        public void AFloatingPointCap_TruncatesAsTheDynamicCastDid()
        {
            // (int?)12.0 gave 12; (int?)3.9 truncated to 3. Unchanged by this helper.
            Assert.True(DemiurgeRoutes.BodyInt(Body("{\"subAgentCap\":12.0}"), "subAgentCap", 12, out int whole, out _));
            Assert.Equal(12, whole);
            Assert.True(DemiurgeRoutes.BodyInt(Body("{\"subAgentCap\":3.9}"), "subAgentCap", 12, out int trunc, out _));
            Assert.Equal(3, trunc);
        }

        [Fact]
        public void ANumericFieldStillLetsTheRoutesOwnRangeValidationDecide()
        {
            // 0 and -5 are numbers: the helper hands them through, so :289-300 still answers its own
            // 400 ("tokenBudgetUsd must be > 0" / "budgets must be finite/non-negative ...").
            Assert.True(DemiurgeRoutes.BodyDouble(Body("{\"tokenBudgetUsd\":0}"), "tokenBudgetUsd", 0, out double zero, out _));
            Assert.Equal(0d, zero);
            Assert.True(DemiurgeRoutes.BodyInt(Body("{\"subAgentCap\":0}"), "subAgentCap", 12, out int cap, out _));
            Assert.Equal(0, cap);
        }

        [Fact]
        public void ABooleanInANumericField_NeverFellBackToTheDefault()
        {
            // (int?)body?.subAgentCap ?? 12 threw on true, so it never answered 12. It is now a clean
            // rejection (400), not a silent 12.
            Assert.False(DemiurgeRoutes.BodyInt(Body("{\"subAgentCap\":true}"), "subAgentCap", 12, out int cap, out string? err));
            Assert.Equal(12, cap);
            Assert.NotNull(err);
            Assert.Contains("subAgentCap", err);
        }

        // ---- the measured 500s: wrong JSON type is rejected, and the message names the field ------

        [Theory]
        [InlineData("subAgentCap")]
        [InlineData("tokenBudgetUsd")]
        [InlineData("moneyBudgetUsd")]
        [InlineData("moneyAutonomousThresholdUsd")]
        public void AStringThatIsNotANumber_IsRejected_InsteadOfEchoingFormatException(string field)
        {
            // {"name":"","goal":"","subAgentCap":"abc"} -> 500 "The input string 'abc' was not in a
            // correct format." before. Now: rejection, field named, route answers 400.
            var body = Body("{\"name\":\"\",\"goal\":\"\"," + "\"" + field + "\":\"abc\"}");
            if (field == "subAgentCap")
            {
                Assert.False(DemiurgeRoutes.BodyInt(body, field, 12, out int cap, out string? err));
                Assert.Equal(12, cap);
                Assert.NotNull(err);
                Assert.Contains(field, err);
            }
            else
            {
                Assert.False(DemiurgeRoutes.BodyDouble(body, field, 0, out double v, out string? err));
                Assert.Equal(0d, v);
                Assert.NotNull(err);
                Assert.Contains(field, err);
            }
        }

        [Fact]
        public void AnInt32Overflow_IsRejected_InsteadOfEchoingTheOverflowException()
        {
            // {"name":"","goal":"","subAgentCap":1e309} -> 500 "Value was either too large or too small
            // for an Int32." before. JObject turns 1e309 into Infinity; the helper rejects it.
            Assert.False(DemiurgeRoutes.BodyInt(Body("{\"subAgentCap\":1e309}"), "subAgentCap", 12, out int cap, out string? err));
            Assert.Equal(12, cap);
            Assert.NotNull(err);
            Assert.Contains("subAgentCap", err);

            Assert.False(DemiurgeRoutes.BodyInt(Body("{\"subAgentCap\":9999999999}"), "subAgentCap", 12, out int big, out _));
            Assert.Equal(12, big);
            Assert.False(DemiurgeRoutes.BodyInt(Body("{\"subAgentCap\":\"99999999999999999999\"}"), "subAgentCap", 12, out int bigStr, out _));
            Assert.Equal(12, bigStr);
        }

        [Theory]
        [InlineData("{\"name\":{\"a\":1},\"goal\":\"x\"}", "name")]
        [InlineData("{\"name\":\"x\",\"goal\":[\"a\"]}", "goal")]
        [InlineData("{\"name\":true,\"goal\":\"x\"}", "name")]
        [InlineData("{\"name\":1,\"goal\":\"x\"}", "name")]
        [InlineData("{\"name\":\"x\",\"goal\":\"y\",\"initialUploadSessionID\":{\"a\":1}}", "initialUploadSessionID")]
        public void ANonStringNameOrGoal_IsRejected_InsteadOfEchoingACastError(string json, string field)
        {
            // {"name":{"a":1},"goal":"x"} -> 500 "Can not convert Object to String.";
            // {"name":"x","goal":["a"]}   -> 500 "Can not convert Array to String.";
            var body = Body(json);
            Assert.False(DemiurgeRoutes.BodyString(body, field, false, out string value, out string? err));
            Assert.Equal("", value);
            Assert.NotNull(err);
            Assert.Contains(field, err);
        }

        [Fact]
        public void ARejectedNameOrGoal_LeavesTheRoutesOwnRequiredCheckToAnswer400()
        {
            // The route answers 400 "name and goal required" when name or goal comes back empty and
            // err == null (:284-288). A rejected token returns err != null, and the route answers
            // 400 with err instead - never 500, and never a Steward with a blank name.
            var body = Body("{\"name\":{\"a\":1},\"goal\":\"x\"}");
            Assert.False(DemiurgeRoutes.BodyString(body, "name", false, out string name, out string? err));
            Assert.Equal("", name);
            Assert.True(!string.IsNullOrWhiteSpace(err));
        }

        [Fact]
        public void AWhitespaceOrEmptyStringName_IsNotAnError_AndStillHitsTheRequiredCheck()
        {
            // "" and "   " were fine for (string?) before; they must not become a type error, they
            // must still reach the route's own "name and goal required" 400.
            Assert.True(DemiurgeRoutes.BodyString(Body("{\"name\":\"\",\"goal\":\"\"}"), "name", false, out string empty, out string? err1));
            Assert.Equal("", empty);
            Assert.Null(err1);
            Assert.True(DemiurgeRoutes.BodyString(Body("{\"name\":\"   \",\"goal\":\"x\"}"), "name", false, out string spaces, out string? err2));
            Assert.Equal("   ", spaces);              // no trim for name (trim:false), as before
            Assert.Null(err2);
        }

        [Fact]
        public void AnOversizedOrBlankUploadSessionId_KeepsItsOldMeaning()
        {
            var body = Body("{\"initialUploadSessionID\":\"  up-9 \"}");
            Assert.True(DemiurgeRoutes.BodyString(body, "initialUploadSessionID", true, out string upload, out _));
            Assert.Equal("up-9", upload);

            var absent = new JObject();
            Assert.True(DemiurgeRoutes.BodyString(absent, "initialUploadSessionID", true, out string none, out _));
            Assert.Equal("", none);
        }
    }
}
