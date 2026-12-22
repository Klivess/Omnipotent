using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniTrader.Backtesting;
using Omnipotent.Services.OmniTrader.Contracts;
using Omnipotent.Services.OmniTrader.Data;
using Omnipotent.Services.OmniTrader.Data.Crypto;
using Omnipotent.Services.OmniTrader.Execution;
using Omnipotent.Services.OmniTrader.MarketData;
using Omnipotent.Services.OmniTrader.Persistence;
using Omnipotent.Services.OmniTrader.Strategy;
using System.Net;

namespace Omnipotent.Tests.AuditFixes.P020OmniTrader
{
    internal sealed class StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public readonly List<string> Calls = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            Calls.Add(request.RequestUri!.AbsolutePath);
            return answer(request, body);
        }
        public static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK)
            => new(code) { Content = new StringContent(json) };
    }

    public abstract class TempDbTests : IDisposable
    {
        private readonly string path = Path.Combine(Path.GetTempPath(), $"ot-p020-{Guid.NewGuid():N}.db");
        internal readonly OmniTraderDb Db;
        protected TempDbTests()
        {
            Db = new OmniTraderDb(path);
            Db.InitialiseAsync().GetAwaiter().GetResult();
        }
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            foreach (var f in new[] { path, path + "-wal", path + "-shm" }) try { File.Delete(f); } catch { }
        }
    }

    public class CryptoQuoteBatchTests : TempDbTests
    {
        private HttpStatusCode? failWith;
        private int failAfter;

        private (DataHub Hub, StubHandler Http) Build(params string[] bad)
        {
            SourceHealth.Success("binance-spot", 1);
            var http = new StubHandler((req, _) =>
            {
                if (failWith is { } code && failAfter-- <= 0) return StubHandler.Json("{}", code);
                string query = Uri.UnescapeDataString(req.RequestUri!.Query);
                var symbols = query[(query.IndexOf('[') + 1)..query.IndexOf(']')].Split(',').Select(s => s.Trim('"')).ToList();
                if (symbols.Any(bad.Contains)) return StubHandler.Json("{\"code\":-1121}", HttpStatusCode.BadRequest);
                return StubHandler.Json("[" + string.Join(",", symbols.Select(s => $"{{\"symbol\":\"{s}\",\"lastPrice\":\"10\"}}")) + "]");
            });
            var hub = new DataHub(new MarketDataRouter(new CandleCacheRepository(Db)))
            {
                Crypto = new CryptoData { TickerClient = new HttpClient(http) }
            };
            return (hub, http);
        }

        [Fact]
        public async Task SeveralUnknownPairsFirst_GoodPairsAreStillQuoted()
        {
            var (hub, http) = Build("DEAAUSDT", "DEABUSDT", "DEACUSDT", "DEADUSDT");
            var rows = await hub.GetQuotesAsync(new[] { "DEAAUSDT", "DEABUSDT", "DEACUSDT", "DEADUSDT", "BTCUSDT", "ETHUSDT" });
            Assert.Equal(new[] { "BTCUSDT", "ETHUSDT" }, rows.Select(r => r.Symbol));
            Assert.False(SourceHealth.IsBackingOff("binance-spot"));

            // The bad pairs are known now, so another list holding them costs one call.
            int before = http.Calls.Count;
            rows = await hub.GetQuotesAsync(new[] { "DEAAUSDT", "DEABUSDT", "DEACUSDT", "DEADUSDT", "BTCUSDT" });
            Assert.Single(rows);
            Assert.Equal(before + 1, http.Calls.Count);
        }

        [Fact]
        public async Task LoopCutShortByARateLimit_StopsAtOnce()
        {
            var (hub, http) = Build("DEAAUSDT");
            failWith = HttpStatusCode.TooManyRequests;
            failAfter = 3; // batch 400, bad pair 400, BTC answered, then 429
            var rows = await hub.GetQuotesAsync(new[] { "DEAAUSDT", "BTCUSDT", "ETHUSDT", "SOLUSDT" });
            Assert.Equal("BTCUSDT", Assert.Single(rows).Symbol); // nothing earlier to serve, so the part that answered
            Assert.Equal(4, http.Calls.Count);
            SourceHealth.Success("binance-spot", 1);
        }

        [Fact]
        public async Task LoopCutShortByARateLimit_KeepsTheEarlierFullList()
        {
            var bad = new List<string>();
            SourceHealth.Success("binance-spot", 1);
            bool limited = false;
            var http = new StubHandler((req, _) =>
            {
                string query = Uri.UnescapeDataString(req.RequestUri!.Query);
                var symbols = query[(query.IndexOf('[') + 1)..query.IndexOf(']')].Split(',').Select(s => s.Trim('"')).ToList();
                if (symbols.Any(bad.Contains)) return StubHandler.Json("{}", HttpStatusCode.BadRequest);
                if (limited && symbols[0] == "SOLUSDT") return StubHandler.Json("{}", HttpStatusCode.TooManyRequests);
                return StubHandler.Json("[" + string.Join(",", symbols.Select(s => $"{{\"symbol\":\"{s}\",\"lastPrice\":\"10\"}}")) + "]");
            });
            var hub = new DataHub(new MarketDataRouter(new CandleCacheRepository(Db)))
            {
                Crypto = new CryptoData { TickerClient = new HttpClient(http) }
            };
            var list = new[] { "BTCUSDT", "ETHUSDT", "SOLUSDT" };
            Assert.Equal(3, (await hub.GetQuotesAsync(list)).Count);

            bad.Add("ETHUSDT");
            limited = true;
            await Task.Delay(TimeSpan.FromSeconds(8.5)); // past the quote TTL
            Assert.Equal(3, (await hub.GetQuotesAsync(list)).Count);
            Assert.Equal(5, http.Calls.Count); // first batch, second batch, BTC, ETH, SOL
            SourceHealth.Success("binance-spot", 1);
        }
    }

    public class KrakenCancelWithoutTxidTests : TempDbTests
    {
        private static OrderIntent Unresolved() => new()
        {
            Id = "o1", IntentId = "intent-1", DeploymentId = "d", Status = OrderStatus.Pending, PlacedUtc = DateTime.UtcNow,
            Request = new OrderRequest { IntentId = "intent-1", Side = OrderSide.Buy, Type = OrderType.Limit, Symbol = "BTCUSD", Qty = 1m },
        };

        private (KrakenOrderRouter Router, StubHandler Http) Build(Func<string, string> answer)
        {
            var http = new StubHandler((req, _) => StubHandler.Json(answer(req.RequestUri!.AbsolutePath)));
            return (new KrakenOrderRouter("k", Convert.ToBase64String(new byte[64]), new KrakenNonceStore(Db), http), http);
        }

        [Fact]
        public async Task FoundByClientId_IsCancelledOnKraken()
        {
            var (router, http) = Build(p => p.EndsWith("OpenOrders")
                ? "{\"error\":[],\"result\":{\"open\":{\"TX1\":{\"cl_ord_id\":\"intent-1\",\"status\":\"open\"}}}}"
                : "{\"error\":[],\"result\":{\"count\":1}}");
            var intent = Unresolved();
            await router.CancelOrderAsync(intent);
            Assert.Equal("TX1", intent.ExchangeOrderId);
            Assert.Equal(OrderStatus.Cancelled, intent.Status);
            Assert.Contains("/0/private/CancelOrder", http.Calls);
        }

        [Fact]
        public async Task NotFound_ThrowsAndLeavesTheStatus()
        {
            var (router, http) = Build(_ => "{\"error\":[],\"result\":{\"open\":{},\"closed\":{}}}");
            var intent = Unresolved();
            await Assert.ThrowsAsync<InvalidOperationException>(() => router.CancelOrderAsync(intent));
            Assert.Equal(OrderStatus.Pending, intent.Status);
            Assert.DoesNotContain("/0/private/CancelOrder", http.Calls);
        }

        [Fact]
        public async Task LookupFailure_ThrowsAndLeavesTheStatus()
        {
            var (router, _) = Build(_ => "{\"error\":[\"EAPI:Rate limit exceeded\"]}");
            var intent = Unresolved();
            await Assert.ThrowsAsync<InvalidOperationException>(() => router.CancelOrderAsync(intent));
            Assert.Equal(OrderStatus.Pending, intent.Status);
        }
    }

    public class BacktestQueueTests : TempDbTests
    {
        [Fact]
        public async Task JobThatCannotBeStarted_EndsAsFailedAndIsAnnounced()
        {
            await Db.WithWriteLockAsync(async conn =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TRIGGER no_start BEFORE UPDATE ON backtest_jobs WHEN NEW.status='running' BEGIN SELECT RAISE(ABORT,'cannot start'); END";
                await cmd.ExecuteNonQueryAsync();
            });
            var repo = new BacktestJobRepository(Db);
            await using var queue = new BacktestJobQueue(repo, new MarketDataRouter(new CandleCacheRepository(Db)), new StrategyRegistry(),
                new UniverseRepository(Db), _ => { }, (_, _) => { }, workers: 1);
            var done = new TaskCompletionSource<BacktestJobRow>(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Completed += row => { done.TrySetResult(row); return Task.CompletedTask; };
            queue.Start();
            await queue.EnqueueAsync(new BacktestConfig { StrategyClass = "X", Coin = "BTC", Currency = "USD", Interval = TimeInterval.OneDay, CandleCount = 10 });
            var finished = await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(BacktestJobStatus.Failed, finished.Status);
            Assert.Contains("cannot start", finished.Error);
        }

        [Fact]
        public async Task CancelFlag_StopsWorkThatOnlyWatchesItsToken()
        {
            bool cancel = false;
            var run = BacktestJobQueue.RunCancellableAsync<int>(async token => { await Task.Delay(Timeout.Infinite, token); return 1; },
                () => Task.FromResult(Volatile.Read(ref cancel)), TimeSpan.FromMilliseconds(20), default);
            await Task.Delay(100);
            Assert.False(run.IsCompleted);
            Volatile.Write(ref cancel, true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        [Fact]
        public async Task WorkThatFinishes_ReturnsItsResult()
            => Assert.Equal(7, await BacktestJobQueue.RunCancellableAsync(_ => Task.FromResult(7), () => Task.FromResult(false), TimeSpan.FromMinutes(5), default)
                .WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
