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
        public void DomainService_SigningInOnAnotherCompanysDomain_GetsAWayForward()
        {
            var account = new RegisteredAccount { ServiceKey = "minecraft.net", Username = "klives", Notes = "site: live.com" };
            string? RefusalOn(string service, params string[] urls) =>
                HostSecretPolicy.Refusal($"{{account:{service}/password}}", HostSecretPolicy.PageHosts(urls),
                    svc => new[] { account, new() { ServiceKey = "live.com", Username = "klives" } }.Where(a => a.ServiceKey == svc));

            var refusal = RefusalOn("minecraft.net", "https://login.live.com/oauth20_authorize.srf");
            Assert.Contains("this is the login for minecraft.net", refusal); // the note is not honoured, so it is not named
            Assert.Contains("account_register service=\"live.com\" username=\"klives\"", refusal);
            Assert.Contains("password reset", refusal);
            Assert.Contains("{account:live.com/klives/password}", refusal);
            Assert.DoesNotContain("account_update", refusal);
            Assert.Null(RefusalOn("live.com", "https://login.live.com/oauth20_authorize.srf")); // following it works

            Assert.Contains("open the sign-in page by itself", RefusalOn("minecraft.net", "https://login.live.com/", "https://www.minecraft.net/"));
            Assert.DoesNotContain("open the sign-in page by itself", refusal);
        }

        [Fact]
        public void BareService_RefusalKeepsTheExistingNotes()
        {
            const string text = "{account:forum/password}", url = "https://forum.example.net/login";
            var refusal = Refusal(text, url);
            Assert.Contains("replaces the notes", refusal);
            const string start = "account_update service=\"forum\" username=\"klives\" notes=\"";
            Assert.Contains(start + "site: <domain>; made for the bot; site: https://board.example.org/login\"", refusal);

            // Doing what it says lets the login through, although the old notes name another site.
            string notes = refusal![(refusal.IndexOf(start) + start.Length)..].TrimEnd('.', '"').Replace("<domain>", "example.net");
            Assert.Null(HostSecretPolicy.Refusal(text, HostSecretPolicy.PageHosts(new[] { url }),
                _ => new[] { new RegisteredAccount { ServiceKey = "forum", Username = "klives", Notes = notes } }));

            var noNotes = Refusal("{account:paypal/password}", "https://paypal.example.net/");
            Assert.Contains("username=\"klives\" notes=\"site: <domain>\"", noNotes);
            Assert.DoesNotContain("replaces the notes", noNotes);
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
        [InlineData("shop.eu.auth0.com", "shop.eu.auth0.com")]
        [InlineData("shop.jp.auth0.com", "shop.jp.auth0.com")]
        [InlineData("shop.auth0.com", "shop.auth0.com")]
        [InlineData("shop.auth.us-east-1.amazoncognito.com", "shop.auth.us-east-1.amazoncognito.com")]
        [InlineData("acme.okta.com", "acme.okta.com")]
        [InlineData("www.okta.com", "okta.com")]
        [InlineData("shop.s3.eu-west-2.amazonaws.com", "shop.s3.eu-west-2.amazonaws.com")]
        [InlineData("login.shop.b2clogin.com", "shop.b2clogin.com")]
        [InlineData("shop-uc.a.run.app", "shop-uc.a.run.app")]
        [InlineData("shop.appspot.com", "shop.appspot.com")]
        [InlineData("x.lambda-url.us-east-1.on.aws", "x.lambda-url.us-east-1.on.aws")]
        [InlineData("x.2.azurestaticapps.net", "x.2.azurestaticapps.net")]
        [InlineData("x.z13.web.core.windows.net", "x.z13.web.core.windows.net")]
        [InlineData("x.up.railway.app", "x.up.railway.app")]
        [InlineData("shop.clerk.accounts.dev", "shop.clerk.accounts.dev")]
        [InlineData("login.shop.uk.com", "shop.uk.com")]
        public void SiteOf_IsWhatOneOwnerControls(string host, string site) => Assert.Equal(site, HostSecretPolicy.SiteOf(host));

        [Theory]
        [InlineData("shop.auth.us-east-1.amazoncognito.com", "evil.auth.us-east-1.amazoncognito.com")]
        [InlineData("shop.jp.auth0.com", "evil.jp.auth0.com")]
        [InlineData("acme.okta.com", "evil.okta.com")]
        [InlineData("okta.com", "evil.okta.com")]
        [InlineData("microsoft.com", "evil.eastus.cloudapp.azure.com")]
        [InlineData("shop-uc.a.run.app", "evil-uc.a.run.app")]
        [InlineData("run.app", "evil-uc.a.run.app")]
        [InlineData("shop.up.railway.app", "evil.up.railway.app")]
        [InlineData("klives.atlassian.net", "evil.atlassian.net")]
        public void ALoginForOneTenant_IsRefusedOnAnother(string own, string other)
        {
            string? RefusalOn(string service, string host) =>
                HostSecretPolicy.Refusal($"{{account:{service}/password}}", HostSecretPolicy.PageHosts(new[] { $"https://{host}/login" }),
                    svc => new[] { new RegisteredAccount { ServiceKey = svc, Username = "klives" } });

            Assert.Null(RefusalOn(own, own));
            // The record it proposes is for that tenant alone, not for a name all tenants share.
            Assert.Contains($"account_register service=\"{other}\"", RefusalOn(own, other));
            Assert.NotNull(RefusalOn(other, own));
        }

        [Theory]
        [InlineData("atlassian.com")]
        [InlineData("atlassian.net")]
        [InlineData("trello.com")]
        [InlineData("bitbucket.org")]
        [InlineData("atlassian")]
        public void AnAtlassianLogin_IsRefusedOnACustomersSite(string service) =>
            Assert.False(HostSecretPolicy.AccountMatchesHost(service, null, "evil.atlassian.net"));

        [Theory]
        [InlineData("klives.newhost.example", "evil.newhost.example")] // a hosting company no list knows
        [InlineData("klives.auth.us-east-1.newhost.example", "evil.auth.us-east-1.newhost.example")]
        [InlineData("shop.newhost.example", "evil.newhost.example")]
        [InlineData("app.newhost.example", "evil.newhost.example")]
        public void ANameBesideTheRecordedOne_IsRefused(string own, string other)
        {
            Assert.True(HostSecretPolicy.AccountMatchesHost(own, null, own));
            Assert.False(HostSecretPolicy.AccountMatchesHost(own, null, other));
            Assert.False(HostSecretPolicy.AccountMatchesHost(own, "site: third.newhost.example", other)); // a note admits only the host it names
        }

        /// <summary>Two hosts of one site that share a login: what the refusal says keeps one record and one password for both.</summary>
        [Theory]
        [InlineData("tickets.shop.example", null)]
        [InlineData("tickets.shop.example", "made for the bot")]
        [InlineData("shop", "site: tickets.shop.example")]
        public void FollowingTheRefusal_OpensEveryHostOfTheSite_WithOneRecord(string service, string? notes)
        {
            var account = new RegisteredAccount { ServiceKey = service, Username = "klives", Notes = notes };
            string? RefusalOn(string host) => HostSecretPolicy.Refusal($"{{account:{service}/password}}",
                HostSecretPolicy.PageHosts(new[] { $"https://{host}/login" }), _ => new[] { account });

            Assert.Null(RefusalOn("tickets.shop.example"));
            foreach (string host in new[] { "book.shop.example", "www.blog.shop.example" })
            {
                string refusal = RefusalOn(host)!;
                Assert.DoesNotContain("account_register", refusal);
                Assert.DoesNotContain("password reset", refusal);
                string start = $"account_update service=\"{service}\" username=\"klives\" notes=\"";
                account.Notes = refusal[(refusal.IndexOf(start, StringComparison.Ordinal) + start.Length)..].TrimEnd('.', '"')
                    .Replace("<domain>", HostSecretPolicy.OwnerOf(host));
                Assert.Null(RefusalOn(host));
            }
            foreach (string host in new[] { "tickets.shop.example", "book.shop.example", "blog.shop.example" })
                Assert.Null(RefusalOn(host));
            Assert.EndsWith(notes ?? "", account.Notes);
            Assert.NotNull(RefusalOn("evil.shop.example"));
        }

        [Theory]
        [InlineData("tickets.shop.example", "site: evil.example", "evil.example")]
        [InlineData("klives.atlassian.net", "site: evil.atlassian.net", "evil.atlassian.net")]
        [InlineData("shop-uc.a.run.app", "site: evil-uc.a.run.app", "evil-uc.a.run.app")]
        public void ANoteOnADomainAccount_NeverOpensAnotherSite(string service, string notes, string host) =>
            Assert.False(HostSecretPolicy.AccountMatchesHost(service, notes, host));

        [Theory]
        [InlineData("shop.example", "tickets.shop.example")]
        [InlineData("tickets.shop.example", "login.shop.example")]
        [InlineData("tickets.shop.example", "auth.eu.shop.example")]
        [InlineData("tickets.shop.example", "www.shop.example")]
        [InlineData("tickets.shop.example", "live.tickets.shop.example")]
        [InlineData("login.shop.co.uk", "accounts.shop.co.uk")]
        [InlineData("mail.google.com", "classroom.google.com")]
        [InlineData("shop.b2clogin.com", "x.shop.b2clogin.com")]
        [InlineData("accounts.shop.example", "tickets.shop.example")]
        [InlineData("auth.shop.example", "authenticate.shop.example")]
        [InlineData("login.shop.example", "session.shop.example")]
        [InlineData("auth.eu.shop.example", "tickets.shop.example")]
        [InlineData("klives.atlassian.net", "id.atlassian.com")]
        [InlineData("klives.atlassian.net", "atlassian.com")]
        [InlineData("trello.com", "id.atlassian.com")]
        public void AnOrdinarySitesOwnHosts_AreAllowed(string own, string host) =>
            Assert.True(HostSecretPolicy.AccountMatchesHost(own, null, host));

        [Fact]
        public void OktasOwnLogin_GoesIntoItsLoginHost() => Assert.True(HostSecretPolicy.AccountMatchesHost("okta.com", null, "login.okta.com"));

        [Fact]
        public void TheSwitch_IsNotHiddenAsACredential() =>
            Assert.False(Omnipotent.Service_Manager.OmniGlobalSettingsManager.IsCredentialName(HostControlManager.LoginSiteCheckSetting));

        [Fact]
        public void FocusedPage_InteropDoesNotThrow() => Assert.NotNull(FocusedPage.ReadUrls());
    }
}
