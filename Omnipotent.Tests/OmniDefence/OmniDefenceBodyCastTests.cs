using Xunit;

namespace Omnipotent.Tests.OmniDefence;

/// <summary>
/// OmniDefence /omnidefence/settings/update and /omnidefence/regions/add: a wrong-typed JSON body
/// field used to throw out of Convert.ToInt32 / Convert.ToDouble into the generic 500, and a 1e309
/// literal became Infinity and passed the bounds guard. These pin the two tolerant readers that
/// replace those reads: absent or null keeps the old default, a valid number reads as before, and
/// anything else is reported with a message naming the field.
/// </summary>
public sealed class OmniDefenceBodyCastTests
{
    private static System.Collections.Generic.Dictionary<string, object?> Body(string json)
        => Newtonsoft.Json.JsonConvert.DeserializeObject<System.Collections.Generic.Dictionary<string, object?>>(json)!;

    private static int? Int(Dictionary<string, object?> body, string field, ref string? error)
        => Omnipotent.Services.OmniDefence.OmniDefenceRoutes.TryReadOptionalInt32(body, field, ref error);

    private static double? Dbl(Dictionary<string, object?> body, string field, ref string? error)
        => Omnipotent.Services.OmniDefence.OmniDefenceRoutes.TryReadOptionalDouble(body, field, ref error);

    [Fact]
    public void Int_AbsentField_IsNullAndNoError()
    {
        string? error = null;
        Assert.Null(Int(Body("{}"), "autoWatchScore", ref error));
        Assert.Null(error);
    }

    [Fact]
    public void Int_NullField_IsNullAndNoError()
    {
        string? error = null;
        Assert.Null(Int(Body("{\"autoWatchScore\":null}"), "autoWatchScore", ref error));
        Assert.Null(error);
    }

    [Fact]
    public void Int_Number_IsRead()
    {
        string? error = null;
        Assert.Equal(42, Int(Body("{\"autoWatchScore\":42}"), "autoWatchScore", ref error));
        Assert.Null(error);
    }

    [Fact]
    public void Int_NumericString_IsRead()
    {
        string? error = null;
        Assert.Equal(10, Int(Body("{\"autoWatchScore\":\"10\"}"), "autoWatchScore", ref error));
        Assert.Null(error);
    }

    [Theory]
    [InlineData("{\"autoWatchScore\":\"abc\"}")]
    [InlineData("{\"autoWatchScore\":{\"a\":1}}")]
    [InlineData("{\"autoWatchScore\":[1]}")]
    [InlineData("{\"autoWatchScore\":true}")]
    public void Int_WrongType_IsRejectedNamingTheField(string json)
    {
        string? error = null;
        Assert.Null(Int(Body(json), "autoWatchScore", ref error));
        Assert.Equal("Field 'autoWatchScore' must be a whole number.", error);
    }

    [Theory]
    [InlineData("{\"autoWatchScore\":1e309}")]
    [InlineData("{\"autoWatchScore\":9999999999}")]
    [InlineData("{\"autoWatchScore\":-9999999999}")]
    public void Int_OutOfRangeOrNonFinite_IsRejected(string json)
    {
        string? error = null;
        Assert.Null(Int(Body(json), "autoWatchScore", ref error));
        Assert.Equal("Field 'autoWatchScore' must be a whole number.", error);
    }

    [Fact]
    public void Double_AbsentField_IsNullAndNoError()
    {
        string? error = null;
        Assert.Null(Dbl(Body("{}"), "latMin", ref error));
        Assert.Null(error);
    }

    [Fact]
    public void Double_Number_IsRead()
    {
        string? error = null;
        Assert.Equal(51.5, Dbl(Body("{\"latMin\":51.5}"), "latMin", ref error));
        Assert.Null(error);
    }

    [Fact]
    public void Double_NumericString_IsRead()
    {
        string? error = null;
        Assert.Equal(-0.25, Dbl(Body("{\"lonMin\":\"-0.25\"}"), "lonMin", ref error));
        Assert.Null(error);
    }

    [Theory]
    [InlineData("{\"latMin\":\"abc\"}")]
    [InlineData("{\"latMin\":{\"a\":1}}")]
    [InlineData("{\"latMin\":[1]}")]
    [InlineData("{\"latMin\":true}")]
    public void Double_WrongType_IsRejectedNamingTheField(string json)
    {
        string? error = null;
        Assert.Null(Dbl(Body(json), "latMin", ref error));
        Assert.Equal("Field 'latMin' must be a finite number.", error);
    }

    [Theory]
    [InlineData("{\"latMin\":1e309}")]
    public void Double_InfinityIsRejected_SoItCanNeverPassTheBoundsGuard(string json)
    {
        string? error = null;
        Assert.Null(Dbl(Body(json), "latMin", ref error));
        Assert.Equal("Field 'latMin' must be a finite number.", error);
    }
}
