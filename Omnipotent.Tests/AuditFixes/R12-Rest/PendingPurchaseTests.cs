using Newtonsoft.Json.Linq;
using Omnipotent.Services.CS2ArbitrageBot.CSFloat;
using Omnipotent.Services.CS2ArbitrageBot.Engine;
using Omnipotent.Tests.CS2ArbitrageBot;
using System.Net;
using static Omnipotent.Services.CS2ArbitrageBot.CS2ArbitrageBotLabs.Scanalytics;

namespace Omnipotent.Tests.AuditFixes.R12_Rest;

/// <summary>I0997: a purchase is on disk from before CSFloat is asked until its outcome is saved.</summary>
public sealed class PendingPurchaseTests : IDisposable
{
    private const string Item = "AK-47 | Redline (Field-Tested)";
    private const string Trade = "{\"trades\":[{\"id\":\"t1\",\"contract_id\":\"1\",\"state\":\"queued\"}]}";
    private const string NoTrades = "{\"trades\":[]}";
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(10);
    private static readonly TimeSpan Never = TimeSpan.FromMinutes(5);

    private readonly string directory = Path.Combine(Path.GetTempPath(), "omni-cs2-pending-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource stop = new();

    public void Dispose()
    {
        stop.Cancel();
        try { Directory.Delete(directory, true); } catch { }
    }

    private PendingPurchaseStore Store() => new(directory);
    /// <summary>For waiting: opening the record while the engine deletes it would fail one of the two.</summary>
    private bool NothingSaved() => !Directory.Exists(directory) || Directory.GetFiles(directory, "*.json").Length == 0;
    private List<PendingPurchase> Saved() => Store().Load((path, ex) => Assert.Fail($"{path}: {ex.Message}"));

    private FakeSnipeHost Host(Func<HttpResponseMessage> buy, Func<string>? trades = null, Func<string>? state = null) =>
        new(new FakeHttpHandler((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/listings/buy" => buy(),
            "/api/v1/me/trades" => FakeHttpHandler.Json(trades?.Invoke() ?? NoTrades),
            "/api/v1/listings/1" => FakeHttpHandler.Json(CS2Fixtures.Listing("1", Item, 1000, 1500, state: state?.Invoke() ?? "sold")),
            _ => FakeHttpHandler.Json("{\"message\":\"unexpected\"}", HttpStatusCode.NotFound),
        }), new FakeHttpHandler((_, _) => FakeHttpHandler.Json("{\"data\":{\"success\":false}}")))
        { PendingPurchases = Store() };

    private static HttpResponseMessage Bought() => FakeHttpHandler.Json("{\"message\":\"purchased\"}");
    private static HttpResponseMessage TimesOut() => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 25 seconds elapsing.");

    private static (CSFloatListing, OpportunityEvaluation) Deal(FakeSnipeHost host, string id = "1")
    {
        var listing = CSFloatListing.FromJson(JToken.Parse(CS2Fixtures.Listing(id, Item, 1000, 1500)));
        return (listing, OpportunityEvaluator.Evaluate(listing, null, 0.9, 0.75, host.Settings.Evaluation, DateTime.UtcNow, "test"));
    }

    private Task<bool> Buy(SnipeEngine engine, FakeSnipeHost host, string id = "1")
    {
        var (listing, evaluation) = Deal(host, id);
        return engine.TryBuyAsync(listing, evaluation, null, stop.Token);
    }

    private PendingPurchase Pending(FakeSnipeHost host, TimeSpan age)
    {
        var (listing, evaluation) = Deal(host);
        return new PendingPurchase { Listing = listing, Evaluation = evaluation, AskedUtc = DateTime.UtcNow - age };
    }


    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.True(condition());
    }

    [Fact]
    public async Task ThePurchaseIsSavedBeforeCSFloatIsAskedAndForgottenOnceRecorded()
    {
        PendingPurchase? atRequest = null;
        var host = Host(() => { atRequest = Assert.Single(Saved()); return Bought(); });

        Assert.True(await Buy(new SnipeEngine(host), host));

        Assert.Equal("1", atRequest!.Listing.Id);
        Assert.Equal(1000, atRequest.Listing.PriceCents);
        Assert.Equal(Item, atRequest.Evaluation.MarketHashName);
        Assert.Equal(ExitRoute.CSFloatRelist, atRequest.Evaluation.BestRoute);
        Assert.NotNull(atRequest.Evaluation.ExitPlan?.Best); // the plan its expected profit and track record come from
        Assert.Equal(DateTimeKind.Utc, atRequest.AskedUtc.Kind);
        Assert.Empty(Saved());
    }

