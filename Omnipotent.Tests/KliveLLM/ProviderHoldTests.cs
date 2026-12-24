using System.Net;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Llm;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Temporal;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.KliveLLM
{
    /// <summary>
    /// A provider that refuses everything is asked by one background call at a time, and the jobs wait without losing an
    /// attempt. On 23 Dec 2026 NVIDIA answered 429 for half an hour: every job sent its calls regardless, and died.
    /// </summary>
    public class ProviderHoldTests : IAsyncLifetime
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "llm_hold_" + Guid.NewGuid().ToString("N"));
        private readonly FixedClock clock = new(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds());
        private OmniscienceStores stores = null!;

        public async Task InitializeAsync() => stores = await OmniscienceStores.OpenAsync(new StorePaths(root), clock);

        public async Task DisposeAsync()
        {
            await stores.DisposeAsync();
            try { Directory.Delete(root, true); }
            catch (IOException) { /* unique temp dir */ }
        }

        private DateTime Now() => DateTimeOffset.FromUnixTimeMilliseconds(clock.NowMs).UtcDateTime;
        private static TimeSpan Min(double minutes) => TimeSpan.FromMinutes(minutes);

        private LlmService Service(FakeProvider provider, LlmRoutingDocument? doc = null, Func<string, bool>? switches = null) => new(new HttpClient(provider))
        {
            Gates = new LlmGates(Now),
            Routing = LlmRoutingStore.InMemory(doc ?? LlmSendingKit.OnAddedRouter()),
            ActiveProviderOverride = LlmService.LLMProvider.AIRouter,
            SwitchOverride = switches ?? (_ => true),
            FairUse = new AIRouterFairUseLimiter(4, 1_000, 10_000_000, Now, (_, ct) => Task.Delay(5, ct), new PrefixSurvivalMeter()),
            RouterConfigurationOverride = router => router.IsLocal ? null : new LlmService.RemoteLLMProviderConfiguration(
                router.Id == LlmRouterIds.AIRouter ? LlmService.LLMProvider.AIRouter : LlmService.LLMProvider.CustomOpenAI,
                router.Name, $"https://{router.Id}.test/v1/chat/completions", "key", router.DefaultModel ?? router.Id + "-default"),
        };

        // ── the hold itself ──

        [Fact]
        public void AHoldGrowsWithEachRefusedProbe_LetsOneProbeThrough_AndEndsWithAnAnswer()
        {
            var gates = new LlmGates(Now);
            Assert.Null(gates.EnterProvider("nvidia", "m", 1, out long probe));
            Assert.Equal(0L, probe);
            Assert.Equal(Now() + Min(1), gates.HoldProvider("nvidia", "m", "refuses", null, 1, probe: 0).UntilUtc);

            foreach (double next in new[] { 2, 5, 15, 15 })
            {
                Assert.NotNull(gates.EnterProvider("nvidia", "m", 1, out _));
                Assert.NotNull(gates.ProviderHeld("NVIDIA", "M", 1));
                clock.Advance(Min(15));
                Assert.Null(gates.ProviderHeld("nvidia", "m", 1));
                Assert.Null(gates.EnterProvider("nvidia", "m", 1, out probe));
                Assert.NotEqual(0L, probe);
                // While the probe is out nobody follows it, however late it is.
                clock.Advance(Min(30));
                Assert.NotNull(gates.EnterProvider("nvidia", "m", 1, out long second));
                Assert.Equal(0L, second);
                Assert.Equal(Now() + Min(next), gates.HoldProvider("nvidia", "m", "refuses", null, 1, probe).UntilUtc);
            }

            // Another model, or another router, is not concerned.
            Assert.Null(gates.EnterProvider("nvidia", "other", 1, out _));
            Assert.Null(gates.EnterProvider("openai", "m", 1, out _));

            gates.ClearProvider("nvidia", "m");
            Assert.Null(gates.EnterProvider("nvidia", "m", 1, out probe));
            Assert.Equal(0L, probe);
            Assert.Equal(0, gates.HoldProvider("nvidia", "m", "refuses", null, 1, probe: 0).Step);
        }

        [Fact]
        public void CallsAlreadyOut_WhenTheHoldOpened_DoNotLengthenItUnlessTheProviderAsks()
        {
            var gates = new LlmGates(Now);
            var opened = gates.HoldProvider("nvidia", "m", "refuses", null, 1, probe: 0);
            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.Equal(opened, gates.HoldProvider("nvidia", "m", "refuses", null, 1, probe: 0));
            Assert.Equal(Now() + Min(8), gates.HoldProvider("nvidia", "m", "refuses", Min(8), 1, probe: 0).UntilUtc);
        }

        [Fact]
        public void AProbeWithoutAVerdict_LeavesTheQuestionToTheNext_AndAChangedRouteEndsTheHold()
        {
            var gates = new LlmGates(Now);
            gates.HoldProvider("nvidia", "m", "refuses", null, 1, probe: 0);
            clock.Advance(Min(2));
            Assert.Null(gates.EnterProvider("nvidia", "m", 1, out long probe));
            Assert.NotEqual(0L, probe);
            gates.EndProbe("nvidia", "m", probe);
            Assert.Null(gates.EnterProvider("nvidia", "m", 1, out probe));
            Assert.NotEqual(0L, probe);

            long old = probe;
            Assert.Null(gates.EnterProvider("nvidia", "m", 2, out probe));
            Assert.Equal(0L, probe);
            // The probe sent under the old route reports back: the hold it opens is the old route's.
            gates.HoldProvider("nvidia", "m", "refuses", null, 1, old);
            Assert.Null(gates.EnterProvider("nvidia", "m", 2, out _));

            gates.HoldProvider("nvidia", "m", "refuses", null, 2, probe: 0);
            gates.ClearProviders("openai");
            Assert.NotNull(gates.ProviderHeld("nvidia", "m", 2));
            gates.ClearProviders("nvidia");
            Assert.Null(gates.ProviderHeld("nvidia", "m", 2));
        }

        [Fact]
        public void AProbeWhoseHoldHasEnded_DoesNotEndTheTurnOfALaterOne()
        {
            var gates = new LlmGates(Now);
            gates.HoldProvider("nvidia", "m", "refuses", null, 1, probe: 0);
            clock.Advance(Min(2));
            Assert.Null(gates.EnterProvider("nvidia", "m", 1, out long first));
            gates.ClearProvider("nvidia", "m"); // someone waiting was answered meanwhile
            gates.HoldProvider("nvidia", "m", "refuses", null, 1, probe: 0);
            clock.Advance(Min(2));
            Assert.Null(gates.EnterProvider("nvidia", "m", 1, out long second));
            Assert.NotEqual(first, second);

            gates.EndProbe("nvidia", "m", first);
            Assert.NotNull(gates.EnterProvider("nvidia", "m", 1, out _));
            gates.HoldProvider("nvidia", "m", "refuses", null, 1, first);
            Assert.Equal((second, 0), (gates.ProviderHeld("nvidia", "m", 1)!.Probe, gates.ProviderHeld("nvidia", "m", 1)!.Step));
            gates.EndProbe("nvidia", "m", second);
            Assert.Null(gates.EnterProvider("nvidia", "m", 1, out long third));
            Assert.NotEqual(0L, third);
        }

        // ── a queue of people's jobs behind it ──

        private sealed class Job
        {
            public required string Name;
            public long NotBeforeMs;
            public bool Done;
            public int Sent;
        }

        /// <summary>The background lane in small: once a minute it asks its gate, then runs what is due, three at a time.
        /// A job that fails without being put back to wait fails the test.</summary>
        private async Task RunMinuteAsync(OmniLlm llm, LlmBackgroundGate gate, List<Job> jobs, FakeProvider provider)
        {
            await llm.RefreshHoldAsync(LlmBackgroundGate.HoldCheckEvery, CancellationToken.None);
            foreach (var job in jobs.Where(j => !j.Done && j.NotBeforeMs <= clock.NowMs).OrderBy(j => j.NotBeforeMs).Take(3).ToList())
            {
                if (gate.ShouldPause()) break;
                int before = provider.Count;
                try
                {
                    Assert.True((await llm.CallAsync(Call(job.Name), CancellationToken.None)).Success);
                    job.Done = true;
                }
                catch (JobFailureException ex)
                {
                    Assert.NotNull(ex.DeferFor);
                    Assert.True(ex.DeferFor > LlmBackgroundGate.HoldCheckEvery);
                    job.NotBeforeMs = clock.NowMs + (long)ex.DeferFor!.Value.TotalMilliseconds;
                }
                job.Sent += provider.Count - before;
            }
            clock.Advance(Min(1));
        }

        private static LlmCall Call(string name, AIRouterWorkClass workClass = AIRouterWorkClass.Background) => new()
        {
            ModuleId = "knowledge.deduction", Purpose = "deduction.extract", Request = LlmSendingKit.Request("omniscience-bg-" + name, workClass),
        };

        private (OmniLlm Llm, LlmBackgroundGate Gate) Omniscience(LlmService service)
        {
            var llm = new OmniLlm(new KliveLlmClient(() => Task.FromResult<LlmService?>(service)), stores.Intel, clock, new TokenEstimator());
            return (llm, new LlmBackgroundGate(llm, pause: TimeSpan.FromMilliseconds(5)));
        }

        private static List<Job> People(int count = 12) => Enumerable.Range(0, count).Select(i => new Job { Name = "person-" + i }).ToList();

        [Theory]
        [InlineData(HttpStatusCode.TooManyRequests, 31)]   // it says a minute, each time
        [InlineData(HttpStatusCode.PaymentRequired, 6)]    // it does not say: 1, 2, 5, 15 minutes
        [InlineData(HttpStatusCode.NotFound, 6)]
        public async Task HalfAnHourOfRefusals_CostsOneCallAtATime_AndNoJobAnAttempt(HttpStatusCode refusal, int atMost)
        {
            long servesAgain = clock.NowMs + (long)Min(30).TotalMilliseconds;
            var provider = new FakeProvider((_, _) => clock.NowMs >= servesAgain ? LlmSendingKit.Ok()
                : LlmSendingKit.Json("{\"error\":{\"message\":\"refused\"}}", refusal, refusal == HttpStatusCode.TooManyRequests ? 60 : null));
            var (llm, gate) = Omniscience(Service(provider));
            var jobs = People();

            await RunMinuteAsync(llm, gate, jobs, provider);
            Assert.Equal(1, provider.Count); // the first job's refusal holds the other eleven
            Assert.Contains("nvidia", llm.HeldReason);
            Assert.True(gate.ShouldPause());

            while (clock.NowMs < servesAgain) await RunMinuteAsync(llm, gate, jobs, provider);
            Assert.InRange(provider.Count, 4, atMost);
            Assert.True(jobs.Count(j => j.Sent > 0) >= 4); // the calls that tried it were different jobs'
            Assert.All(jobs, j => Assert.False(j.Done));

            for (int minute = 0; minute < 45; minute++) await RunMinuteAsync(llm, gate, jobs, provider);
            Assert.All(jobs, j => Assert.True(j.Done, j.Name));
            Assert.Null(llm.HeldReason);
            Assert.False(gate.ShouldPause());
        }

        [Fact]
        public async Task AFirstJobTooLargeForTheProvider_DoesNotKeepTheOthersWaiting()
        {
            // Only the first job is refused, whenever it asks (a per-minute token limit smaller than its request).
            var provider = new FakeProvider((body, _) => body.Contains("THE LARGE ONE") ? LlmSendingKit.RateLimited(60) : LlmSendingKit.Ok());
            var (llm, gate) = Omniscience(Service(provider));
            var large = Call("large") with { Request = LlmSendingKit.Request("omniscience-bg-large") with { Turns = new[] { new LlmTurn("user", "THE LARGE ONE") } } };
            var put = await Assert.ThrowsAsync<JobFailureException>(() => llm.CallAsync(large, CancellationToken.None));
            Assert.True(put.DeferFor > Min(5));

            var jobs = People();
            for (int minute = 0; minute < 6; minute++) await RunMinuteAsync(llm, gate, jobs, provider);
            Assert.All(jobs, j => Assert.True(j.Done, j.Name));
            Assert.All(jobs, j => Assert.Equal(1, j.Sent));
        }

        [Fact]
        public async Task ChangingTheRouteDuringAHold_SendsTheNextCallAtOnce()
        {
            var provider = new FakeProvider((body, _) => body.Contains("other-model") ? LlmSendingKit.Ok() : LlmSendingKit.RateLimited(3_600));
            var service = Service(provider);
            var (llm, gate) = Omniscience(service);
            await Assert.ThrowsAsync<JobFailureException>(() => llm.CallAsync(Call("one"), CancellationToken.None));
            Assert.True(gate.ShouldPause());

            Assert.True(service.Routing.Mutate(doc => { doc.Default.Model = "other-model"; return null; }, "test", null).Ok);
            Assert.Null(await llm.RefreshHoldAsync(TimeSpan.Zero, CancellationToken.None));
            Assert.False(gate.ShouldPause());
            Assert.True((await llm.CallAsync(Call("two"), CancellationToken.None)).Success);
            Assert.Equal(2, provider.Count);
        }

        [Fact]
        public async Task ARoutingChangeThatKeepsRouterAndModel_EndsTheHoldToo()
        {
            var provider = new FakeProvider((_, n) => n == 1 ? LlmSendingKit.RateLimited(3_600) : LlmSendingKit.Ok());
            var service = Service(provider);
            Assert.NotNull((await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-1"))).HeldFor);
            Assert.Equal(RemoteLLMFailureKind.ProviderHeld, (await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-2"))).FailureKind);

            Assert.True(service.Routing.Mutate(doc => { doc.Default.Note = "paid the bill"; return null; }, "test", null).Ok);
            Assert.True((await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-2"))).Success);
            Assert.Equal(2, provider.Count);
        }

        [Theory]
        [InlineData(false)] // lifted while the service runs
        [InlineData(true)]  // the hold went with a restart, the job's wait did not
        public async Task AJobPutBackForADay_StartsSoonAfterTheHoldEnds_AndNotBeforeTheOthers(bool restarted)
        {
            var provider = new FakeProvider((_, n) => n == 1 ? LlmSendingKit.RateLimited(24 * 3_600) : LlmSendingKit.Ok());
            var service = Service(provider);
            var (llm, _) = Omniscience(service);
            var queue = new JobQueue(stores.Intel, clock);
            long id = await queue.EnqueueAsync(new JobRequest { ModuleId = "m", Kind = "k", Lane = Lane.LlmBackground });
            long scheduled = await queue.EnqueueAsync(new JobRequest { ModuleId = "m", Kind = "k", Lane = Lane.LlmBackground, NotBeforeMs = clock.NowMs + (long)Min(600).TotalMilliseconds });
            Task<JobRecord?> Next() => queue.LeaseNextAsync(Lane.LlmBackground, "w", Min(5));

            Assert.Equal(id, (await Next())!.JobId);
            var put = await Assert.ThrowsAsync<JobFailureException>(() => llm.CallAsync(Call("one"), CancellationToken.None));
            Assert.True(put.DeferFor > TimeSpan.FromDays(1));
            await queue.DeferAsync(id, "w", put.DeferFor!.Value, put.Message);
            clock.Advance(Min(30));
            Assert.NotNull(await llm.RefreshHoldAsync(TimeSpan.Zero, CancellationToken.None));
            clock.Advance(Min(10));
            Assert.Null(await Next()); // the hold stands, and so does the wait

            service.Gates.ClearProviders();
            if (restarted) (llm, _) = Omniscience(service);
            Assert.Null(await llm.RefreshHoldAsync(TimeSpan.Zero, CancellationToken.None));
            Assert.Null(await Next()); // another job tries the provider first
            clock.Advance(OmniLlm.HeldRetry);
            Assert.Equal(id, (await Next())!.JobId);
            Assert.Null(await Next()); // a job that waits for its own time is left alone
            clock.Advance(Min(600));
            Assert.Equal(scheduled, (await Next())!.JobId);
        }

        [Fact]
        public async Task ManyCallsAtOnce_SendOneProbe_AndACancelledOneLeavesTheQuestionToTheNext()
        {
            var reached = new SemaphoreSlim(0);
            var provider = new FakeProvider(async (_, n, ct) =>
            {
                if (n == 1) return LlmSendingKit.RateLimited(60);
                if (n > 2) return LlmSendingKit.Ok();
                reached.Release();
                await Task.Delay(Timeout.Infinite, ct);
                return LlmSendingKit.Ok();
            });
            var service = Service(provider);
            Assert.NotNull((await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-0"))).HeldFor);
            clock.Advance(Min(2));

            using var stop = new CancellationTokenSource();
            var calls = Enumerable.Range(1, 12).Select(i => service.QueryAsync(LlmSendingKit.Request("omniscience-bg-" + i), stop.Token)).ToList();
            Assert.True(await reached.WaitAsync(TimeSpan.FromSeconds(10)));
            for (int i = 0; i < 2_000 && calls.Count(c => c.IsCompleted) < 11; i++) await Task.Delay(5);
            Assert.All(calls.Where(c => c.IsCompleted), c => Assert.Equal(RemoteLLMFailureKind.ProviderHeld, c.Result.FailureKind));
            Assert.Equal((11, 2), (calls.Count(c => c.IsCompleted), provider.Count));

            stop.Cancel();
            await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True((await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-next"))).Success);
            Assert.True((await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-last"))).Success);
            Assert.Equal(4, provider.Count);
        }

        // ── what is not held ──

        [Fact]
        public async Task SomeoneWaitingForAnAnswer_IsNeverHeld_AndAnAnswerToThemEndsTheHold()
        {
            var provider = new FakeProvider((_, n) => n < 3 ? LlmSendingKit.RateLimited(600) : LlmSendingKit.Ok());
            var service = Service(provider);

            // An interactive refusal opens no hold.
            var told = await service.QueryAsync(LlmSendingKit.Request("omniscience-chat", AIRouterWorkClass.Interactive));
            Assert.Equal((LlmErrorKind.RateLimited, (TimeSpan?)null), (told.ErrorKind, told.HeldFor));

            var refused = await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-1"));
            Assert.Equal((RemoteLLMFailureKind.RateLimited, Min(10), Min(10)), (refused.FailureKind!.Value, refused.RetryAfter!.Value, refused.HeldFor!.Value));
            var held = await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-2"));
            Assert.Equal((RemoteLLMFailureKind.ProviderHeld, Min(10)), (held.FailureKind!.Value, held.HeldFor!.Value));
            Assert.Equal(2, provider.Count);

            Assert.True((await service.QueryAsync(LlmSendingKit.Request("omniscience-chat", AIRouterWorkClass.Interactive))).Success);
            Assert.True((await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-2"))).Success);
            Assert.Equal(4, provider.Count);
        }

        [Fact]
        public async Task AIRoutersOwnRateLimit_OpensNoSecondHold()
        {
            var provider = new FakeProvider((_, _) => LlmSendingKit.RateLimited(3_600));
            var service = Service(provider, new LlmRoutingDocument());
            var refused = await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-air"));
            Assert.Equal(RemoteLLMFailureKind.RateLimited, refused.FailureKind);
            Assert.Null(refused.HeldFor);
            Assert.Null(await service.ProviderHoldAsync(LlmConsumerCatalog.Callers.OmniscienceV3Background, CancellationToken.None));
        }

        [Theory]
        [InlineData(HttpStatusCode.BadRequest)]
        [InlineData(HttpStatusCode.RequestEntityTooLarge)]
        [InlineData(HttpStatusCode.Unauthorized)]
        public async Task ARefusalOfOneRequest_HoldsNothing(HttpStatusCode status)
        {
            var provider = new FakeProvider((_, n) => n == 1 ? LlmSendingKit.Json("{\"error\":{\"message\":\"no\"}}", status) : LlmSendingKit.Ok());
            var service = Service(provider);
            Assert.Null((await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-1"))).HeldFor);
            Assert.True((await service.QueryAsync(LlmSendingKit.Request("omniscience-bg-2"))).Success);
        }

        [Fact]
        public async Task SwitchedOff_EveryCallIsSentAsBefore()
        {
            var provider = new FakeProvider((_, _) => LlmSendingKit.RateLimited(600));
            var (llm, gate) = Omniscience(Service(provider, switches: _ => false));
            for (int i = 0; i < 3; i++)
                Assert.Null((await Assert.ThrowsAsync<JobFailureException>(() => llm.CallAsync(Call("p" + i), CancellationToken.None))).DeferFor);
            Assert.Equal(3, provider.Count);
            Assert.False(gate.ShouldPause());
        }
    }
}
