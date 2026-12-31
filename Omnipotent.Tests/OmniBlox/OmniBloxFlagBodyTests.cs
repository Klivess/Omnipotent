using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniBlox;

namespace Omnipotent.Tests.OmniBlox
{
    /// <summary>
    /// Three POST handlers in Omnipotent/Services/OmniBlox/OmniBloxRoutes.cs (upstream Klivess/Omnipotent
    /// 8135f269) read a body field with a raw nullable-bool cast:
    ///   POST /omniblox/games/reject   RejectLaunch :498-509  line 506  body["backToBuild"] (fallback false)
    ///   POST /omniblox/games/pause    PauseGame    :523-533  line 527  body["paused"]      (fallback true)
    ///   POST /omniblox/games/playtest PlaytestGame :652-683  line 658  body["fresh"]       (fallback false)
    ///                                                        line 659  body["track"]       (fallback false)
    /// A wrong-typed value threw out of the handler: "abc" a Newtonsoft FormatException ("String 'abc'
    /// was not recognized as a valid Boolean."), {"a":1} / [] / 1 / 1e309 an InvalidCastException. Guard
    /// (OmniBloxRoutes.cs:178-209) has arms for RouteException, SingleFlightBusyException and
    /// RequestBodyTooLargeException only, so both landed in its last catch-all (:204-208) - logged and
    /// answered HttpStatusCode.InternalServerError with ex.Message echoed to the caller.
    /// The patch adds ONE helper, OmniBloxRoutes.Flag(body, field, fallback): an absent or null field
    /// keeps the route's old fallback, a JSON boolean (or the string "true"/"false", which the old cast
    /// also accepted via bool.Parse) is read, and every other token throws Bad(...) - a RouteException
    /// with HttpStatusCode.BadRequest that Guard's FIRST catch arm answers as
    /// HTTP 400 {"error": "'field' must be true or false."}. No network, no DB.
    /// </summary>
    public class OmniBloxFlagBodyTests
    {
        private static JObject Body(string json) => JObject.Parse(json);

        /// <summary>The four call sites' fallbacks, exactly as the 8135f269 routes had them.</summary>
        public static TheoryData<string, bool> Fields => new()
        {
            { "backToBuild", false },   // RejectLaunch :506
            { "paused", true },         // PauseGame    :527
            { "fresh", false },         // PlaytestGame :658
            { "track", false },         // PlaytestGame :659
        };

        private static Exception Rejected(string json, string field, bool fallback)
        {
            var body = Body(json);
            var ex = Record.Exception(() => OmniBloxRoutes.Flag(body, field, fallback));
            Assert.NotNull(ex);
            return ex!;
        }

        /// <summary>A rejection is Guard's 400 arm, not its 500 catch-all: a RouteException carrying
        /// HttpStatusCode.BadRequest and a message that names the field and leaks nothing.</summary>
        private static void AssertBadRequestNamingTheField(Exception ex, string field)
        {
            Assert.Equal("RouteException", ex.GetType().Name);
            var code = ex.GetType().GetProperty("Code")!.GetValue(ex);
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, code);
            Assert.Equal("'" + field + "' must be true or false.", ex.Message);
            Assert.Contains(field, ex.Message);

            // none of the .NET noise that used to be echoed in the 500 body
            Assert.DoesNotContain("InvalidCast", ex.Message);
            Assert.DoesNotContain("FormatException", ex.Message);
            Assert.DoesNotContain("was not recognized as a valid Boolean", ex.Message);
            Assert.DoesNotContain("Cannot cast", ex.Message);
            Assert.DoesNotContain("System.", ex.Message);
        }

        // ---- the valid path reads exactly as the old cast did ------------------------------------

        [Theory]
        [MemberData(nameof(Fields))]
        public void AJsonBoolean_IsReadAsItsValue(string field, bool fallback)
        {
            Assert.True(OmniBloxRoutes.Flag(Body("{\"" + field + "\":true}"), field, fallback));
            Assert.False(OmniBloxRoutes.Flag(Body("{\"" + field + "\":false}"), field, fallback));
        }

        [Theory]
        [MemberData(nameof(Fields))]
        public void AnAbsentField_KeepsTheRoutesOldFallback(string field, bool fallback)
        {
            Assert.Equal(fallback, OmniBloxRoutes.Flag(Body("{\"gameId\":\"g1\"}"), field, fallback));
            Assert.Equal(fallback, OmniBloxRoutes.Flag(new JObject(), field, fallback));
            // RejectLaunch and PlaytestGame require a "note"/"gameId" too, so an empty body never got
            // this far; PauseGame answers pause=true for {"gameId":..} and that must not change.
            Assert.True(OmniBloxRoutes.Flag(Body("{}"), "paused", true));
        }

        [Theory]
        [MemberData(nameof(Fields))]
        public void ANullField_AlsoKeepsTheFallback(string field, bool fallback)
        {
            Assert.Equal(fallback, OmniBloxRoutes.Flag(Body("{\"" + field + "\":null}"), field, fallback));
        }

        [Theory]
        [MemberData(nameof(Fields))]
        public void TheStringTrueOrFalse_IsStillAccepted_BecauseTheOldCastAcceptedIt(string field, bool fallback)
        {
            // (bool?)JToken on the string "true" called bool.Parse and returned true; keep that so a
            // dashboard that sends a string boolean does not start getting 400s.
            Assert.True(OmniBloxRoutes.Flag(Body("{\"" + field + "\":\"true\"}"), field, fallback));
            Assert.False(OmniBloxRoutes.Flag(Body("{\"" + field + "\":\"false\"}"), field, fallback));
            Assert.True(OmniBloxRoutes.Flag(Body("{\"" + field + "\":\"True\"}"), field, fallback));
        }

