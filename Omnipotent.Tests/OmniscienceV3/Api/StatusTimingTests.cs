using System.Collections.Concurrent;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Api;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Tests.OmniscienceV3.Api
{
    /// <summary>A status answer that took long to build says where the time went; an ordinary one says nothing.</summary>
    [Collection(nameof(EngineKnobsCollection))]
    public class StatusTimingTests
    {
        [Fact]
        public async Task ASlowBuild_NamesItsParts_AndAnOrdinaryOneIsSilent()
        {
            string root = Path.Combine(Path.GetTempPath(), "omniv3_status_" + Guid.NewGuid().ToString("N"));
            var clock = new FixedClock(1_760_000_000_000);
            var logs = new ConcurrentQueue<string>();
            var host = new V3Host();
            host.Begin(clock.NowMs);
            var before = EngineQueries.StatusSlowAfter;
            try
            {
                Assert.True(host.SetReady(await V3Runtime.StartAsync(new V3RuntimeOptions
                {
                    Paths = new StorePaths(root), Clock = clock, LlmClient = new WsC.FakeLlm(), Log = logs.Enqueue, LogError = (_, _) => { },
                    Kernel = new KernelOptions { StartWorkers = false, StartLoop = false },
                }), clock.NowMs));
                var queries = new EngineQueries(host, clock, () => Array.Empty<string>());

                EngineQueries.StatusSlowAfter = TimeSpan.FromMinutes(10);
                queries.Status();
                Assert.DoesNotContain(logs, l => l.Contains("one status answer"));

                EngineQueries.StatusSlowAfter = TimeSpan.Zero;
                clock.Advance(EngineQueries.StatusServedFor + TimeSpan.FromSeconds(1)); // too old to serve: this ask builds
                queries.Status();
                string line = Assert.Single(logs, l => l.Contains("one status answer"));
                foreach (string part in new[] { "store files", "job counts", "model gate", "model calls of the last hour", "event range", "module health" })
                    Assert.Contains(part, line);
            }
            finally
            {
                EngineQueries.StatusSlowAfter = before;
                await host.StopAsync();
                try { Directory.Delete(root, true); }
                catch (IOException) { /* lingering handle on Windows; unique temp dir */ }
            }
        }
    }
}
