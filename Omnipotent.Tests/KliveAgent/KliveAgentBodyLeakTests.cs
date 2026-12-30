using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAgent;
using Xunit;

namespace Omnipotent.Tests.KliveAgent;

/// <summary>
/// KliveAgent chat bodies: a wrong-typed JSON field must answer 400 naming the field, not 500
/// from a Newtonsoft dynamic cast. Pins the pure static helpers on KliveAgentRoutes.KliveAgentBody
/// used by /kliveagent/chat/steer, /chat/cancel, /chat/approve and /chat/handoff/resolve.
/// Internal statics are visible here through InternalsVisibleTo("Omnipotent.Tests").
/// </summary>
public sealed class KliveAgentBodyLeakTests
{
    private static JObject Body(string json) => JObject.Parse(json);

    [Fact]
    public void TryReadString_AbsentField_KeepsTheCallerFallback()
    {
        bool ok = KliveAgentRoutes.KliveAgentBody.TryReadString(Body("{\"message\":\"hi\"}"), "requestId", out string? value, out string? error);
        Assert.True(ok);
        Assert.Null(value);
        Assert.Null(error);
    }

    [Fact]
    public void TryReadString_NullField_IsTreatedAsAbsent()
    {
        bool ok = KliveAgentRoutes.KliveAgentBody.TryReadString(Body("{\"requestId\":null}"), "requestId", out string? value, out string? error);
        Assert.True(ok);
        Assert.Null(value);
        Assert.Null(error);
    }

    [Fact]
    public void TryReadString_NumericLookingString_IsKeptVerbatim()
    {
        bool ok = KliveAgentRoutes.KliveAgentBody.TryReadString(Body("{\"requestId\":\"5\"}"), "requestId", out string? value, out string? error);
        Assert.True(ok);
        Assert.Equal("5", value);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("{\"requestId\":5}")]
    [InlineData("{\"requestId\":1e309}")]
    [InlineData("{\"requestId\":true}")]
    [InlineData("{\"requestId\":{\"a\":1}}")]
    [InlineData("{\"requestId\":[]}")]
    public void TryReadString_WrongType_IsRejected_AndMessageNamesTheField(string json)
    {
        bool ok = KliveAgentRoutes.KliveAgentBody.TryReadString(Body(json), "requestId", out string? value, out string? error);
        Assert.False(ok);
        Assert.Null(value);
        Assert.Equal("Field 'requestId' must be a string.", error);
    }

    [Fact]
    public void TryReadString_NullBody_IsNotAnError()
    {
        bool ok = KliveAgentRoutes.KliveAgentBody.TryReadString(null, "message", out string? value, out string? error);
        Assert.True(ok);
        Assert.Null(value);
        Assert.Null(error);
    }

    [Fact]
    public void TryReadBool_AbsentOrNull_KeepsFalse()
    {
        Assert.True(KliveAgentRoutes.KliveAgentBody.TryReadBool(Body("{\"approvalId\":\"a\"}"), "approved", out bool absent, out string? e1));
        Assert.False(absent);
        Assert.Null(e1);
        Assert.True(KliveAgentRoutes.KliveAgentBody.TryReadBool(Body("{\"approved\":null}"), "approved", out bool nul, out string? e2));
        Assert.False(nul);
        Assert.Null(e2);
    }

    [Theory]
    [InlineData("{\"approved\":true}", true)]
    [InlineData("{\"approved\":false}", false)]
    public void TryReadBool_Boolean_IsAccepted(string json, bool expected)
    {
        Assert.True(KliveAgentRoutes.KliveAgentBody.TryReadBool(Body(json), "approved", out bool value, out string? error));
        Assert.Equal(expected, value);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("{\"approved\":\"abc\"}")]
    [InlineData("{\"approved\":\"true\"}")]
    [InlineData("{\"approved\":1}")]
    [InlineData("{\"approved\":{\"a\":1}}")]
    [InlineData("{\"approved\":[]}")]
    public void TryReadBool_WrongType_IsRejected_AndMessageNamesTheField(string json)
    {
        Assert.False(KliveAgentRoutes.KliveAgentBody.TryReadBool(Body(json), "approved", out bool value, out string? error));
        Assert.False(value);
        Assert.Equal("Field 'approved' must be true or false.", error);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("5")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    [InlineData("not json")]
    public void TryParseBody_NonObject_IsRejected(string json)
    {
        Assert.Null(KliveAgentRoutes.KliveAgentBody.TryParseBody(json, out string? error));
        Assert.Equal("The request body must be a JSON object.", error);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void TryParseBody_EmptyBody_IsNotAnError(string json)
    {
        Assert.Null(KliveAgentRoutes.KliveAgentBody.TryParseBody(json, out string? error));
        Assert.Null(error);
    }

    [Fact]
    public void TryParseBody_Object_IsAccepted()
    {
        JObject? body = KliveAgentRoutes.KliveAgentBody.TryParseBody("{\"requestId\":\"r\",\"message\":\"m\"}", out string? error);
        Assert.NotNull(body);
        Assert.Null(error);
        Assert.Equal("r", body!["requestId"]!.Value<string>());
    }
}
