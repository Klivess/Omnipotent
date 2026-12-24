using System.Reflection;
using Omnipotent.Service_Manager;
using Omnipotent.Services.Demiurge.Stimulus;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Data;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Sessions;
using Omnipotent.Services.OmniTrader.Strategy;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Temporal;

namespace Omnipotent.Tests.ServerHealth
{
    /// <summary>Work that outlives whoever started it is charged to the service it belongs to, under a name Klives knows.</summary>
    public sealed class WorkNamingTests
    {
        private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
        private static readonly WorkTag Mail = WorkMeter.TagFor("KliveMail", "Reading new mail");

        [Fact]
        public async Task AStimulus_IsDeliveredAsDemiurgesWork_WhoeverSentIt()
        {
            var delivered = new TaskCompletionSource<WorkTag?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var queue = new StimulusQueue(_ => { }) { OnDeliver = _ => { delivered.TrySetResult(WorkMeter.Current); return Task.CompletedTask; } };
            var mail = new StimulusEnvelope { StewardID = "t" + Guid.NewGuid().ToString("N")[..12], HookID = "h", SourceKind = "mail", Payload = "hello" };
            try
            {
                await WorkMeter.RunAsync(Mail, () => queue.EnqueueAsync(mail, "commander"));
                Assert.Same(WorkMeter.TagFor(new Omnipotent.Services.Demiurge.Demiurge().GetName()), await delivered.Task.WaitAsync(TimeSpan.FromSeconds(30)));
            }
            finally { queue.Stop(); }
        }

        [Theory]
        [InlineData(typeof(PaperSession))]
        [InlineData(typeof(LiveSession))]
        [InlineData(typeof(MultiAssetSession))]
        public async Task ARunningStrategy_IsNamed_WhoeverDeployedIt(Type kind)
        {
            string name = "Night owl " + Guid.NewGuid().ToString("N")[..8];
            var config = new DeploymentConfig
            {
                StrategyClass = "studio:1a2b@v3", Symbol = "BTCUSDT", Interval = Omnipotent.Services.OmniTrader.Contracts.TimeInterval.OneHour, Mode = SessionMode.Paper,
                Origin = new DeploymentOrigin { StrategyName = name },
            };
            // Without a market data source the loops find nothing to do.
            object session = kind == typeof(PaperSession)
                ? new PaperSession("d", config, new Quiet(), null!, null!, null!, null!, null!, _ => { }, (_, _) => { })
                : kind == typeof(LiveSession)
                ? new LiveSession("d", config, new Quiet(), null!, null!, null!, null!, null!, null!, _ => { }, (_, _) => { })
                : new MultiAssetSession("d", config, new Quiet(), SessionMode.Paper, null!, new BinanceUniverseProvider(), null, null!, null!, null!, null!, _ => { }, (_, _) => { }, basket: ["BTCUSDT"]);
            using var stop = new CancellationTokenSource(50);
            await WorkMeter.RunAsync(Mail, () => (Task)kind.GetMethod("RunLoopAsync", Private)!.Invoke(session, [stop.Token])!);

            var strategy = Assert.Single(WorkMeter.Read(out _, out _), r => r.Tag.Activity == "Strategy " + name);
            Assert.Equal("OmniTrader", strategy.Tag.Service);
            Assert.True(strategy.Cycles > 0);
        }

        [Fact]
        public async Task AStrategyDeployedByHand_IsNamedByWhatItCallsItself()
        {
            WorkTag? by = null;
            var config = new DeploymentConfig { StrategyClass = "a", Symbol = "BTCUSDT", Interval = Omnipotent.Services.OmniTrader.Contracts.TimeInterval.OneHour, Mode = SessionMode.Paper };
            await Task.Run(() => { SessionManager.NameWork(config, new Titled()); by = WorkMeter.Current; });
            Assert.Equal("OmniTrader: Strategy Buy the dip", by!.ToString());
            await Task.Run(() => { SessionManager.NameWork(config, new Quiet()); by = WorkMeter.Current; });
            Assert.Equal("OmniTrader: Strategy for BTCUSDT", by!.ToString());
        }

        private class Quiet : TradingStrategy
        {
            public override Task OnCandleClose(OHLCCandle candle, CancellationToken ct) => Task.CompletedTask;
        }

        [TradingStrategy("Buy the dip", "Buys what fell.")]
        private sealed class Titled : Quiet { }

        [Fact]
        public async Task AMarketDataFeed_IsNotTheWorkOfItsFirstSubscriber()
        {
            var seen = new TaskCompletionSource<WorkTag?>(TaskCreationOptions.RunContinuationsAsynchronously);
            static async IAsyncEnumerable<OHLCCandle> OneBar()
            {
                await Task.Yield();
                yield return new OHLCCandle(DateTime.UtcNow, 1, 1, 1, 1, 1);
            }
            Func<CancellationToken, IAsyncEnumerable<OHLCCandle>> producer = _ => OneBar();
            Func<OHLCCandle, Task> onCandle = _ => { seen.TrySetResult(WorkMeter.Current); return Task.CompletedTask; };
            var feedType = typeof(MarketDataRouter).GetNestedType("StreamSubscription", BindingFlags.NonPublic)!;
            object feed = Activator.CreateInstance(feedType, producer, onCandle)!;
            await WorkMeter.RunAsync(Mail, async () =>
            {
                var bars = (IAsyncEnumerable<OHLCCandle>)feedType.GetMethod("SubscribeAsync")!.Invoke(feed, [CancellationToken.None])!;
                await foreach (var _ in bars) break;
            });
            Assert.Equal("OmniTrader: Market data", (await seen.Task.WaitAsync(TimeSpan.FromSeconds(30)))!.ToString());
        }

        [Fact]
        public async Task AModulesJobs_AreNamedByItsTitle()
        {
            string root = Path.Combine(Path.GetTempPath(), "omniv3_naming_" + Guid.NewGuid().ToString("N"));
            var clock = new FixedClock(Instant.FromUtc(new DateTime(2024, 11, 5, 12, 0, 0, DateTimeKind.Utc)));
            await using (var stores = await OmniscienceStores.OpenAsync(new StorePaths(root), clock))
            await using (var host = new ModuleHost(stores, clock, new KernelOptions { StartWorkers = false, StartLoop = false }, _ => { }, (_, _) => { }))
            {
                var module = new TitledModule();
                host.Register(module);
                await WorkMeter.RunAsync(WorkMeter.TagFor("Omniscience"), () => host.Resolve("test.titled", "enrich")!(null!));
                Assert.Equal("Omniscience: Visual search", module.RanAs!.ToString());
            }
            try { Directory.Delete(root, true); } catch (IOException) { }
        }

        private sealed class TitledModule : IntelModuleBase
        {
            public WorkTag? RanAs;
            public override ModuleManifest Manifest => new() { Id = "test.titled", Version = 1, Title = "Visual search" };
            public override Task<string?> ExecuteAsync(JobContext job) { RanAs = WorkMeter.Current; return Task.FromResult<string?>(null); }
        }
    }
}
