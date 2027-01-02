using Newtonsoft.Json.Linq;
using Omnipotent.Services;

namespace Omnipotent.Tests.JsonBodyReader
{
    /// <summary>
    /// The ONE shared JSON body reader (Omnipotent/Services/JsonBody.cs) for the Demiurge and
    /// KliveAgent routes that PRs #51, #52 and #54 used to fix one at a time, plus the #50
    /// /demiurge/create readers moved onto it.
    ///
    /// Klivess closed #51/#52/#54 unmerged (2026-12-30 16:12 UTC):
    ///   "Not merging as three separate PRs: #51, #52 and #54 share one fault and one missing piece.
    ///    Please send them back as a single PR."
    /// The fault: JObject.Parse parses with DateParseHandling.DateTime, so a JSON string that is only a
    /// timestamp ("2026-12-30T10:00:00Z") becomes a Date token; a reader that accepts only String tokens
    /// answered 400 "'text' must be a string." for text that really is a string (and the old pipeline
    /// silently rewrote it to "12/30/2026 10:00:00").
    /// The missing piece: one small reader that parses with DateParseHandling.None, used everywhere.
    /// His acceptance list: wrong types, missing fields, a non-object body, and a timestamp as the text.
    ///
    /// These facts call the reader directly. No HTTP, no DB, no network.
    /// </summary>
    public sealed class UnifiedBodyReaderTests
    {
        private static JObject Body(string json)
        {
            JObject? body = JsonBody.TryParse(json, out string? error);
            Assert.Null(error);
            Assert.NotNull(body);
            return body!;
        }

        // ---- TryParse: the body itself -------------------------------------------------------------

        [Fact]
        public void TryParse_AJsonObject_IsTheBody_WithNoError()
        {
            JObject? body = JsonBody.TryParse("{\"text\":\"hi\"}", out string? error);
            Assert.NotNull(body);
            Assert.Null(error);
            Assert.Equal("hi", (string?)body!["text"]);
        }

        [Fact]
        public void TryParse_EmptyOrWhitespace_IsNoBodyAndNotAnError()
        {
            foreach (string raw in new[] { "", "   ", "\n\t " })
            {
                JObject? body = JsonBody.TryParse(raw, out string? error);
                Assert.Null(body);
                Assert.Null(error);
            }
            Assert.Null(JsonBody.TryParse(null, out string? noError));
            Assert.Null(noError);
        }

        [Fact]
        public void TryParse_ANonObjectBody_IsTheBodyError()
        {
            // An array, a scalar, a JSON null and invalid JSON are all "not a JSON object".
            foreach (string raw in new[] { "[1,2]", "\"hello\"", "null", "12", "true", "{not json", "{\"a\":1,}" })
            {
                if (raw == "{\"a\":1,}")
                {
                    // A trailing comma is accepted by Newtonsoft's reader; it is still an object.
                    Assert.NotNull(JsonBody.TryParse(raw, out string? okErr));
                    Assert.Null(okErr);
                    continue;
                }
                JObject? body = JsonBody.TryParse(raw, out string? error);
                Assert.Null(body);
                Assert.Equal("The request body must be a JSON object.", error);
            }
        }

        [Fact]
        public void TryParse_TrailingJunkAfterTheObject_IsRejectedLikeJObjectParseWas()
        {
            // JObject.Parse threw on "{\"a\":1} x"; the reader keeps that strictness so a body that is
            // not one clean JSON object is still a 400.
            foreach (string raw in new[] { "{\"a\":1} x", "{\"a\":1}{\"b\":2}" })
            {
                JObject? body = JsonBody.TryParse(raw, out string? error);
                Assert.Null(body);
                Assert.Equal("The request body must be a JSON object.", error);
            }
            // ...but trailing whitespace / a newline is still just the object.
            Assert.NotNull(JsonBody.TryParse("{\"a\":1}\n", out string? wsErr));
            Assert.Null(wsErr);
        }

        [Fact]
        public void TryParse_DoesNotReportAMissingBodyAsAnError_SoTheRoutesOwnRequiredCheckAnswers()
        {
            Assert.Null(JsonBody.TryParse(null, out string? e1));
            Assert.Null(e1);
            Assert.Null(JsonBody.TryParse("", out string? e2));
            Assert.Null(e2);
        }

        // ---- the timestamp fault: a string that is only a timestamp is delivered exactly as typed --

