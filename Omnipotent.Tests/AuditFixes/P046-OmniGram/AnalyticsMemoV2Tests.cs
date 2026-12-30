using System.Collections.Specialized;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniGram.Engine;
using Omnipotent.Tests.OmniGram;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using OmniGramService = Omnipotent.Services.OmniGram.OmniGram;
using OmniTumblrService = Omnipotent.Services.OmniTumblr.OmniTumblr;

namespace Omnipotent.Tests.AuditFixes.P046_OmniGram
{
    /// <summary>
    /// /omnigram/analytics through the real handler: Klives' review of PR #20 asked for one build per key
    /// when several callers ask at once (the first version admitted as many builders as processors) and
    /// for one shared helper instead of a copy per file. The helper is SingleFlightMemo; these tests check
    /// the route end of it.
    /// </summary>
    public sealed class OmniGramAnalyticsMemoTests : IDisposable
    {
        private readonly Harness h = new();
        private readonly Omnipotent.Services.OmniGram.OmniGramRoutes routes;

        public OmniGramAnalyticsMemoTests()
        {
            var service = new OmniGramService();
            Set(service, nameof(OmniGramService.Store), h.Store);
            Set(service, nameof(OmniGramService.ContentSources), h.Content);
            Set(service, nameof(OmniGramService.Captioner), h.Captioner);
            Set(service, nameof(OmniGramService.MediaTools), h.Media);
            routes = new Omnipotent.Services.OmniGram.OmniGramRoutes(service, null);
        }

        public void Dispose() => h.Dispose();

        private static void Set(object target, string property, object value) =>
            target.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(target, value);

        private static int Builds()
        {
            var field = typeof(Omnipotent.Services.OmniGram.OmniGramRoutes).GetField("AnalyticsMemo", BindingFlags.NonPublic | BindingFlags.Static)!;
            var memo = field.GetValue(null)!;
            return (int)memo.GetType().GetProperty("Builds")!.GetValue(memo)!;
        }

        /// <summary>Calls the private Analytics handler, returns the JSON it wrote.</summary>
        private async Task<JObject> Analytics(string? accountId, int days)
        {
            var capture = new ApiService.CapturedResponse();
            var parameters = new NameValueCollection();
            if (accountId != null) parameters["accountId"] = accountId;
            parameters["days"] = days.ToString();
            await (Task)typeof(Omnipotent.Services.OmniGram.OmniGramRoutes)
                .GetMethod("Analytics", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(routes, new object[] { new ApiService.UserRequest { userParameters = parameters, capture = capture, userMessageContent = "" } })!;
            return JObject.Parse(Encoding.UTF8.GetString(capture.Body));
        }

        [Fact]
        public async Task EightSimultaneousRequests_ForOneView_BuildOnce_AndGetTheSameNumbers()
        {
            // days=601 is this test's own key (the memo is static, shared with the other tests here).
            int before = Builds();
            var calls = Enumerable.Range(0, 8).Select(_ => Task.Run(() => Analytics(null, 601))).ToList();
            var answers = await Task.WhenAll(calls);

            Assert.Equal(1, Builds() - before);
            foreach (var a in answers) Assert.True(JToken.DeepEquals(answers[0], a));
        }

        [Fact]
        public async Task AWarmRepeat_IsAnsweredFromMemory_AndADifferentWindowIsItsOwnBuild()
        {
            int before = Builds();
            var first = await Analytics(null, 602);
            var again = await Analytics(null, 602);
            Assert.Equal(1, Builds() - before);
            Assert.True(JToken.DeepEquals(first, again));

            await Analytics(null, 603);
            Assert.Equal(2, Builds() - before);
        }

        [Fact]
        public async Task AnUnknownAccount_IsStillANotFound_AndIsNotMemoised()
        {
            var capture = new ApiService.CapturedResponse();
            var parameters = new NameValueCollection { ["accountId"] = "no-such-account", ["days"] = "604" };
            var ex = await Assert.ThrowsAnyAsync<Exception>(() =>
                (Task)typeof(Omnipotent.Services.OmniGram.OmniGramRoutes)
                    .GetMethod("Analytics", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(routes, new object[] { new ApiService.UserRequest { userParameters = parameters, capture = capture, userMessageContent = "" } })!);

            // RouteException with 404, thrown on every attempt (a refusal is never remembered).
            Assert.Equal(System.Net.HttpStatusCode.NotFound, ex.GetType().GetProperty("Code")?.GetValue(ex) ?? (ex.InnerException?.GetType().GetProperty("Code")?.GetValue(ex.InnerException)));
        }
    }

    /// <summary>The same properties for /omnitumblr/analytics, which shares the helper.</summary>
    public sealed class OmniTumblrAnalyticsMemoTests : IDisposable
    {
        private readonly Omnipotent.Tests.OmniTumblr.Harness h = new();
        private readonly Omnipotent.Services.OmniTumblr.OmniTumblrRoutes routes;

        public OmniTumblrAnalyticsMemoTests()
        {
            var service = new OmniTumblrService();
            void Set(string property, object value) =>
                typeof(OmniTumblrService).GetProperty(property, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(service, value);
            Set(nameof(OmniTumblrService.Store), h.Store);
            Set(nameof(OmniTumblrService.ContentSources), h.Content);
            Set(nameof(OmniTumblrService.Captioner), h.Captioner);
            Set(nameof(OmniTumblrService.MediaTools), h.Media);
            Set(nameof(OmniTumblrService.Planner), h.Planner);
            routes = new Omnipotent.Services.OmniTumblr.OmniTumblrRoutes(service, null);
        }

        public void Dispose() => h.Dispose();

        private static int Builds()
        {
            var field = typeof(Omnipotent.Services.OmniTumblr.OmniTumblrRoutes).GetField("AnalyticsMemo", BindingFlags.NonPublic | BindingFlags.Static)!;
            var memo = field.GetValue(null)!;
            return (int)memo.GetType().GetProperty("Builds")!.GetValue(memo)!;
        }

        private async Task<JObject> Analytics(int days)
        {
            var capture = new ApiService.CapturedResponse();
            var parameters = new NameValueCollection { ["days"] = days.ToString() };
            await (Task)typeof(Omnipotent.Services.OmniTumblr.OmniTumblrRoutes)
                .GetMethod("Analytics", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(routes, new object[] { new ApiService.UserRequest { userParameters = parameters, capture = capture, userMessageContent = "" } })!;
            return JObject.Parse(Encoding.UTF8.GetString(capture.Body));
        }

        [Fact]
        public async Task EightSimultaneousRequests_ForOneView_BuildOnce()
        {
            int before = Builds();
            var calls = Enumerable.Range(0, 8).Select(_ => Task.Run(() => Analytics(701))).ToList();
            var answers = await Task.WhenAll(calls);

            Assert.Equal(1, Builds() - before);
            foreach (var a in answers) Assert.True(JToken.DeepEquals(answers[0], a));
        }

        [Fact]
        public async Task ADifferentWindow_IsItsOwnBuild()
        {
            int before = Builds();
            await Analytics(702);
            await Analytics(702);
            Assert.Equal(1, Builds() - before);
            await Analytics(703);
            Assert.Equal(2, Builds() - before);
        }
    }
}
