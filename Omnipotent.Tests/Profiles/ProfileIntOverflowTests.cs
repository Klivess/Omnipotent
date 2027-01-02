#nullable enable
using System.Net;
using System.Reflection;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles;

namespace Omnipotent.Tests.Profiles;

/// <summary>
/// KMProfileManager.Int(JObject, string) - the ONE int-field reader behind three POST routes -
/// used to call v.Value&lt;int&gt;() straight on the token, so a numeric JSON value that is not an
/// Int32 reached the route wrapper catch-all (KMProfileManager.Routes.cs:56-60) and answered
/// HTTP 500 with the raw .NET cast message. Measured on the host 2027-01-02 10:28 UTC:
///   {"idleDays":99999999999999999999} -&gt; InvalidCastException: Object must implement IConvertible.
///   {"idleDays":1e309}                -&gt; OverflowException: Value was either too large or too small for an Int32.
///   {"idleDays":2147483648}           -&gt; OverflowException: Value was either too large or too small for an Int32.
/// The fix turns both throws into the same ApiError(BadRequest) the rest of the file throws,
/// naming the field. Everything else about the helper is unchanged: an absent key, a null token
/// and a non-numeric token still read as null (the caller decides), and a number that fits an
/// Int32 still reads as itself.
/// These facts call the private helper by reflection because it is a private static member of an
/// existing partial class; no network, no database, no service start.
/// </summary>
public sealed class ProfileIntOverflowTests
{
    private static MethodInfo IntMethod()
    {
        var method = typeof(KMProfileManager).GetMethod(
            "Int", BindingFlags.NonPublic | BindingFlags.Static, null,
            new[] { typeof(JObject), typeof(string) }, null);
        Assert.NotNull(method);
        return method!;
    }

    private static MethodInfo DayHelper(string name)
    {
        var method = typeof(KMProfileManager).GetMethod(
            name, BindingFlags.NonPublic | BindingFlags.Static, null,
            new[] { typeof(JObject) }, null);
        Assert.NotNull(method);
        return method!;
    }

    /// <summary>The value Int() returned, or the exception it threw (unwrapped from reflection).</summary>
    private static (object? Value, Exception? Refused) Call(MethodInfo method, string json, params object[] extra)
    {
        var args = new object?[extra.Length + 1];
        args[0] = JObject.Parse(json);
        for (int i = 0; i < extra.Length; i++) args[i + 1] = extra[i];
        try { return (method.Invoke(null, args), null); }
        catch (TargetInvocationException tie) when (tie.InnerException != null) { return (null, tie.InnerException); }
    }

    private static (int? Value, Exception? Refused) Int(string json, string name = "idleDays")
    {
        var (value, refused) = Call(IntMethod(), json, name);
        return (value == null ? null : (int?)Convert.ToInt32(value), refused);
    }

    private static HttpStatusCode? CodeOf(Exception exception)
    {
        var property = exception.GetType().GetProperty("Code", BindingFlags.Public | BindingFlags.Instance);
        return property?.GetValue(exception) as HttpStatusCode?;
    }

    /// <summary>The refusals come out of the same ApiError the file's other guards throw, so the
    /// route wrapper answers 400 (not 500) and the body is {"error":"&lt;message&gt;"}.</summary>
    private static void AssertRefused(Exception? refused, string field, string expectedMessage, params string[] leakedFragments)
    {
        Assert.NotNull(refused);
        Assert.Equal("ApiError", refused!.GetType().Name);
        Assert.Equal(HttpStatusCode.BadRequest, CodeOf(refused!));
        Assert.Equal(expectedMessage, refused.Message);
        Assert.Contains(field, refused.Message);
        foreach (string fragment in leakedFragments)
            Assert.DoesNotContain(fragment, refused.Message, StringComparison.OrdinalIgnoreCase);
    }

    // --- the measured 500 shapes, now 400 ---------------------------------------------------------

    [Theory]
    [InlineData("{\"idleDays\":1e309}")]
    [InlineData("{\"idleDays\":2147483648}")]
    [InlineData("{\"idleDays\":-2147483649}")]
    public void ANumberTooLargeForInt32_IsRefusedAsABadRequestNamingTheField(string json)
    {
        var (value, refused) = Int(json);
        Assert.Null(value);
        AssertRefused(refused, "idleDays", "idleDays is out of range.", "too large", "too small", "Int32", "Overflow");
    }

    [Fact]
    public void ANumberTooLargeForInt64Too_IsRefusedAsABadRequestNamingTheField()
    {
        var (value, refused) = Int("{\"idleDays\":99999999999999999999}");
        Assert.Null(value);
        AssertRefused(refused, "idleDays", "idleDays must be a number.", "IConvertible", "InvalidCast");
    }

    [Fact]
    public void TheSameRefusalNamesWhicheverFieldWasRead()
    {
        var (value, refused) = Int("{\"minutes\":2147483648}", "minutes");
        Assert.Null(value);
        AssertRefused(refused, "minutes", "minutes is out of range.");
    }