        [Fact]
        public void ABareTimestamp_Text_IsDeliveredExactAndNotRefused()
        {
            // This is the exact fault Klivess measured: JObject.Parse -> Date token -> 400.
            foreach (string stamp in new[]
            {
                "2026-12-30T10:00:00Z",
                "2026-12-30T10:00:00+02:00",
                "2026-12-30T10:00:00.1234567Z",
                "2026-12-30 10:00:00",
                "2026-12-30",
            })
            {
                JObject body = Body("{\"text\":\"" + stamp + "\"}");
                Assert.True(JsonBody.Text(body, "text", false, out string text, out string? error));
                Assert.Null(error);
                Assert.Equal(stamp, text);
            }
        }

        [Fact]
        public void ABareTimestamp_TextOrNull_IsDeliveredExactToo()
        {
            JObject body = Body("{\"key\":\"2026-12-30T10:00:00Z\"}");
            Assert.True(JsonBody.TextOrNull(body, "key", true, out string? key, out string? error));
            Assert.Null(error);
            Assert.Equal("2026-12-30T10:00:00Z", key);
        }

        [Fact]
        public void ABareTimestamp_IsNotRewrittenToTheOldUsFormat()
        {
            JObject body = Body("{\"summary\":\"2026-12-30T10:00:00Z\"}");
            Assert.True(JsonBody.Text(body, "summary", "", false, out string summary, out _));
            Assert.Equal("2026-12-30T10:00:00Z", summary);
            Assert.DoesNotContain("12/30/2026", summary);
        }

        [Fact]
        public void ALegacyDateToken_FromAJObjectParsedWithoutTryParse_IsRenderedBackNotRefused()
        {
            // Defence in depth: a caller that still uses JObject.Parse gets a Date token; Text renders
            // the round-trip ISO text instead of answering 400 "'text' must be a string.".
            JObject legacy = JObject.Parse("{\"text\":\"2026-12-30T10:00:00Z\"}");
            Assert.True(JsonBody.Text(legacy, "text", false, out string text, out string? error));
            Assert.Null(error);
            Assert.Equal("2026-12-30T10:00:00Z", text);
        }

        // ---- missing fields: the old default, never an error --------------------------------------

        [Fact]
        public void AMissingField_TakesTheOldDefault_AndIsNotAnError()
        {
            JObject body = Body("{}");

            Assert.True(JsonBody.Text(body, "name", false, out string name, out string? e1));
            Assert.Equal("", name);
            Assert.Null(e1);

            Assert.True(JsonBody.Text(body, "scope", "commander", false, out string scope, out string? e2));
            Assert.Equal("commander", scope);
            Assert.Null(e2);

            Assert.True(JsonBody.TextOrNull(body, "key", true, out string? key, out string? e3));
            Assert.Null(key);
            Assert.Null(e3);

            Assert.True(JsonBody.Flag(body, "remember", false, out bool remember, out string? e4));
            Assert.False(remember);
            Assert.Null(e4);

            Assert.True(JsonBody.Int32(body, "priority", 100, out int priority, out string? e5));
            Assert.Equal(100, priority);
            Assert.Null(e5);

            Assert.True(JsonBody.Number(body, "tokenBudgetUsd", 0, out double budget, out string? e6));
            Assert.Equal(0d, budget);
            Assert.Null(e6);
        }

        [Fact]
        public void AJsonNullField_TakesTheOldDefault_NotAnError()
        {
            JObject body = Body("{\"text\":null,\"key\":null,\"remember\":null,\"priority\":null,\"budget\":null}");

            Assert.True(JsonBody.Text(body, "text", "", false, out string text, out string? e1));
            Assert.Equal("", text);
            Assert.Null(e1);
            Assert.True(JsonBody.TextOrNull(body, "key", true, out string? key, out string? e2));
            Assert.Null(key);
            Assert.Null(e2);
            Assert.True(JsonBody.Flag(body, "remember", true, out bool remember, out string? e3));
            Assert.True(remember);
            Assert.Null(e3);
            Assert.True(JsonBody.Int32(body, "priority", 100, out int priority, out string? e4));
            Assert.Equal(100, priority);
            Assert.Null(e4);
            Assert.True(JsonBody.Number(body, "budget", 0, out double budget, out string? e5));
            Assert.Equal(0d, budget);
            Assert.Null(e5);
        }

        [Fact]
        public void ANullBody_ReadsTheFallbacksWithNoError()
        {
            // TryParse answered "no body" (empty); the route's own "x required" check answers 400.
            Assert.True(JsonBody.Text(null, "text", false, out string text, out string? e1));
            Assert.Equal("", text);
            Assert.Null(e1);
            Assert.True(JsonBody.TextOrNull(null, "key", true, out string? key, out string? e2));
            Assert.Null(key);
            Assert.Null(e2);
            Assert.True(JsonBody.Flag(null, "remember", false, out bool remember, out string? e3));
            Assert.False(remember);
            Assert.Null(e3);
            Assert.True(JsonBody.Int32(null, "priority", 100, out int priority, out string? e4));
            Assert.Equal(100, priority);
            Assert.Null(e4);
            Assert.True(JsonBody.Number(null, "budget", 0, out double budget, out string? e5));
            Assert.Equal(0d, budget);
            Assert.Null(e5);
        }

