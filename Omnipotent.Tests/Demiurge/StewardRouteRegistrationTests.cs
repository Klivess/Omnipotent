using System.Diagnostics;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;

namespace Omnipotent.Tests.Demiurge;

public sealed class StewardRouteRegistrationTests
{
    [Fact]
    public void Cache_health_admission_serializes_count_and_waiters_with_distinct_camelcase_names()
    {
        var gate = new StewardWakeAdmission(() => 1);
        Assert.True(gate.TryAdmit("running", "commander", "go", out _));
        Assert.False(gate.TryAdmit("waiting", "worker", "go", out _));
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(DemiurgeRoutes.DescribeAdmission(gate.Describe()),
            new Newtonsoft.Json.JsonSerializerSettings
            {
                ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
            });
        var result = Newtonsoft.Json.Linq.JObject.Parse(json);
        Assert.Equal(1, (int)result["deferredCount"]!);
        var waiter = Assert.Single((Newtonsoft.Json.Linq.JArray)result["deferred"]!);
        Assert.Equal("waiting", (string?)waiter["stewardID"]);
        Assert.Equal(1, (int)result["active"]!);
    }

    [Fact]
    public void A_computer_is_found_whoever_owns_it_and_a_lost_one_is_not()
    {
        string file = Path.Combine(Path.GetTempPath(), $"computers-{Guid.NewGuid():N}.json");
        try
        {
            var registry = new ContainerRegistry(_ => { }, file);
            registry.Add(new DesktopContainerRecord { ContainerID = "stewards", StewardID = "a-steward", AgentID = "commander" });
            registry.Add(new DesktopContainerRecord { ContainerID = "kliveagents", StewardID = ExternalDesktopOwners.KliveAgentOwnerID });
            registry.Add(new DesktopContainerRecord { ContainerID = "gone", StewardID = "a-steward", AgentID = "worker", Lost = true });

            // KliveAgent is no Steward, so its computer on the page could never be woken.
            Assert.Equal(ExternalDesktopOwners.KliveAgentOwnerID, DemiurgeRoutes.FindComputer(registry, "kliveagents")?.StewardID);
            Assert.Equal("a-steward", DemiurgeRoutes.FindComputer(registry, "stewards")?.StewardID);
            Assert.Null(DemiurgeRoutes.FindComputer(registry, "gone"));
            Assert.Null(DemiurgeRoutes.FindComputer(registry, null));
            Assert.Null(DemiurgeRoutes.FindComputer(null, "stewards"));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Core_routes_register_against_injected_api_without_service_lookup()
    {
        var api = new ApiService();
        var demiurge = new Omnipotent.Services.Demiurge.Demiurge(api);
        var stopwatch = Stopwatch.StartNew();

        await new DemiurgeRoutes(demiurge).RegisterRoutes().WaitAsync(TimeSpan.FromSeconds(2));

        stopwatch.Stop();
        Assert.True(api.ControllerLookup.ContainsKey("/demiurge/overview"));
        Assert.True(api.ControllerLookup.ContainsKey("/demiurge/story"));
        Assert.True(api.ControllerLookup.ContainsKey("/demiurge/get"));
        Assert.True(api.ControllerLookup.ContainsKey("/demiurge/analytics/all"));
        Assert.True(api.ControllerLookup.ContainsKey("/demiurge/cost-simulator"));
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2),
            $"Core route registration took {stopwatch.Elapsed}.");
    }
}
