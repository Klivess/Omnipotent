using System.Collections.Specialized;
using System.Text;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.ServerHealth;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;
using HealthService = Omnipotent.Services.ServerHealth.ServerHealth;

namespace Omnipotent.Tests.ServerHealth
{
    public sealed class HealthRoutesTests
    {
        private static readonly string[] Paths = ["/serverhealth/now", "/serverhealth/history", "/serverhealth/hardware", "/serverhealth/storage", "/serverhealth/incidents"];

        private static async Task<ApiService> Registered()
        {
            var api = new ApiService();
            await new HealthRoutes(new HealthService(api), api).RegisterAsync();
            return api;
        }

        private static async Task<(int Status, JObject Body)> Call(ApiService api, string path, params (string Name, string Value)[] query)
        {
            var parameters = new NameValueCollection();
            foreach (var (name, value) in query) parameters[name] = value;
            var capture = new ApiService.CapturedResponse();
            await api.ControllerLookup[path].action(new ApiService.UserRequest { route = path, capture = capture, userParameters = parameters, userMessageContent = "" });
            return (capture.StatusCode, JObject.Parse(Encoding.UTF8.GetString(capture.Body)));
        }

        [Fact]
        public async Task EveryRoute_IsReadOnly_AndNeedsTheHealthPermission()
        {
            var api = await Registered();
            foreach (string path in Paths)
            {
                Assert.Equal(HttpMethod.Get, api.ControllerLookup[path].method);
                Assert.Equal(SystemPerms.HealthView, api.ControllerLookup[path].permission);
            }
            Assert.Equal("system.health.view", SystemPerms.HealthView.Key);
        }

        [Fact]
        public async Task BeforeTheFirstReading_EveryRouteAnswersInItsOwnShape()
        {
            var api = await Registered();
            foreach (string path in Paths) Assert.Equal(200, (await Call(api, path)).Status);
            Assert.Equal("unknown", (string?)(await Call(api, "/serverhealth/now")).Body["verdict"]!["tone"]);
            Assert.True((bool?)(await Call(api, "/serverhealth/hardware")).Body["pending"]);
            Assert.Empty((JArray)(await Call(api, "/serverhealth/incidents", ("days", "nonsense"))).Body["incidents"]!);
        }
    }
}