        // ---- wrong types: rejected naming the field (the route answers its own 400) ---------------

        [Fact]
        public void AStringField_OfTheWrongJsonType_IsRejectedNamingTheField()
        {
            foreach (string raw in new[] { "{\"v\":5}", "{\"v\":true}", "{\"v\":{\"a\":1}}", "{\"v\":[1,2]}" })
            {
                JObject body = Body(raw);
                Assert.False(JsonBody.Text(body, "v", false, out _, out string? error));
                Assert.Equal("'v' must be a string.", error);
                Assert.False(JsonBody.TextOrNull(body, "v", true, out _, out string? error2));
                Assert.Equal("'v' must be a string.", error2);
            }
        }

        [Fact]
        public void AJsonBoolean_HandedToAStringField_IsNeverCoercedToTrue()
        {
            JObject body = Body("{\"text\":true}");
            Assert.False(JsonBody.Text(body, "text", false, out string text, out string? error));
            Assert.Equal("", text);
            Assert.Equal("'text' must be a string.", error);
        }

        [Fact]
        public void AFlagField_OfTheWrongJsonType_IsRejectedNamingTheField()
        {
            // Measured on master: (bool?)"1" threw FormatException, (bool?)"yes" threw, (bool?)(object)
            // threw, and the JSON numbers 1/0 were coerced. All of them are 400 here.
            foreach (string raw in new[]
            {
                "{\"v\":\"1\"}", "{\"v\":\"yes\"}", "{\"v\":\"\"}", "{\"v\":1}", "{\"v\":0}",
                "{\"v\":{\"a\":1}}", "{\"v\":[1]}",
            })
            {
                JObject body = Body(raw);
                Assert.False(JsonBody.Flag(body, "v", false, out bool value, out string? error));
                Assert.False(value);
                Assert.Equal("'v' must be true or false.", error);
            }
        }

        [Fact]
        public void AFlagField_ThatIsARealBoolean_OrTheBooleanStrings_ReadsAsBefore()
        {
            Assert.True(JsonBody.Flag(Body("{\"v\":true}"), "v", false, out bool b1, out _));
            Assert.True(b1);
            Assert.True(JsonBody.Flag(Body("{\"v\":false}"), "v", true, out bool b2, out _));
            Assert.False(b2);
            Assert.True(JsonBody.Flag(Body("{\"v\":\"true\"}"), "v", false, out bool b3, out _));
            Assert.True(b3);
            Assert.True(JsonBody.Flag(Body("{\"v\":\"True\"}"), "v", false, out bool b4, out _));
            Assert.True(b4);
            Assert.True(JsonBody.Flag(Body("{\"v\":\"false\"}"), "v", true, out bool b5, out _));
            Assert.False(b5);
        }

        [Fact]
        public void AnIntField_OfTheWrongJsonType_IsRejectedNamingTheField()
        {
            foreach (string raw in new[]
            {
                "{\"v\":\"abc\"}", "{\"v\":\"\"}", "{\"v\":true}", "{\"v\":{\"a\":1}}", "{\"v\":[1]}",
                "{\"v\":1e309}", "{\"v\":999999999999}", "{\"v\":2147483647.9}",
            })
            {
                JObject body = Body(raw);
                Assert.False(JsonBody.Int32(body, "v", 100, out int value, out string? error));
                Assert.Equal(100, value);
                Assert.Equal("'v' must be a whole number.", error);
            }
        }

        [Fact]
        public void AnIntField_ReadsANumberLikeTheOldCast_AndTruncatesAFloat()
        {
            // The merged #50 BodyInt truncated a float ((int)number): 2.7->2, 3.5->3, -2.7->-2.
            // JsonBody.Int32 keeps that exactly, so /demiurge/create behaves as master does today.
            Assert.True(JsonBody.Int32(Body("{\"v\":5}"), "v", 100, out int whole, out _));
            Assert.Equal(5, whole);
            Assert.True(JsonBody.Int32(Body("{\"v\":\"7\"}"), "v", 100, out int numericString, out _));
            Assert.Equal(7, numericString);
            Assert.True(JsonBody.Int32(Body("{\"v\":2.7}"), "v", 100, out int a, out _));
            Assert.Equal(2, a);
            Assert.True(JsonBody.Int32(Body("{\"v\":3.5}"), "v", 100, out int b, out _));
            Assert.Equal(3, b);
            Assert.True(JsonBody.Int32(Body("{\"v\":2.5}"), "v", 100, out int c, out _));
            Assert.Equal(2, c);
            Assert.True(JsonBody.Int32(Body("{\"v\":-2.7}"), "v", 100, out int d, out _));
            Assert.Equal(-2, d);
            Assert.True(JsonBody.Int32(Body("{\"v\":0}"), "v", 100, out int zero, out _));
            Assert.Equal(0, zero);
        }