    [Fact]
    public async Task ARejectedPurchaseIsForgotten()
    {
        var host = Host(() => FakeHttpHandler.Json("{\"message\":\"listing already sold\"}", HttpStatusCode.BadRequest));
        Assert.False(await Buy(new SnipeEngine(host), host));
        Assert.Contains(host.NotBought, n => n.Why.Contains("rejected"));
        Assert.Empty(Saved());
    }

    [Fact]
    public async Task NothingIsBoughtThatCannotBeSavedFirst()
    {
        var host = Host(Bought);
        File.WriteAllText(directory, "a file where the folder should be");
        try
        {
            Assert.False(await Buy(new SnipeEngine(host), host));
            Assert.Contains(host.NotBought, n => n.Why.Contains("could not be saved"));
            Assert.Empty(host.Purchased);
            Assert.Equal(100_000, host.BalanceCents);
        }
        finally { File.Delete(directory); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APurchaseCutOffByAStopIsSettledAtTheNextStart(bool wentThrough)
    {
        var first = Host(() => { stop.Cancel(); throw new OperationCanceledException(); });
        var (listing, evaluation) = Deal(first);
        Assert.False(await new SnipeEngine(first).TryBuyAsync(listing, evaluation, null, stop.Token));
        Assert.Single(Saved());
        Assert.Empty(first.Purchased);

        using var second = new CancellationTokenSource();
        var host = Host(Bought, () => wentThrough ? Trade : NoTrades, () => "listed");
        var engine = new SnipeEngine(host) { UnknownPurchaseChecks = new[] { Soon, Soon } };
        engine.ResumePendingPurchases(Saved(), second.Token);

        await Eventually(() => NothingSaved());
        Assert.Equal(wentThrough ? 1 : 0, host.Purchased.Count);
        Assert.Equal(wentThrough ? 0 : 1, host.NotBought.Count);
        await Eventually(() => !engine.HasUnansweredPurchases);
    }

    [Fact]
    public async Task APurchaseTakenUpAtStartCountsAgainstTheLimitsAndIsNotAskedForAgain()
    {
        var host = Host(Bought);
        host.Settings.MaxUnitsPerItem = 1;
        var engine = new SnipeEngine(host) { UnknownPurchaseChecks = new[] { Never } };
        engine.ResumePendingPurchases(new[] { Pending(host, TimeSpan.FromHours(1)) }, stop.Token);

        Assert.True(engine.HasUnansweredPurchases);
        Assert.False(await Buy(engine, host));
        Assert.False(await Buy(engine, host, "2"));
        Assert.Contains(host.NotBought, n => n.Listing.Id == "2" && n.Why.Contains("already holding"));
        Assert.Empty(host.Purchased);
    }

    [Theory]
    [InlineData(0, true)]    // recorded just after it was asked for, then the process died
    [InlineData(-600, false)] // an earlier purchase of the same contract, cancelled since
    public void OnlyAPositionRecordedSinceTheRequestSettlesIt(int recordedMinutesLater, bool settled)
    {
        var host = Host(Bought);
        var pending = Pending(host, TimeSpan.FromMinutes(30));
        Store().Save(pending);
        host.Analytics.AllPurchasedListingsInHistory.Add(new PurchasedListing
        {
            CSFloatListingID = "1", ItemMarketHashName = Item, TimeOfPurchase = pending.AskedUtc.AddMinutes(recordedMinutesLater).ToLocalTime(),
        });
        var engine = new SnipeEngine(host) { UnknownPurchaseChecks = new[] { Never } };
        engine.ResumePendingPurchases(Saved(), stop.Token);

        Assert.Equal(!settled, engine.HasUnansweredPurchases);
        Assert.Equal(settled ? 0 : 1, Saved().Count);
    }

    [Fact]
    public async Task AnOlderTradeForTheSameContractIsNotProofOfThePurchase()
    {
        string old = "{\"trades\":[{\"id\":\"t0\",\"contract_id\":\"1\",\"state\":\"cancelled\",\"created_at\":\"" + DateTime.UtcNow.AddDays(-2).ToString("o") + "\"}]}";
        var host = Host(TimesOut, () => old, () => "listed");
        var engine = new SnipeEngine(host) { UnknownPurchaseChecks = new[] { Soon, Soon } };
        Assert.False(await Buy(engine, host));
        await Eventually(() => host.NotBought.Count == 1);
        Assert.Empty(host.Purchased);
        Assert.Empty(Saved());
    }

    [Fact]
    public async Task TheTradeMonitorsPollSettlesAnUnansweredPurchase()
    {
        var host = Host(TimesOut, () => Trade);
        var engine = new SnipeEngine(host) { UnknownPurchaseChecks = new[] { Never } };
        Assert.False(await Buy(engine, host));

        engine.NoteTrades(new[] { JObject.Parse("{\"contract_id\":\"9\"}") });
        await Task.Delay(100);
        Assert.Empty(host.Purchased);
        engine.NoteTrades(JObject.Parse(Trade)["trades"]!.OfType<JObject>().ToList());
        await Eventually(() => host.Purchased.Count == 1 && NothingSaved());
    }

    [Fact]
    public async Task APurchaseKlivesAskedForIsSettledWhenItsOutcomeIsUnknown()
    {
        string trades = NoTrades;
        var host = Host(TimesOut, () => Volatile.Read(ref trades));
        host.BalanceCents = 1000;
        var engine = new SnipeEngine(host) { UnknownPurchaseChecks = Enumerable.Repeat(TimeSpan.FromMilliseconds(20), 500).ToArray() };
        var (listing, evaluation) = Deal(host);

        var unknown = await Assert.ThrowsAsync<TimeoutException>(() => engine.BuyOnRequestAsync(listing, evaluation, null, stop.Token));
        Assert.Contains("may have gone through", unknown.Message);
        Assert.Single(Saved());
        var again = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.BuyOnRequestAsync(listing, evaluation, null, stop.Token));
        Assert.Contains("still being checked", again.Message);

        Volatile.Write(ref trades, Trade);
        await Eventually(() => host.Purchased.Count == 1 && NothingSaved());
    }

    [Fact]
    public async Task APurchaseKlivesAskedForIsRecordedOrReportedAsRejected()
    {
        bool sold = false;
        var host = Host(() => sold ? FakeHttpHandler.Json("{\"message\":\"already sold\"}", HttpStatusCode.BadRequest) : Bought());
        var engine = new SnipeEngine(host);
        var (listing, evaluation) = Deal(host);

        await engine.BuyOnRequestAsync(listing, evaluation, null, stop.Token);
        Assert.Single(host.Purchased);
        Assert.Equal(99_000, host.BalanceCents);

        sold = true;
        var rejected = await Assert.ThrowsAsync<Exception>(() => engine.BuyOnRequestAsync(listing, evaluation, null, stop.Token));
        Assert.Contains("already sold", rejected.Message);
        Assert.Single(host.Purchased);
        Assert.Empty(Saved());
    }

    [Fact]
    public async Task AConfirmedPurchaseThatCannotBeRecordedKeepsItsRecordAndIsTriedAgain()
    {
        var fake = Host(Bought);
        var host = System.Reflection.DispatchProxy.Create<ISnipeHost, P027_CS2ArbitrageBot.CS2AuditFixTests.FailingRecorder>();
        var recorder = (P027_CS2ArbitrageBot.CS2AuditFixTests.FailingRecorder)(object)host;
        recorder.Host = fake;
        recorder.Failures = 1;
        var engine = new SnipeEngine(host) { UnknownPurchaseChecks = new[] { TimeSpan.FromMilliseconds(300) } };

        Assert.True(await Buy(engine, fake));
        Assert.Single(Saved());
        await Eventually(() => fake.Purchased.Count == 1 && NothingSaved());
        Assert.Equal(99_000, fake.BalanceCents);
    }

    [Fact]
    public void AnUnreadableRecordIsReportedAndKept()
    {
        Directory.CreateDirectory(directory);
        string bad = Path.Combine(directory, "7.json");
        File.WriteAllText(bad, "{ \"Listing\":");
        var host = Host(Bought);
        Store().Save(Pending(host, TimeSpan.Zero));

        var unreadable = new List<string>();
        Assert.Equal("1", Assert.Single(Store().Load((path, _) => unreadable.Add(path))).Listing.Id);
        Assert.Equal(new[] { bad }, unreadable);
        Assert.True(File.Exists(bad));
    }
}
