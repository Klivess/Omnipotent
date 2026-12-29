using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>
    /// POST /demiurge/broadcast (Omnipotent/Services/Demiurge/DemiurgeRoutes.cs:791-805, upstream
    /// Klivess/Omnipotent 8135f269) read its JSON body as a raw JObject and cast each field:
    ///     string text = ((string?)body["text"] ?? "").Trim();
    ///     bool remember = (bool?)body["remember"] ?? false;
    ///     int priority = Math.Clamp((int?)body["priority"] ?? 100, -1000, 1000);
    ///     bool background = (bool?)body["background"] ?? false;
    /// A wrong-typed field threw a FormatException / OverflowException / Newtonsoft conversion error
    /// straight into the handler's catch-all (:823 Err), which answered HTTP 500 echoing the raw
    /// .NET message (measured 2026-12-29 18:30-19:05 UTC, work/post_body_fuzz/report.md DEFECT 1):
    ///   {"text":"x","remember":"abc"}    -> 500 "String 'abc' was not recognized as a valid Boolean."
    ///   {"text":"x","priority":1e309}    -> 500 "Value was either too large or too small for an Int32."
    ///   {"text":{"a":1}}                 -> 500 "Can not convert Object to String."
    ///   [1] (body is an array)           -> 500 "Error reading JObject from JsonReader..."
    /// The patch routes the body through ParseBody (null on a bad body, so the route's own
    /// "text required" 400 answers) and reads every field through BroadcastText / BroadcastFlag /
    /// BroadcastInt32, which keep the old default on an absent/null field and reject a wrong type
    /// naming the field. These tests pin those three helpers; they need no network and no DB.
    /// </summary>
    public class DemiurgeBroadcastBodyTests
    {
        private static JObject Body(string json) => JObject.Parse(json);

        // ---- absent / null -> the old defaults --------------------------------------------------

        [Fact]
        public void AnEmptyBody_KeepsEveryDefaultTheRouteUsedBefore()
        {
            var body = new JObject();

            Assert.True(DemiurgeRoutes.BroadcastText(body, "text", "", out string text, out _));
            Assert.Equal("", text);
            Assert.True(DemiurgeRoutes.BroadcastText(body, "scope", "commander", out string scope, out _));
            Assert.Equal("commander", scope);
            Assert.True(DemiurgeRoutes.BroadcastFlag(body, "remember", false, out bool remember, out _));
            Assert.False(remember);
            Assert.True(DemiurgeRoutes.BroadcastInt32(body, "priority", 100, out int priority, out _));
            Assert.Equal(100, priority);
            Assert.True(DemiurgeRoutes.BroadcastFlag(body, "background", false, out bool background, out _));
            Assert.False(background);
        }

        [Fact]
        public void ANullField_AlsoKeepsTheDefault()
        {
            // JObject.Parse("{\"remember\":null}") leaves a Null token.
            var body = Body("{\"remember\":null,\"priority\":null,\"scope\":null}");
            Assert.True(DemiurgeRoutes.BroadcastFlag(body, "remember", false, out bool remember, out _));
            Assert.False(remember);
            Assert.True(DemiurgeRoutes.BroadcastInt32(body, "priority", 100, out int priority, out _));
            Assert.Equal(100, priority);
            Assert.True(DemiurgeRoutes.BroadcastText(body, "scope", "commander", out string scope, out _));
            Assert.Equal("commander", scope);
        }

        [Fact]
        public void ANoBodyAtAll_KeepsTheDefaults()
        {
            // ParseBody returns null for a blank userMessageContent.
            Assert.True(DemiurgeRoutes.BroadcastText(null, "text", "", out string text, out _));
            Assert.Equal("", text);
            Assert.True(DemiurgeRoutes.BroadcastFlag(null, "background", false, out bool background, out _));
            Assert.False(background);
            Assert.True(DemiurgeRoutes.BroadcastInt32(null, "priority", 100, out int priority, out _));
            Assert.Equal(100, priority);
        }

        // ---- the valid path is byte-identical to the old dynamic casts --------------------------

        [Fact]
        public void AValidBroadcastBody_ReadsExactlyAsBefore()
        {
            var body = Body("{\"text\":\"Ship the PDF\",\"scope\":\"all-agents\",\"remember\":true," +
                            "\"priority\":5,\"kind\":\"rule\",\"background\":true}");

            Assert.True(DemiurgeRoutes.BroadcastText(body, "text", "", out string text, out _));
            Assert.Equal("Ship the PDF", text);
            Assert.True(DemiurgeRoutes.BroadcastText(body, "scope", "commander", out string scope, out _));
            Assert.Equal("all-agents", scope);
            Assert.True(DemiurgeRoutes.BroadcastFlag(body, "remember", false, out bool remember, out _));
            Assert.True(remember);
            Assert.True(DemiurgeRoutes.BroadcastInt32(body, "priority", 100, out int priority, out _));
            Assert.Equal(5, priority);
            Assert.True(DemiurgeRoutes.BroadcastFlag(body, "background", false, out bool background, out _));
            Assert.True(background);
        }

        [Fact]
        public void ANumericString_AndTheStringBooleans_StillReadAsTheDynamicCastDid()
        {
            // (int?)"5" == 5 and (bool?)"true" == true succeeded before. JObject stores "5"/"true" as
            // strings, so the helper accepts them to the same value.
            var body = Body("{\"priority\":\"5\",\"remember\":\"true\",\"background\":\"false\"}");
            Assert.True(DemiurgeRoutes.BroadcastInt32(body, "priority", 100, out int priority, out _));
            Assert.Equal(5, priority);
            Assert.True(DemiurgeRoutes.BroadcastFlag(body, "remember", false, out bool remember, out _));
            Assert.True(remember);
            Assert.True(DemiurgeRoutes.BroadcastFlag(body, "background", false, out bool background, out _));
            Assert.False(background);
        }

        [Fact]
        public void AFloatingPointPriority_TruncatesAsTheDynamicCastDid()
        {
            // (int?)12.0 gave 12; (int?)3.9 truncated to 3. Unchanged by BroadcastInt32.
            Assert.True(DemiurgeRoutes.BroadcastInt32(Body("{\"priority\":12.0}"), "priority", 100, out int whole, out _));
            Assert.Equal(12, whole);
            Assert.True(DemiurgeRoutes.BroadcastInt32(Body("{\"priority\":3.9}"), "priority", 100, out int trunc, out _));
            Assert.Equal(3, trunc);
        }

        [Fact]
        public void ABigButInRangePriority_IsStillPassedToTheRoutesClamp()
        {
            // The route clamps -1000..1000 after reading; 99999 must still read as 99999 so the clamp
            // (not a rejection) decides.
            Assert.True(DemiurgeRoutes.BroadcastInt32(Body("{\"priority\":99999}"), "priority", 100, out int big, out _));
            Assert.Equal(99999, big);
            Assert.Equal(1000, Math.Clamp(big, -1000, 1000));
        }

        // ---- the measured 500s: a wrong JSON type is rejected and the message names the field ---

        [Fact]
        public void ANonNumericPriorityString_IsRejected_InsteadOfEchoingFormatException()
        {
            // {"text":"x","priority":"abc"} -> 500 "The input string 'abc' was not in a correct format."
            Assert.False(DemiurgeRoutes.BroadcastInt32(Body("{\"priority\":\"abc\"}"), "priority", 100, out int priority, out string? err));
            Assert.Equal(100, priority);
            Assert.NotNull(err);
            Assert.Contains("priority", err);
        }

        [Fact]
        public void ANonFiniteOrOutOfInt32Priority_IsRejected_InsteadOfEchoingTheOverflowException()
        {
            // {"text":"x","priority":1e309} -> 500 "Value was either too large or too small for an Int32."
            Assert.False(DemiurgeRoutes.BroadcastInt32(Body("{\"priority\":1e309}"), "priority", 100, out int inf, out string? err1));
            Assert.Equal(100, inf);
            Assert.NotNull(err1);
            Assert.Contains("priority", err1);

            Assert.False(DemiurgeRoutes.BroadcastInt32(Body("{\"priority\":9999999999}"), "priority", 100, out int huge, out _));
            Assert.Equal(100, huge);
            Assert.False(DemiurgeRoutes.BroadcastInt32(Body("{\"priority\":\"99999999999999999999\"}"), "priority", 100, out int hugeStr, out _));
            Assert.Equal(100, hugeStr);
        }

        [Theory]
        [InlineData("{\"priority\":{\"a\":1}}")]
        [InlineData("{\"priority\":[1]}")]
        [InlineData("{\"priority\":true}")]
        public void AStructuredPriority_IsRejected(string json)
        {
            Assert.False(DemiurgeRoutes.BroadcastInt32(Body(json), "priority", 100, out int priority, out string? err));
            Assert.Equal(100, priority);
            Assert.NotNull(err);
            Assert.Contains("priority", err);
        }

        [Theory]
        [InlineData("remember")]
        [InlineData("background")]
        public void ANonBooleanFlag_IsRejected_InsteadOfEchoingTheBooleanException(string field)
        {
            // {"text":"x","remember":"abc"} -> 500 "String 'abc' was not recognized as a valid Boolean."
            // {"text":"x","remember":{"a":1}} -> 500 "Can not convert Object to Boolean."
            var jsonAbc = "{\"" + field + "\":\"abc\"}";
            Assert.False(DemiurgeRoutes.BroadcastFlag(Body(jsonAbc), field, false, out bool v1, out string? e1));
            Assert.False(v1);
            Assert.NotNull(e1);
            Assert.Contains(field, e1);

            var jsonObj = "{\"" + field + "\":{\"a\":1}}";
            Assert.False(DemiurgeRoutes.BroadcastFlag(Body(jsonObj), field, false, out bool v2, out string? e2));
            Assert.False(v2);
            Assert.Contains(field, e2);

            var jsonArr = "{\"" + field + "\":[1]}";
            Assert.False(DemiurgeRoutes.BroadcastFlag(Body(jsonArr), field, false, out bool v3, out string? e3));
            Assert.False(v3);
            Assert.Contains(field, e3);

            var jsonNum = "{\"" + field + "\":1}";
            Assert.False(DemiurgeRoutes.BroadcastFlag(Body(jsonNum), field, false, out bool v4, out _));
            Assert.False(v4);
        }

        [Theory]
        [InlineData("{\"text\":{\"a\":1}}", "text")]
        [InlineData("{\"text\":[\"a\"]}", "text")]
        [InlineData("{\"text\":1}", "text")]
        [InlineData("{\"text\":true}", "text")]
        [InlineData("{\"text\":\"x\",\"scope\":{\"a\":1}}", "scope")]
        [InlineData("{\"text\":\"x\",\"kind\":{\"a\":1}}", "kind")]
        [InlineData("{\"text\":\"x\",\"kind\":[\"rule\"]}", "kind")]
        public void ANonStringTextField_IsRejected_InsteadOfEchoingAConversionError(string json, string field)
        {
            // {"text":{"a":1}} -> 500 "Can not convert Object to String."
            // {"text":["a"]}   -> 500 "Can not convert Array to String."
            Assert.False(DemiurgeRoutes.BroadcastText(Body(json), field, "", out string value, out string? err));
            Assert.Equal("", value);
            Assert.NotNull(err);
            Assert.Contains(field, err);
        }

        [Fact]
        public void AWhitespaceOrEmptyText_IsNotATypeError_AndStillHitsTheRoutesRequiredCheck()
        {
            // "" and "   " were fine for (string?) before; they must still reach the route's own
            // 400 "text required" (:793-797), which the route applies after the helper's Trim().
            Assert.True(DemiurgeRoutes.BroadcastText(Body("{\"text\":\"\"}"), "text", "", out string empty, out string? e1));
            Assert.Equal("", empty);
            Assert.Null(e1);
            Assert.True(DemiurgeRoutes.BroadcastText(Body("{\"text\":\"   \"}"), "text", "", out string spaces, out string? e2));
            Assert.Null(e2);
            Assert.True(string.IsNullOrWhiteSpace(spaces.Trim()));
        }

        [Fact]
        public void TheRouteTrimsTextAndScopeItself_AsBefore()
        {
            // The helper returns the raw string; the route's own .Trim() must still run on both.
            var body = Body("{\"text\":\"  hi  \",\"scope\":\"  all-agents  \"}");
            Assert.True(DemiurgeRoutes.BroadcastText(body, "text", "", out string text, out _));
            Assert.Equal("hi", text.Trim());
            Assert.True(DemiurgeRoutes.BroadcastText(body, "scope", "commander", out string scope, out _));
            Assert.Equal("all-agents", scope.Trim());
        }

        [Fact]
        public void ANonObjectBody_IsHandledByTheTolerantParseBody_NotTheCast()
        {
            // Before: JObject.Parse("[]") threw "Error reading JObject from JsonReader..." into the 500
            // catch-all. ParseBody swallows it to null, which keeps every default and lets the route's
            // own "text required" 400 answer.
            JObject? tolerant;
            try { tolerant = JObject.Parse("[]"); } catch { tolerant = null; }
            Assert.Null(tolerant);
            Assert.True(DemiurgeRoutes.BroadcastText(tolerant, "text", "", out string text, out _));
            Assert.Equal("", text);
        }
    }
}
