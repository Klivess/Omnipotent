using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>
    /// POST /klivellm/* took its JSON body as a JObject but read each field with Newtonsoft
    /// body.Value&lt;T?&gt;("x"). A field that is PRESENT with the wrong JSON type throws
    /// FormatException / InvalidCastException / OverflowException, and the route's generic catch
    /// (KliveLLMRoutes.cs:62-66) answered HTTP 500 echoing ex.Message. Measured 2026-12-29
    /// 11:13-11:14 UTC:
    ///   {"scope":"x","minutes":"abc"}    -> 500 The input string 'abc' was not in a correct format.
    ///   {"scope":"x","minutes":{"a":1}}  -> 500 Cannot cast Newtonsoft.Json.Linq.JObject ...
    ///   {"scope":"x","minutes":1e309}    -> 500 Value was either too large or too small for an Int32.
    ///   {"document":{},"baseRevision":"abc"} -> 500 FormatException
    ///   {"callRetentionDays":"abc"}      -> 500 FormatException
    ///   {"service":"x","paused":"abc"}   -> 500 String 'abc' was not recognized as a valid Boolean.
    ///
    /// BodyInt / BodyLong / BodyBool / BodyString are those reads as pure rules: absent or null
    /// keeps the old default (null, so the caller's ?? fallback still applies); a wrong JSON type
    /// throws the route's own 400 RouteError naming the field. No network, no database.
    /// </summary>
    public sealed class KlivellmBodyParseTests
    {
        private static JObject Body(string json) => JObject.Parse(json);

        [Fact]
        public void AnAbsentOrNullField_ReturnsNull_SoTheCallersFallbackStillApplies()
        {
            var body = Body("{\"other\":1}");
            Assert.Null(KliveLLMRoutes.BodyInt(body, "minutes"));
            Assert.Null(KliveLLMRoutes.BodyLong(body, "baseRevision"));
            Assert.Null(KliveLLMRoutes.BodyBool(body, "clear"));
            Assert.Null(KliveLLMRoutes.BodyString(body, "note"));

            var withNull = Body("{\"minutes\":null,\"baseRevision\":null,\"clear\":null,\"note\":null}");
            Assert.Null(KliveLLMRoutes.BodyInt(withNull, "minutes"));
            Assert.Null(KliveLLMRoutes.BodyLong(withNull, "baseRevision"));
            Assert.Null(KliveLLMRoutes.BodyBool(withNull, "clear"));
            Assert.Null(KliveLLMRoutes.BodyString(withNull, "note"));
        }

        [Fact]
        public void ValidValues_ReadExactlyAsTheOldTypedReadsDid()
        {
            var body = Body("{\"minutes\":30,\"baseRevision\":12,\"clear\":true,\"note\":\"hi\"}");
            Assert.Equal(30, KliveLLMRoutes.BodyInt(body, "minutes"));
            Assert.Equal(12L, KliveLLMRoutes.BodyLong(body, "baseRevision"));
            Assert.True(KliveLLMRoutes.BodyBool(body, "clear"));
            Assert.Equal("hi", KliveLLMRoutes.BodyString(body, "note"));
        }

        [Fact]
        public void ANumericString_StillReadsAsThatNumber_AsTheNewtonsoftCastDid()
        {
            var body = Body("{\"minutes\":\"5\",\"baseRevision\":\"9\"}");
            Assert.Equal(5, KliveLLMRoutes.BodyInt(body, "minutes"));
            Assert.Equal(9L, KliveLLMRoutes.BodyLong(body, "baseRevision"));
            Assert.Equal(5, KliveLLMRoutes.BodyInt(Body("{\"minutes\":5}"), "minutes"));
            Assert.Equal(5, KliveLLMRoutes.BodyInt(Body("{\"minutes\":5.0}"), "minutes"));
        }

        [Fact]
        public void AStringThatIsNotANumber_IsARejectedField_NamingIt()
        {
            var body = Body("{\"minutes\":\"abc\"}");
            var ex = Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyInt(body, "minutes"));
            Assert.Contains("minutes", ex.Message);
            Assert.Contains("whole number", ex.Message);

            Assert.Contains("baseRevision", Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyLong(Body("{\"baseRevision\":\"abc\"}"), "baseRevision")).Message);
        }

        [Fact]
        public void AnObjectOrArrayInANumericField_IsARejectedField_NotAJObjectCast()
        {
            Assert.Contains("minutes", Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyInt(Body("{\"minutes\":{\"a\":1}}"), "minutes")).Message);
            Assert.Contains("minutes", Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyInt(Body("{\"minutes\":[1,2]}"), "minutes")).Message);
            Assert.Contains("baseRevision", Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyLong(Body("{\"baseRevision\":{\"a\":1}}"), "baseRevision")).Message);
            Assert.Contains("note", Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyString(Body("{\"note\":{\"a\":1}}"), "note")).Message);
        }

        [Fact]
        public void AnOutOfRangeNumber_IsARejectedField_NotAnInt32OrLongOverflow()
        {
            Assert.Contains("minutes", Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyInt(Body("{\"minutes\":1e309}"), "minutes")).Message);
            Assert.Contains("minutes", Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyInt(Body("{\"minutes\":9999999999}"), "minutes")).Message);
            Assert.Contains("minutes", Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyInt(Body("{\"minutes\":-9999999999}"), "minutes")).Message);
            Assert.Contains("baseRevision", Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyLong(Body("{\"baseRevision\":1e309}"), "baseRevision")).Message);
        }

        [Fact]
        public void ANonBoolean_IsARejectedField_NotABooleanFormatException()
        {
            Assert.Contains("paused", Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyBool(Body("{\"paused\":\"abc\"}"), "paused")).Message);
            Assert.Contains("routerProbes", Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyBool(Body("{\"routerProbes\":\"abc\"}"), "routerProbes")).Message);
            Assert.Contains("clear", Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyBool(Body("{\"clear\":{\"a\":1}}"), "clear")).Message);
            Assert.True(KliveLLMRoutes.BodyBool(Body("{\"paused\":false}"), "paused") == false);
            Assert.True(KliveLLMRoutes.BodyBool(Body("{\"paused\":\"true\"}"), "paused") == true);
        }

        [Fact]
        public void TheErrorIsTheRoutesOwnBadRequest_SoTheGuardAnswers400Not500()
        {
            // RouteError is the private nested type the Guard's first catch (KliveLLMRoutes.cs:58-61)
            // maps to error.Status; the default constructor status is 400 BadRequest. The tests assert
            // it is thrown at all (rather than a FormatException reaching the 500 catch); the type is
            // asserted by name because it is private to the route class.
            var ex = Assert.ThrowsAny<Exception>(() => KliveLLMRoutes.BodyInt(Body("{\"minutes\":\"abc\"}"), "minutes"));
            Assert.Equal("RouteError", ex.GetType().Name);
        }
    }
}