    [Fact]
    public void TheFieldNameIsEchoedInItsOriginalCasing()
    {
        var (value, refused) = Int("{\"Minutes\":2147483648}", "Minutes");
        Assert.Null(value);
        AssertRefused(refused, "Minutes", "Minutes is out of range.");
    }

    // --- controls: everything that worked before still works the same ----------------------------

    [Theory]
    [InlineData("{\"idleDays\":30}", 30)]
    [InlineData("{\"idleDays\":1}", 1)]
    [InlineData("{\"idleDays\":365}", 365)]
    [InlineData("{\"idleDays\":0}", 0)]
    [InlineData("{\"idleDays\":-5}", -5)]
    [InlineData("{\"idleDays\":2147483647}", 2147483647)]
    [InlineData("{\"idleDays\":-2147483648}", -2147483648)]
    public void AnInRangeNumber_StillReadsAsItself(string json, int expected)
    {
        var (value, refused) = Int(json);
        Assert.Null(refused);
        Assert.Equal(expected, value);
    }

    /// <summary>Newtonsoft's Value&lt;int&gt;() on a float ROUNDS (banker's rounding: 30.5 -&gt; 30,
    /// 30.6 -&gt; 31), it does not truncate. The patch does not change that; these are the measured
    /// pre-patch answers (probe 2027-01-02 11:41 UTC, Newtonsoft 13.0.4, net9.0).</summary>
    [Theory]
    [InlineData("{\"minutes\":30.4}", 30)]
    [InlineData("{\"minutes\":30.5}", 30)]
    [InlineData("{\"minutes\":30.6}", 31)]
    [InlineData("{\"minutes\":30.9}", 31)]
    [InlineData("{\"minutes\":-30.9}", -31)]
    public void AFloatStillRoundsAsItDidBefore(string json, int expected)
    {
        var (value, refused) = Int(json, "minutes");
        Assert.Null(refused);
        Assert.Equal(expected, value);
    }

    /// <summary>A float past the Int32 ceiling also threw, and now answers 400 like the integers.
    /// (probe: 2147483647.4 -&gt; 2147483647 ; 2147483647.6 -&gt; OverflowException)</summary>
    [Fact]
    public void AFloatRoundedPastTheInt32Ceiling_IsRefusedAsABadRequest()
    {
        var (inside, noRefusal) = Int("{\"minutes\":2147483647.4}", "minutes");
        Assert.Null(noRefusal);
        Assert.Equal(2147483647, inside);

        var (value, refused) = Int("{\"minutes\":2147483647.6}", "minutes");
        Assert.Null(value);
        AssertRefused(refused, "minutes", "minutes is out of range.");
    }

    [Theory]
    [InlineData("{}")]                              // absent key
    [InlineData("{\"idleDays\":null}")]             // null token
    [InlineData("{\"idleDays\":\"30\"}")]           // string, never parsed before
    [InlineData("{\"idleDays\":true}")]             // boolean
    [InlineData("{\"idleDays\":[]}")]               // array
    [InlineData("{\"idleDays\":{}}")]               // object
    [InlineData("{\"idleDays\":\"99999999999999999999\"}")] // a huge number AS TEXT is not a number
    public void AnAbsentNullOrNonNumericToken_StillReadsAsNull_WithNoThrow(string json)
    {
        var (value, refused) = Int(json);
        Assert.Null(refused);
        Assert.Null(value);
    }

    [Fact]
    public void TheKeyLookupIsStillCaseInsensitive()
    {
        var (value, refused) = Int("{\"idledays\":30}");
        Assert.Null(refused);
        Assert.Equal(30, value);
    }

    // --- the two call sites keep their own rules; the helper only adds the 400 -------------------

    [Fact]
    public void IdleDays_StillAcceptsOnlyOneTo365_AndStillRefusesHugeNumbersAsABadRequest()
    {
        var idleDays = DayHelper("IdleDays");
        var (ok, okRefused) = Call(idleDays, "{\"idleDays\":30}");
        Assert.Null(okRefused);
        Assert.Equal(30, Convert.ToInt32(ok));

        var (_, tooMany) = Call(idleDays, "{\"idleDays\":366}");
        Assert.NotNull(tooMany);
        Assert.Equal("idleDays must be between 1 and 365.", tooMany!.Message);

        var (_, huge) = Call(idleDays, "{\"idleDays\":2147483648}");
        Assert.NotNull(huge);
        Assert.Equal(HttpStatusCode.BadRequest, CodeOf(huge!));
        Assert.Equal("idleDays is out of range.", huge!.Message);

        var (_, absent) = Call(idleDays, "{}");
        Assert.Null(absent);
    }

    [Fact]
    public void IdleDays_AbsentKeyStillReadsAsNull_NotAsAnError()
    {
        var (value, refused) = Call(DayHelper("IdleDays"), "{\"other\":1}");
        Assert.Null(refused);
        Assert.Null(value);
    }
}