        // ---- the 500 paths: every wrong type is now a 400 naming the field ----------------------

        [Theory]
        [InlineData("abc")]
        [InlineData("yes")]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("maybe")]
        [InlineData("1")]
        public void ANonBooleanString_IsRejectedNamingTheField_InsteadOfEchoingABooleanFormatException(string value)
        {
            foreach (var (field, fallback) in new[] { ("backToBuild", false), ("paused", true), ("fresh", false), ("track", false) })
            {
                var ex = Rejected("{\"" + field + "\":" + JToken.FromObject(value).ToString(Newtonsoft.Json.Formatting.None) + "}", field, fallback);
                AssertBadRequestNamingTheField(ex, field);
            }
        }

        [Theory]
        [InlineData("1")]
        [InlineData("0")]
        [InlineData("-1")]
        [InlineData("1.5")]
        [InlineData("1e309")]
        public void ANumber_IsRejectedNamingTheField(string number)
        {
            foreach (var (field, fallback) in new[] { ("backToBuild", false), ("paused", true), ("fresh", false), ("track", false) })
            {
                var ex = Rejected("{\"" + field + "\":" + number + "}", field, fallback);
                AssertBadRequestNamingTheField(ex, field);
            }
        }

        [Fact]
        public void ANonFiniteNumber_IsAlsoRejected_NotReadAsTrue()
        {
            // 1e309 overflows double to Infinity; Newtonsoft reads it as a Float token, and the old
            // cast threw InvalidCastException into the 500. It must not become a 400-less truthy flag.
            var body = Body("{\"paused\":1e309}");
            var ex = Record.Exception(() => OmniBloxRoutes.Flag(body, "paused", true));
            Assert.NotNull(ex);
            AssertBadRequestNamingTheField(ex!, "paused");
        }

        [Theory]
        [InlineData("{\"a\":1}")]
        [InlineData("{}")]
        [InlineData("[]")]
        [InlineData("[1]")]
        [InlineData("[\"true\"]")]
        public void AnObjectOrArray_IsRejectedNamingTheField_InsteadOfAnInvalidCastException(string token)
        {
            // (bool?) on a JObject/JArray threw InvalidCastException, which was in no 400 filter.
            foreach (var (field, fallback) in new[] { ("backToBuild", false), ("paused", true), ("fresh", false), ("track", false) })
            {
                var ex = Rejected("{\"" + field + "\":" + token + "}", field, fallback);
                AssertBadRequestNamingTheField(ex, field);
            }
        }

        // ---- the helper's contract -------------------------------------------------------------

        [Fact]
        public void Flag_HasTheSignatureTheCallSitesUse_AnInternalStaticBoolOverJObjectStringBool()
        {
            var method = typeof(OmniBloxRoutes).GetMethod(
                "Flag",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            Assert.NotNull(method);
            Assert.Equal(typeof(bool), method!.ReturnType);
            var ps = method.GetParameters();
            Assert.Equal(3, ps.Length);
            Assert.Equal(typeof(JObject), ps[0].ParameterType);
            Assert.Equal(typeof(string), ps[1].ParameterType);
            Assert.Equal(typeof(bool), ps[2].ParameterType);
        }

        [Fact]
        public void Flag_IsNotShadowedByAnotherOverload()
        {
            int count = 0;
            foreach (var m in typeof(OmniBloxRoutes).GetMethods(
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public))
                if (m.Name == "Flag") count++;
            Assert.Equal(1, count);
        }

        [Fact]
        public void AValidRejectBody_ReadsBackToBuildAndKeepsTheRestUntouched()
        {
            var body = Body("{\"gameId\":\"pirates-7\",\"gate\":\"build\",\"note\":\"Fix the lobby\",\"backToBuild\":true}");
            Assert.True(OmniBloxRoutes.Flag(body, "backToBuild", false));
            // the fields the handler reads with Required(...) are still the same tokens
            Assert.Equal("pirates-7", (string?)body["gameId"]);
            Assert.Equal("Fix the lobby", (string?)body["note"]);
        }

        [Fact]
        public void AValidPauseBody_WithoutPaused_StillMeansPause_NotResume()
        {
            // :527's fallback is TRUE: {"gameId":"g"} meant paused=true, and it still must.
            var body = Body("{\"gameId\":\"pirates-7\"}");
            Assert.True(OmniBloxRoutes.Flag(body, "paused", true));
            Assert.False(OmniBloxRoutes.Flag(Body("{\"gameId\":\"pirates-7\",\"paused\":false}"), "paused", true));
        }

        [Fact]
        public void AValidPlaytestBody_ReadsFreshAndTrackIndependently()
        {
            var body = Body("{\"gameId\":\"pirates-7\",\"build\":\"r12\",\"fresh\":true,\"track\":false}");
            Assert.True(OmniBloxRoutes.Flag(body, "fresh", false));
            Assert.False(OmniBloxRoutes.Flag(body, "track", false));
            var onlyTrack = Body("{\"gameId\":\"pirates-7\",\"track\":true}");
            Assert.False(OmniBloxRoutes.Flag(onlyTrack, "fresh", false));
            Assert.True(OmniBloxRoutes.Flag(onlyTrack, "track", false));
        }
    }
}
