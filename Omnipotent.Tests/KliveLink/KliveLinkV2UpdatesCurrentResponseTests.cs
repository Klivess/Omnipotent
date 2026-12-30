using System.Net;
using KliveLink.Contracts;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveLink;

namespace Omnipotent.Tests.KliveLink
{
    /// <summary>
    /// GET /klivelink/v2/updates/current serialised _parent.Updates.GetCurrent() without checking it.
    /// GetCurrent answers null whenever SavedData/KliveLink/updates.json does not exist - the normal
    /// state, since POST /klivelink/v2/updates has never been called - and JsonConvert.SerializeObject
    /// of that null is the bare word null. KliveAPI.ReturnResponse only treats {...} / [...] as JSON
    /// (OmniPaths.IsValidJson), so it re-encoded the bare null into the 6-byte string "null": not an
    /// object, not even JSON null. A client reading .version/.url got a null deref and could not tell
    /// "no update configured" from a fault. The route now decides through UpdatesCurrentResponse.
    /// </summary>
    public sealed class KliveLinkV2UpdatesCurrentResponseTests
    {
        [Fact]
        public void NoManifestConfigured_Is404WithAnErrorObject_NotA200Null()
        {
            var (body, code) = KliveLinkV2Routes.UpdatesCurrentResponse(null);

            Assert.Equal(HttpStatusCode.NotFound, code);
            Assert.StartsWith("{", body);                       // a JSON container: ReturnResponse leaves it alone
            Assert.Equal(KliveLinkV2Routes.NoUpdateManifestMessage, JObject.Parse(body).Value<string>("error"));
            Assert.Equal("No update manifest configured", KliveLinkV2Routes.NoUpdateManifestMessage);
            Assert.NotEqual("null", body);
            Assert.NotEqual("\"null\"", body);
        }

        [Fact]
        public void PublishedManifest_Is200AndRoundTrips()
        {
            var stored = new V2UpdateManifest
            {
                Version = "9.9.9",
                Url = "https://example.invalid/klivelink-agent.exe",
                Sha256 = "abc123",
                RolloutRing = "beta",
            };

            var (body, code) = KliveLinkV2Routes.UpdatesCurrentResponse(stored);

            Assert.Equal(HttpStatusCode.OK, code);
            Assert.StartsWith("{", body);
            var parsed = System.Text.Json.JsonSerializer.Deserialize<V2UpdateManifest>(body, V2Json.Options);
            Assert.NotNull(parsed);
            Assert.Equal("9.9.9", parsed!.Version);
            Assert.Equal("https://example.invalid/klivelink-agent.exe", parsed.Url);
            Assert.Equal("abc123", parsed.Sha256);
            Assert.Equal("beta", parsed.RolloutRing);
        }
    }
}
