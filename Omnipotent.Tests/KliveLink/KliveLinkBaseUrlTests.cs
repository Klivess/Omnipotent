using Omnipotent.Services.KliveLink;

namespace Omnipotent.Tests.KliveLink;

/// <summary>
/// The /k, /k/linux, /k/macos, /k/windows installer scripts (and /k/select) fill __BASE_URL__ with
/// KliveLinkV2Routes.BaseUrl(req). It used to return the request's Host header
/// (req.req.Url.GetLeftPart(UriPartial.Authority)), so a request carrying Host: evil.example received a script
/// with BASE_URL="https://evil.example". BaseUrl now delegates to the pure ResolveBaseUrl(configured, authority).
/// </summary>
public sealed class KliveLinkBaseUrlTests
{
    [Theory]
    [InlineData("evil.example")]
    [InlineData("poison.example")]
    [InlineData("evil.example:5101")]
    [InlineData("localhost.evil.example")]
    [InlineData("127.0.0.1.evil.example")]
    [InlineData("")]
    [InlineData(null)]
    public void Attacker_or_unknown_authority_falls_back_to_the_default_public_origin(string? authority)
    {
        Assert.Equal("https://klive.dev", KliveLinkV2Routes.ResolveBaseUrl(null, authority));
    }

    [Fact]
    public void A_configured_origin_wins_over_whatever_the_request_claimed()
    {
        Assert.Equal("https://klive.dev", KliveLinkV2Routes.ResolveBaseUrl("https://klive.dev", "evil.example"));
        Assert.Equal("https://klive.uk", KliveLinkV2Routes.ResolveBaseUrl("https://klive.uk", "evil.example"));
        Assert.Equal("https://klive.uk", KliveLinkV2Routes.ResolveBaseUrl("https://klive.uk/", "evil.example"));
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("klive.uk")]
    [InlineData("ftp://klive.uk")]
    [InlineData("https://klive.uk/some/path")]
    [InlineData("https://user@klive.uk")]
    [InlineData("")]
    public void An_unusable_configured_origin_is_ignored(string configured)
    {
        Assert.Equal("https://klive.dev", KliveLinkV2Routes.ResolveBaseUrl(configured, "evil.example"));
    }

    [Theory]
    [InlineData("localhost:5101", "http://localhost:5101")]
    [InlineData("127.0.0.1:5101", "http://127.0.0.1:5101")]
    [InlineData("localhost", "http://localhost")]
    public void A_loopback_authority_is_kept_for_a_local_dev_install(string authority, string expected)
    {
        Assert.Equal(expected, KliveLinkV2Routes.ResolveBaseUrl(null, authority));
    }

    [Fact]
    public void NormalizeOrigin_returns_only_a_bare_origin()
    {
        Assert.Equal("https://klive.dev", KliveLinkV2Routes.NormalizeOrigin("https://klive.dev"));
        Assert.Equal("https://klive.dev", KliveLinkV2Routes.NormalizeOrigin("  https://klive.dev/  "));
        Assert.Equal("", KliveLinkV2Routes.NormalizeOrigin("https://klive.dev/klivelink"));
        Assert.Equal("", KliveLinkV2Routes.NormalizeOrigin("https://klive.dev/?x=1"));
        Assert.Equal("", KliveLinkV2Routes.NormalizeOrigin(null));
    }
}