        [Fact]
        public void ANumberField_OfTheWrongJsonType_IsRejectedNamingTheField()
        {
            foreach (string raw in new[] { "{\"v\":\"abc\"}", "{\"v\":\"\"}", "{\"v\":true}", "{\"v\":{\"a\":1}}", "{\"v\":[1]}" })
            {
                JObject body = Body(raw);
                Assert.False(JsonBody.Number(body, "v", 0, out double value, out string? error));
                Assert.Equal(0d, value);
                Assert.Equal("'v' must be a number.", error);
            }
        }

        [Fact]
        public void ANumberField_ThatIsNotFinite_IsRejectedNamingTheField()
        {
            foreach (string raw in new[] { "{\"v\":1e309}", "{\"v\":\"1e400\"}" })
            {
                JObject body = Body(raw);
                Assert.False(JsonBody.Number(body, "v", 0, out double value, out string? error));
                Assert.Equal(0d, value);
                Assert.Equal("'v' must be a finite number.", error);
            }
        }

        [Fact]
        public void ANumberField_ReadsANumberOrANumericString()
        {
            Assert.True(JsonBody.Number(Body("{\"v\":5}"), "v", 0, out double i, out _));
            Assert.Equal(5d, i);
            Assert.True(JsonBody.Number(Body("{\"v\":2.5}"), "v", 0, out double f, out _));
            Assert.Equal(2.5d, f);
            Assert.True(JsonBody.Number(Body("{\"v\":\"2.5\"}"), "v", 0, out double s, out _));
            Assert.Equal(2.5d, s);
        }

        [Fact]
        public void ATextField_TrimsOnlyWhenAsked()
        {
            JObject body = Body("{\"text\":\"  hi  \"}");

            Assert.True(JsonBody.Text(body, "text", false, out string untrimmed, out _));
            Assert.Equal("  hi  ", untrimmed);
            Assert.True(JsonBody.Text(body, "text", true, out string trimmed, out _));
            Assert.Equal("hi", trimmed);
            Assert.True(JsonBody.TextOrNull(body, "text", true, out string? nullTrimmed, out _));
            Assert.Equal("hi", nullTrimmed);
        }

        // ---- Klivess' acceptance list, in one fact -----------------------------------------------

        [Fact]
        public void OneRequest_CoversWrongTypes_MissingFields_ANonObjectBody_AndATimestampAsTheText()
        {
            // (1) wrong type -> false + a message naming the field (the route answers 400, not a 500
            //     echoing a .NET cast error)
            JObject wrong = Body("{\"text\":{\"a\":1},\"remember\":\"yes\",\"priority\":\"abc\"}");
            Assert.False(JsonBody.Text(wrong, "text", false, out _, out string? textError));
            Assert.Equal("'text' must be a string.", textError);
            Assert.False(JsonBody.Flag(wrong, "remember", false, out _, out string? flagError));
            Assert.Equal("'remember' must be true or false.", flagError);
            Assert.False(JsonBody.Int32(wrong, "priority", 100, out _, out string? intError));
            Assert.Equal("'priority' must be a whole number.", intError);

            // (2) missing fields -> the old defaults, no error
            JObject missing = Body("{}");
            Assert.True(JsonBody.Text(missing, "text", false, out string emptyText, out string? e1));
            Assert.Equal("", emptyText);
            Assert.Null(e1);
            Assert.True(JsonBody.Flag(missing, "remember", false, out bool noRemember, out string? e2));
            Assert.False(noRemember);
            Assert.Null(e2);

            // (3) a non-object body -> one body error, no body
            Assert.Null(JsonBody.TryParse("[1,2]", out string? bodyError));
            Assert.Equal("The request body must be a JSON object.", bodyError);
            Assert.Null(JsonBody.TryParse("\"just a string\"", out string? bodyError2));
            Assert.Equal("The request body must be a JSON object.", bodyError2);

            // (4) a timestamp as the text -> delivered byte-identical, NOT "'text' must be a string."
            JObject stamped = Body("{\"text\":\"2026-12-30T10:00:00Z\"}");
            Assert.True(JsonBody.Text(stamped, "text", false, out string stampText, out string? stampError));
            Assert.Null(stampError);
            Assert.Equal("2026-12-30T10:00:00Z", stampText);
        }
    }
}
