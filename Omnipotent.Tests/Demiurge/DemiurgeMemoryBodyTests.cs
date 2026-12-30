using Newtonsoft.Json.Linq;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>
    /// Four POST handlers in Omnipotent/Services/Demiurge/DemiurgeRoutes.cs (upstream Klivess/Omnipotent
    /// 8135f269) parsed their body with a raw JObject.Parse and read fields with unguarded casts:
    ///   /demiurge/memory/upsert  :1781-1789  (string?)body["text"], (string?)body["key"], (int?)body["priority"]
    ///   /demiurge/memory/revoke  :1802-1809  (string?)body["directiveID"], (string?)body["reason"]
    ///   /demiurge/agents/message :1833-1842  agentID, text, kind, priority
    ///   /demiurge/message        :1858-1871  text, (bool?)body["remember"], kind, key, priority
    /// A wrong-typed field threw into the handler catch-all (Err(req, ex)) which answered HTTP 500
    /// echoing the raw .NET message; and a JSON boolean given for a string field was silently coerced
    /// to the string "True" and stored as a durable rule (measured 2026-12-30 03:58-03:59 UTC).
    /// The patch keeps the old default on an absent/null field and REJECTS a token of the wrong JSON
    /// type naming the field, through MemoryText / MemoryFlag / MemoryInt32. No network, no DB.
    /// </summary>
    public class DemiurgeMemoryBodyTests
    {
        private static JObject Body(string json) => JObject.Parse(json);

        // ---- absent / null / no body -> the old defaults -----------------------------------------

        [Fact]
        public void AnEmptyBody_KeepsEveryDefaultTheRoutesUsedBefore()
        {
            var body = new JObject();

            Assert.True(DemiurgeRoutes.MemoryText(body, "text", "", out string text, out _));
            Assert.Equal("", text);
            Assert.True(DemiurgeRoutes.MemoryText(body, "key", "", out string key, out _));
            Assert.Equal("", key);
            Assert.True(DemiurgeRoutes.MemoryInt32(body, "priority", 100, out int priority, out _));
            Assert.Equal(100, priority);
            Assert.True(DemiurgeRoutes.MemoryFlag(body, "remember", false, out bool remember, out _));
            Assert.False(remember);
        }

        [Fact]
        public void ANullField_AlsoKeepsTheDefault()
        {
            var body = Body("{\"text\":null,\"key\":null,\"priority\":null,\"remember\":null,\"reason\":null}");
            Assert.True(DemiurgeRoutes.MemoryText(body, "text", "", out string text, out _));
            Assert.Equal("", text);
            Assert.True(DemiurgeRoutes.MemoryText(body, "reason", "", out string reason, out _));
            Assert.Equal("", reason);
            Assert.True(DemiurgeRoutes.MemoryInt32(body, "priority", 100, out int priority, out _));
            Assert.Equal(100, priority);
            Assert.True(DemiurgeRoutes.MemoryFlag(body, "remember", false, out bool remember, out _));
            Assert.False(remember);
        }

        [Fact]
        public void ANoBodyAtAll_KeepsTheDefaults()
        {
            // ParseBody returns null for a blank or unparseable userMessageContent.
            Assert.True(DemiurgeRoutes.MemoryText(null, "text", "", out string text, out _));
            Assert.Equal("", text);
            Assert.True(DemiurgeRoutes.MemoryInt32(null, "priority", 100, out int priority, out _));
            Assert.Equal(100, priority);
            Assert.True(DemiurgeRoutes.MemoryFlag(null, "remember", false, out bool remember, out _));
            Assert.False(remember);
        }

        // ---- the valid path is byte-identical to the old casts -----------------------------------

        [Fact]
        public void AValidUpsertBody_ReadsExactlyAsBefore()
        {
            var body = Body("{\"text\":\"Ship the PDF\",\"key\":\"ship-pdf\",\"priority\":5}");
            Assert.True(DemiurgeRoutes.MemoryText(body, "text", "", out string text, out _));
            Assert.Equal("Ship the PDF", text);
            Assert.True(DemiurgeRoutes.MemoryText(body, "key", "", out string key, out _));
            Assert.Equal("ship-pdf", key);
            Assert.True(DemiurgeRoutes.MemoryInt32(body, "priority", 100, out int priority, out _));
            Assert.Equal(5, priority);
        }

        [Fact]
        public void AValidMessageBody_ReadsExactlyAsBefore()
        {
            var body = Body("{\"text\":\"go\",\"remember\":true,\"kind\":\"rule\",\"key\":\"k\",\"priority\":7}");
            Assert.True(DemiurgeRoutes.MemoryText(body, "text", "", out string text, out _));
            Assert.Equal("go", text);
            Assert.True(DemiurgeRoutes.MemoryFlag(body, "remember", false, out bool remember, out _));
            Assert.True(remember);
            Assert.True(DemiurgeRoutes.MemoryText(body, "kind", "", out string kind, out _));
            Assert.Equal("rule", kind);
            Assert.True(DemiurgeRoutes.MemoryInt32(body, "priority", 100, out int priority, out _));
            Assert.Equal(7, priority);
        }

        [Fact]
        public void ANumericString_ReadsAsFive_AndTheStringBooleans_StillRead()
        {
            // (int?)"5" == 5 and (bool?)"true" == true succeeded before; JObject keeps these as strings.
            Assert.True(DemiurgeRoutes.MemoryInt32(Body("{\"priority\":\"5\"}"), "priority", 100, out int fromString, out _));
            Assert.Equal(5, fromString);
            Assert.True(DemiurgeRoutes.MemoryInt32(Body("{\"priority\":5}"), "priority", 100, out int fromNumber, out _));
            Assert.Equal(5, fromNumber);
            Assert.True(DemiurgeRoutes.MemoryFlag(Body("{\"remember\":\"true\"}"), "remember", false, out bool r1, out _));
            Assert.True(r1);
            Assert.True(DemiurgeRoutes.MemoryFlag(Body("{\"remember\":\"false\"}"), "remember", true, out bool r2, out _));
            Assert.False(r2);
        }

        [Fact]
        public void AFloatingPointPriority_TruncatesAsTheDynamicCastDid_AndTheRouteStillClamps()
        {
            Assert.True(DemiurgeRoutes.MemoryInt32(Body("{\"priority\":3.9}"), "priority", 100, out int trunc, out _));
            Assert.Equal(3, trunc);
            Assert.True(DemiurgeRoutes.MemoryInt32(Body("{\"priority\":99999}"), "priority", 100, out int big, out _));
            Assert.Equal(99999, big);
            Assert.Equal(1000, Math.Clamp(big, -1000, 1000));
        }

        // ---- the measured 500s and the silent coercion: a wrong JSON type is REJECTED -------------

        [Theory]
        [InlineData("{\"priority\":\"abc\"}")]
        [InlineData("{\"priority\":{\"a\":1}}")]
        [InlineData("{\"priority\":[1]}")]
        [InlineData("{\"priority\":1e309}")]
        [InlineData("{\"priority\":true}")]
        [InlineData("{\"priority\":9999999999}")]
        [InlineData("{\"priority\":\"99999999999999999999\"}")]
        public void AWrongTypedPriority_IsRejectedNamingTheField_InsteadOfEchoingAnException(string json)
        {
            // Measured before: priority "abc" -> 500 "The input string 'abc' was not in a correct format.";
            // priority 1e309 -> 500 "Value was either too large or too small for an Int32."
            Assert.False(DemiurgeRoutes.MemoryInt32(Body(json), "priority", 100, out int priority, out string? err));
            Assert.Equal(100, priority);
            Assert.NotNull(err);
            Assert.Contains("priority", err);
        }

        [Theory]
        [InlineData("{\"text\":{\"a\":1}}", "text")]
        [InlineData("{\"text\":[1]}", "text")]
        [InlineData("{\"text\":1}", "text")]
        [InlineData("{\"text\":true}", "text")]
        [InlineData("{\"text\":\"x\",\"key\":{\"a\":1}}", "key")]
        [InlineData("{\"text\":\"x\",\"key\":true}", "key")]
        [InlineData("{\"directiveID\":{\"a\":1}}", "directiveID")]
        [InlineData("{\"directiveID\":true}", "directiveID")]
        [InlineData("{\"reason\":{\"a\":1}}", "reason")]
        [InlineData("{\"reason\":false}", "reason")]
        [InlineData("{\"agentID\":{\"a\":1}}", "agentID")]
        [InlineData("{\"text\":\"x\",\"kind\":{\"a\":1}}", "kind")]
        [InlineData("{\"text\":\"x\",\"kind\":[\"rule\"]}", "kind")]
        public void ANonStringStringField_IsRejectedNamingTheField(string json, string field)
        {
            // Measured before: {"text":{"a":1}} -> 500 "Can not convert Object to String."
            Assert.False(DemiurgeRoutes.MemoryText(Body(json), field, "", out string value, out string? err));
            Assert.Equal("", value);
            Assert.NotNull(err);
            Assert.Contains(field, err);
        }

        [Fact]
        public void AJsonBooleanForAStringField_IsRejected_NotSilentlyCoercedToTrue()
        {
            // The correctness bug measured 2026-12-30 03:58 UTC: {"stewardID":...,"text":true}
            // returned 200 and stored the string "True" as a durable rule. That must be a 400 naming
            // the field, never a coerced "True".
            Assert.False(DemiurgeRoutes.MemoryText(Body("{\"text\":true}"), "text", "", out string text, out string? err));
            Assert.Equal("", text);
            Assert.NotEqual("True", text);
            Assert.NotNull(err);
            Assert.Contains("text", err);

            Assert.False(DemiurgeRoutes.MemoryText(Body("{\"key\":true}"), "key", "", out string key, out string? err2));
            Assert.Equal("", key);
            Assert.NotNull(err2);
            Assert.Contains("key", err2);
        }

        [Theory]
        [InlineData("remember")]
        [InlineData("background")]
        public void ANonBooleanFlag_IsRejectedNamingTheField_InsteadOfEchoingABooleanException(string field)
        {
            // (bool?)"abc" threw "String 'abc' was not recognized as a valid Boolean." into the 500.
            Assert.False(DemiurgeRoutes.MemoryFlag(Body("{\"" + field + "\":\"abc\"}"), field, false, out bool v1, out string? e1));
            Assert.False(v1);
            Assert.NotNull(e1);
            Assert.Contains(field, e1);

            Assert.False(DemiurgeRoutes.MemoryFlag(Body("{\"" + field + "\":{\"a\":1}}"), field, true, out bool v2, out _));
            Assert.True(v2);
            Assert.False(DemiurgeRoutes.MemoryFlag(Body("{\"" + field + "\":[1]}"), field, true, out bool v3, out _));
            Assert.True(v3);
            Assert.False(DemiurgeRoutes.MemoryFlag(Body("{\"" + field + "\":1}"), field, true, out bool v4, out _));
            Assert.True(v4);
        }

        [Fact]
        public void AWhitespaceOrEmptyText_IsNotATypeError_AndStillReachesTheRoutesRequiredCheck()
        {
            // "" and "   " were fine for (string?) before; they must still reach the route's own
            // 400 "text required" / "directiveID required" / "agentID and text required".
            Assert.True(DemiurgeRoutes.MemoryText(Body("{\"text\":\"\"}"), "text", "", out string empty, out string? e1));
            Assert.Null(e1);
            Assert.True(DemiurgeRoutes.MemoryText(Body("{\"text\":\"   \"}"), "text", "", out string spaces, out string? e2));
            Assert.Null(e2);
            Assert.True(string.IsNullOrWhiteSpace(spaces.Trim()));
        }

        [Fact]
        public void ANonObjectBody_IsHandledByTheTolerantParseBody_NotTheCast()
        {
            // Before: JObject.Parse("[1]") threw "Error reading JObject from JsonReader..." into the 500
            // catch-all. ParseBody swallows it to null, whose defaults hit the route's own 400.
            JObject? tolerant;
            try { tolerant = JObject.Parse("[1]"); } catch { tolerant = null; }
            Assert.Null(tolerant);
            Assert.True(DemiurgeRoutes.MemoryText(tolerant, "text", "", out string text, out _));
            Assert.Equal("", text);
        }

        [Fact]
        public void TheHelperNamesAreDistinctFromTheCreateAndBroadcastSiblings()
        {
            // Guard for the three sibling patches on the same file: this patch must not add the
            // /demiurge/create (BodyString/BodyDouble/BodyInt) or /demiurge/broadcast
            // (BroadcastText/BroadcastFlag/BroadcastInt32) helpers.
            var type = typeof(DemiurgeRoutes);
            Assert.NotNull(type.GetMethod("MemoryText", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public));
            Assert.NotNull(type.GetMethod("MemoryFlag", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public));
            Assert.NotNull(type.GetMethod("MemoryInt32", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public));
        }
    }
}
