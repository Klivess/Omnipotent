using Omnipotent.Services.MemeScraper.Scraping;
using Omnipotent.Tests.MemeScraper;
using OpenQA.Selenium;
using Xunit.Abstractions;
using SeleniumMgr = Omnipotent.Services.SeleniumManager.SeleniumManager;

namespace Omnipotent.Tests.AuditFixes.SeleniumManager
{
    public class SeleniumSandboxTests
    {
        private readonly ITestOutputHelper output;

        public SeleniumSandboxTests(ITestOutputHelper output) => this.output = output;

        [Fact]
        public void Sessions_KeepTheChromeSandbox()
        {
            var session = new SeleniumMgr.SeleniumObject();
            try
            {
                session.ConfigureOptions(o =>
                {
                    ScraperBrowser.ApplyOptions(o);
                    Assert.NotEmpty(o.Arguments);
                    Assert.DoesNotContain(o.Arguments, a => a.Contains("sandbox", StringComparison.OrdinalIgnoreCase));
                });
            }
            finally
            {
                session.CloseDriver();
            }
        }

        /// <summary>Starts a real Chrome with the production options and reads Chrome's own sandbox report.</summary>
        [LiveFact]
        public async Task RealChrome_StartsAndReportsSandboxedRenderers()
        {
            var session = new SeleniumMgr.SeleniumObject();
            try
            {
                session.ConfigureOptions(o => ScraperBrowser.ApplyOptions(o));
                var driver = session.UseChromeDriver();
                driver.Navigate().GoToUrl("chrome://sandbox");
                string report = "";
                for (int i = 0; i < 40 && !report.Contains("Renderer"); i++)
                {
                    await Task.Delay(250);
                    report = driver.FindElement(By.TagName("body")).Text;
                }
                output.WriteLine(report);
                // Table rows only: the JSON policy dump under the table also mentions renderers.
                var renderers = report.Split('\n').Where(l => l.Contains(" Renderer ")).ToList();
                Assert.NotEmpty(renderers);
                Assert.All(renderers, l => Assert.Contains("Lockdown", l));
            }
            finally
            {
                session.CloseDriver();
            }
        }
    }
}
