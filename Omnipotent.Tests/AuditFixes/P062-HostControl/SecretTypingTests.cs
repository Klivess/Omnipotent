using Omnipotent.Services.AccountRegistry;
using Omnipotent.Services.HostControl;

namespace Omnipotent.Tests.AuditFixes.P062_HostControl
{
    /// <summary>A stored login is typed only into a page of its account's own site; anything else is refused with what to do instead.</summary>
    public class SecretTypingTests
    {
        private static readonly RegisteredAccount[] Accounts =
        {
            new() { ServiceKey = "github.com", Username = "klives" },
            new() { ServiceKey = "paypal", Username = "klives" },
            new() { ServiceKey = "forum", Username = "klives", Notes = "made for the bot; site: https://board.example.org/login" },
        };

        private static string? Refusal(string text, params string[] urls) =>
            HostSecretPolicy.Refusal(text, HostSecretPolicy.PageHosts(urls), svc => Accounts.Where(a => a.ServiceKey == svc));

        [Theory]
        [InlineData("{account:github.com/password}", "https://github.com/login")]
        [InlineData("{account:github.com/klives/password}", "https://gist.github.com/")]
        [InlineData("{account:paypal/password}", "https://www.paypal.com/signin")]
        [InlineData("{account:forum/password}", "https://board.example.org/login")]
        [InlineData("{SomeVaultName}", "https://shop.example/")]
        public void OwnSite_IsAllowed(string text, string url) => Assert.Null(Refusal(text, url));

        [Theory]
        [InlineData("https://evil.example/github.com")]
        [InlineData("https://github.com.evil.example/login")]
        [InlineData("https://github.com@evil.example/")]
        [InlineData("https://klives.github.io/")]
        [InlineData("https://githubb.com/")]
        public void AnotherSite_IsRefused(string url)
        {
            var refusal = Refusal("{account:github.com/password}", url);
            Assert.NotNull(refusal);
            Assert.Contains("github.com", refusal);
            Assert.Contains("computer_navigate", refusal);
        }

        [Fact]
        public void BareServiceName_IsNotMatchedByTheWordAlone()
        {
            Assert.NotNull(Refusal("{account:paypal/password}", "https://paypal.example.net/"));
            Assert.Contains("site: <domain>", Refusal("{account:paypal/password}", "https://paypal.example.net/"));
        }

        [Fact]
        public void FocusOutsideAWebPage_RefusesEverySecret()
        {
            Assert.NotNull(Refusal("{account:github.com/password}"));
            Assert.NotNull(Refusal("{SomeVaultName}"));
            Assert.NotNull(Refusal("{SomeVaultName}", "file:///C:/page.html"));
        }

        [Fact]
        public void EveryFrameAroundTheFocusMustMatch()
        {
            const string text = "{account:github.com/password}";
            Assert.NotNull(Refusal(text, "https://evil.example/frame", "https://github.com/login"));
            Assert.NotNull(Refusal(text, "https://github.com/login", "https://evil.example/"));
            Assert.Null(Refusal(text, "about:srcdoc", "", "https://github.com/login"));
        }

        [Fact]
        public void Split_KeepsOrdinaryBracesAsText()
        {
            var pieces = HostSecretPolicy.Split("me\t{Mail}{x}{account:github.com/password}\n", n => n == "Mail");
            Assert.Equal(new[] { "me\t", "{Mail}", "{x}", "{account:github.com/password}", "\n" }, pieces.Select(p => p.Text));
            Assert.Equal(new[] { false, true, false, true, false }, pieces.Select(p => p.IsSecret));
        }

        [Theory]
        [InlineData("login.shop.co.uk", "shop.co.uk")]
        [InlineData("api.github.com", "github.com")]
        [InlineData("a.b.github.io", "b.github.io")]
        [InlineData("192.168.1.20", "192.168.1.20")]
        public void SiteOf_IsWhatOneOwnerControls(string host, string site) => Assert.Equal(site, HostSecretPolicy.SiteOf(host));

        [Fact]
        public void TheSwitch_IsNotHiddenAsACredential() =>
            Assert.False(Omnipotent.Service_Manager.OmniGlobalSettingsManager.IsCredentialName(HostControlManager.LoginSiteCheckSetting));

        [Fact]
        public void FocusedPage_InteropDoesNotThrow() => Assert.NotNull(FocusedPage.ReadUrls());
    }
}
