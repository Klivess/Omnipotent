using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniDefence;
using Omnipotent.Services.OmniDefence.Fingerprint;
using Omnipotent.Tests.OmniDefence;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using DefenceService = Omnipotent.Services.OmniDefence.OmniDefence;
using Gate = Omnipotent.Services.OmniDefence.IpThreatTracker.GateDecision;
using Status = Omnipotent.Services.OmniDefence.IpThreatTracker.IpStatus;

namespace Omnipotent.Tests.AuditFixes.P077OmniDefence;

/// <summary>Audit package P077: what an IP can forge, how long it is remembered, and lookups that fail.</summary>
public sealed class OmniDefenceFingerprintAuditTests : IDisposable
{
    private const long Day = 86_400;
    private readonly string dir = Path.Combine(Path.GetTempPath(), "omnidefence-p077-" + Guid.NewGuid().ToString("N"));
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public OmniDefenceFingerprintAuditTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private async Task<(OmniDefenceStore Store, IpThreatTracker Tracker)> NewAsync(params IpRecord[] stored)
    {
        var store = new OmniDefenceStore(Path.Combine(dir, "od.db"));
        await store.InitializeAsync();
        if (stored.Length > 0) await store.UpsertIpRecordsAsync(stored);
        var tracker = new IpThreatTracker(store);
        await tracker.LoadAsync();
        return (store, tracker);
    }

    private static IpRecord Rec(string ip, long lastSeen, string status = "Normal", double score = 0) =>
        new() { Ip = ip, FirstSeen = lastSeen, LastSeen = lastSeen, Status = status, ThreatScore = score, TotalRequests = 1 };

    private static IpRecord Linked(string ip, int rank, long seen, double score = 0)
    {
        var rec = Rec(ip, seen, score: score);
        rec.AssociatedProfileId = "profile-" + rank;
        rec.AssociatedProfileRank = rank;
        rec.AssociatedProfileLastSeenUtc = seen;
        return rec;
    }

    // ── I0947 ──

    [Fact]
    public async Task ForgedHumanBeacon_DelaysTheAutoBlock_ButDoesNotPreventIt()
    {
        var (_, tracker) = await NewAsync();
        const string ip = "198.51.100.7";
        var fp = FingerprintTestKit.Fold(new[] { FingerprintTestKit.Browser(ip, 1_780_000_000_000) });
        var forged = JObject.Parse("{env:{webgl:{renderer:'ANGLE'},screen:{w:1920,h:1080},languages:['en']},input:{pointer:500,entropy:3}}");
        BeaconAnalyzer.Merge(fp, BeaconAnalyzer.Analyze(forged, FingerprintTestKit.ChromeUa, null)!, 1);
        Assert.Equal(IpClass.Human, IpClassifier.Classify(fp, null, null).Class);

        var rec = tracker.GetOrCreate(ip);
        rec.Classification = nameof(IpClass.Human);
        int blockedAfter = 0;
        for (int i = 1; i <= 200 && blockedAfter == 0; i++)
        {
            tracker.RecordOutcome(ip, RequestOutcome.UnauthRoute); // +5
            if (rec.Status == nameof(Status.Blocked)) blockedAfter = i;
        }
        Assert.Equal(80, blockedAfter); // 400, twice the mark of 200
    }

    [Fact]
    public async Task HumanLeniency_NeverPutsTheMarkOutOfReach()
    {
        var (_, tracker) = await NewAsync();
        tracker.AutoBlockScore = 900;
        var rec = tracker.GetOrCreate("198.51.100.8");
        rec.Classification = nameof(IpClass.Human);
        for (int i = 0; i < 25; i++) tracker.RecordOutcome(rec.Ip, RequestOutcome.HoneypotHit);
        Assert.Equal(nameof(Status.Blocked), rec.Status);
    }

    // ── I0954 ──

    [Fact]
    public async Task KlivesLink_LapsesAfterAWeek()
    {
        var recent = Linked("203.0.113.1", 5, Now - 6 * Day);
        var lapsed = Linked("203.0.113.2", 5, Now - 8 * Day);
        recent.Status = lapsed.Status = nameof(Status.Blocked);
        var (store, tracker) = await NewAsync(recent, lapsed);
        var defence = new DefenceService();
        defence.UseStoreForTests(store, tracker);

        Assert.True(tracker.IsLinkedToKlives(recent.Ip));
        Assert.Equal(Gate.Allow, defence.EvaluateRequestGate(recent.Ip, "/ping"));
        Assert.False(tracker.IsLinkedToKlives(lapsed.Ip));
        Assert.Equal(Gate.Block, defence.EvaluateRequestGate(lapsed.Ip, "/ping"));

        var file = OmniDefenceGateSnapshot.Parse(OmniDefenceGateSnapshot.Build(tracker.All(), new Dictionary<string, string>()), out _)!;
        Assert.Equal(5, file.Ips.Single(e => e.Ip == recent.Ip).Rank);
        Assert.Null(file.Ips.Single(e => e.Ip == lapsed.Ip).Rank);
    }

    [Fact]
    public async Task LapsedLink_StartsFromZero_ThenEscalatesLikeAnyOther()
    {
        // 900 points built up while the link exempted the IP; and one that also had anonymous traffic since.
        var untouched = Linked("203.0.113.3", 5, Now - 30 * Day, score: 900);
        var usedSince = Linked("203.0.113.4", 2, Now - 30 * Day, score: 900);
        usedSince.LastSeen = Now - 60;
        var (_, tracker) = await NewAsync(untouched, usedSince);

        foreach (string ip in new[] { untouched.Ip, usedSince.Ip })
        {
            var rec = tracker.RecordOutcome(ip, RequestOutcome.UnauthRoute);
            Assert.Equal(nameof(Status.Normal), rec.Status);
            Assert.Equal(5, rec.ThreatScore);
            for (int i = 0; i < 39; i++) tracker.RecordOutcome(ip, RequestOutcome.UnauthRoute);
            Assert.Equal(nameof(Status.Blocked), rec.Status);
        }
    }

    [Fact]
    public async Task ScoreEarnedAfterTheLapse_BlocksOnceTheClassIsNoLongerHuman()
    {
        var (store, tracker) = await NewAsync(Linked("203.0.113.20", 5, Now - 30 * Day, score: 900));
        var rec = tracker.Get("203.0.113.20")!;
        rec.Classification = nameof(IpClass.Human);
        for (int i = 0; i < 50; i++) tracker.RecordOutcome(rec.Ip, RequestOutcome.UnauthRoute);
        Assert.Equal((250.0, nameof(Status.Watch)), (rec.ThreatScore, rec.Status));

        // Neither a restart nor a class change wipes it.
        await tracker.PersistAllDirtyAsync();
        var restarted = new IpThreatTracker(store);
        await restarted.LoadAsync();
        rec = restarted.Get("203.0.113.20")!;
        Assert.Equal(250, rec.ThreatScore);
        rec.Classification = nameof(IpClass.Scraper);
        restarted.RecordOutcome(rec.Ip, RequestOutcome.UnauthRoute);
        Assert.Equal((255.0, nameof(Status.Blocked)), (rec.ThreatScore, rec.Status));
    }

    [Fact]
    public async Task ScoreEarnedAfterTheLapse_SurvivesALowerBlockMark()
    {
        var (_, tracker) = await NewAsync(Linked("203.0.113.21", 2, Now - 30 * Day));
        for (int i = 0; i < 20; i++) tracker.RecordOutcome("203.0.113.21", RequestOutcome.UnauthRoute);
        tracker.AutoBlockScore = 80;
        Assert.Equal(nameof(Status.Blocked), tracker.ApplyClassDelta("203.0.113.21", 25)!.Status);
    }

    [Fact]
    public async Task ClassChange_BeforeAnyRequestSinceTheLapse_AddsNothing()
    {
        var (_, tracker) = await NewAsync(Linked("203.0.113.22", 5, Now - 30 * Day, score: 900));
        Assert.Equal(0, tracker.ApplyClassDelta("203.0.113.22", 40)!.ThreatScore);
        Assert.Equal(5, tracker.RecordOutcome("203.0.113.22", RequestOutcome.UnauthRoute).ThreatScore);
    }

    [Fact]
    public async Task ScoresFromBeforeLinksLapsed_AreDroppedOnce_AndOnlyThose()
    {
        IpRecord Used(string ip, long linkSeen, string status = "Normal")
        {
            var r = Linked(ip, 5, linkSeen, score: 900);
            r.LastSeen = Now - 60;
            r.Status = status;
            return r;
        }
        var unlinked = Rec("203.0.113.33", Now - 60, score: 150);
        var (store, tracker) = await NewAsync(Used("203.0.113.30", Now - 30 * Day), Used("203.0.113.31", Now - Day),
            Used("203.0.113.32", Now - 30 * Day, nameof(Status.Blocked)), unlinked);
        Assert.Equal(new[] { 0.0, 900, 900, 150 }, new[] { 30, 31, 32, 33 }.Select(i => tracker.Get("203.0.113." + i)!.ThreatScore));
        Assert.Equal(0, (await store.LoadAllIpRecordsMeasuredAsync()).Records.Single(r => r.Ip == "203.0.113.30").ThreatScore);

        // From the second start on, such a row was earned after the lapse; a leftover full IPv6 row still was not.
        await store.UpsertIpRecordsAsync(new[] { Used("203.0.113.34", Now - 30 * Day), Used("2001:db8:7:8::1", Now - 30 * Day) });
        var restarted = new IpThreatTracker(store);
        await restarted.LoadAsync();
        Assert.Equal(900, restarted.Get("203.0.113.34")!.ThreatScore);
        Assert.Equal(0, restarted.Get("2001:db8:7:8::")!.ThreatScore);
    }

    [Fact]
    public async Task CurrentLink_IsStillExempt()
    {
        var (_, tracker) = await NewAsync(Linked("203.0.113.5", 2, Now - Day));
        for (int i = 0; i < 60; i++) tracker.RecordOutcome("203.0.113.5", RequestOutcome.UnauthRoute);
        Assert.Equal(nameof(Status.Normal), tracker.Get("203.0.113.5")!.Status);
    }

    [Fact]
    public void OwnerClass_EndsOnceKlivesHasNotBeenSeenForAWeek()
    {
        const long t0 = 1_780_000_000_000;
        var klives = FingerprintTestKit.Browser("203.0.113.6", t0);
        klives.ProfileId = "klives";
        klives.ProfileRank = 5;
        var fp = FingerprintTestKit.Fold(new[] { klives, FingerprintTestKit.Browser("203.0.113.6", t0 + 6 * Day * 1000) });
        Assert.Equal(IpClass.Owner, IpClassifier.Classify(fp, null, null).Class);
        FingerprintFolder.Fold(fp, FingerprintTestKit.Browser("203.0.113.6", t0 + 8 * Day * 1000), _ => false, null);
        Assert.NotEqual(IpClass.Owner, IpClassifier.Classify(fp, null, null).Class);
        // The link on the IP record still decides while it is current.
        Assert.Equal(IpClass.Owner, IpClassifier.Classify(fp, null, 5).Class);
    }

    // ── I0952 ──

    [Theory]
    [InlineData("\"Samsung Internet\";v=\"25.0\", \"Chromium\";v=\"121\", \"Not A(Brand\";v=\"99\"", 0)]
    [InlineData("\"Samsung Internet\";v=\"25\", \"Chromium\";v=\"121\"", 0)]
    [InlineData("\"Google Chrome\";v=\"128\", \"Chromium\";v=\"128\"", 1)]
    [InlineData("\"Samsung Internet\";v=\"250.0\", \"Chromium\";v=\"121\"", 1)]
    public void SamsungInternet_IsJudgedByItsOwnBrandVersion(string hints, int mismatches)
    {
        var s = FingerprintTestKit.Browser("203.0.113.9", 1_780_000_000_000);
        s.UserAgent = "Mozilla/5.0 (Linux; Android 14; SAMSUNG SM-S918B) AppleWebKit/537.36 (KHTML, like Gecko) SamsungBrowser/25.0 Chrome/121.0.0.0 Mobile Safari/537.36";
        s.SecChUa = hints;
        Assert.Equal(mismatches, FingerprintTestKit.Fold(new[] { s }).SecChUaMismatch);
    }

    [Fact]
    public async Task StoredSamsungMismatches_AreClearedOnLoad_OthersAreKept()
    {
        var (store, _) = await NewAsync();
        await store.UpsertFingerprintsAsync(new[]
        {
            new OmniDefenceStore.FingerprintRow { Ip = "203.0.113.10", Json = "{\"SecChUaMismatch\":9,\"UaFamilies\":{\"Samsung 25\":9}}" },
            new OmniDefenceStore.FingerprintRow { Ip = "203.0.113.11", Json = "{\"SecChUaMismatch\":9,\"UaFamilies\":{\"Chrome 128\":9}}" },
        });
        var engine = new FingerprintEngine(store);
        await engine.LoadAsync();
        Assert.Equal(0, engine.Get("203.0.113.10")!.SecChUaMismatch);
        Assert.Equal(9, engine.Get("203.0.113.11")!.SecChUaMismatch);
    }

    // ── I0951, I0965 ──

    private static readonly IPAddress CrawlerIp = IPAddress.Parse("77.88.5.10");
    private static IpFingerprint ClaimsYandex() => new() { Ip = CrawlerIp.ToString(), ClaimedCrawler = "YandexBot" };

    [Theory]
    [InlineData(true, SocketError.TryAgain)]
    [InlineData(false, SocketError.TryAgain)]
    public async Task UnansweredDns_IsNotCached_AndDoesNotCallTheCrawlerAFake(bool ptrFails, SocketError error)
    {
        var intel = new IpIntelService(null, null)
        {
            ReverseLookup = _ => ptrFails ? throw new SocketException((int)error) : Task.FromResult<string?>("spider-77-88-5-10.yandex.com"),
            ForwardLookup = _ => throw new SocketException((int)error),
        };
        Assert.False(await intel.LookupRdnsAsync(CrawlerIp.ToString(), CrawlerIp));
        Assert.Null(intel.GetRdns(CrawlerIp.ToString()));
        Assert.False(intel.Compose(CrawlerIp.ToString(), null, ClaimsYandex()).CrawlerVerificationFailed);

        // The next try gets its answer.
        intel.ReverseLookup = _ => Task.FromResult<string?>("spider-77-88-5-10.yandex.com");
        intel.ForwardLookup = _ => Task.FromResult(new[] { CrawlerIp });
        Assert.True(await intel.LookupRdnsAsync(CrawlerIp.ToString(), CrawlerIp));
        Assert.Equal("YandexBot", intel.Compose(CrawlerIp.ToString(), null, ClaimsYandex()).VerifiedCrawler);
    }

    [Fact]
    public async Task DnsTimeout_IsNoAnswer()
    {
        var intel = new IpIntelService(null, null) { ReverseLookup = _ => new TaskCompletionSource<string?>().Task };
        Assert.False(await intel.LookupRdnsAsync(CrawlerIp.ToString(), CrawlerIp));
        Assert.Null(intel.GetRdns(CrawlerIp.ToString()));
    }

    [Fact]
    public async Task NoSuchName_IsAnAnswer_AndTheClaimFails()
    {
        var intel = new IpIntelService(null, null) { ReverseLookup = _ => throw new SocketException((int)SocketError.HostNotFound) };
        Assert.True(await intel.LookupRdnsAsync(CrawlerIp.ToString(), CrawlerIp));
        Assert.True(intel.Compose(CrawlerIp.ToString(), null, ClaimsYandex()).CrawlerVerificationFailed);
    }

    [Fact]
    public async Task ANameThatProvesNothing_IsSettled_EvenWhenItsServerNeverAnswers()
    {
        var intel = new IpIntelService(null, null)
        {
            ReverseLookup = _ => Task.FromResult<string?>("vps.attacker.example"),
            ForwardLookup = _ => throw new SocketException((int)SocketError.TryAgain),
        };
        Assert.True(await intel.LookupRdnsAsync(CrawlerIp.ToString(), CrawlerIp));
        Assert.True(intel.Compose(CrawlerIp.ToString(), null, ClaimsYandex()).CrawlerVerificationFailed);
    }

    [Fact]
    public async Task StoredResults_ThatMayHaveBeenTimeouts_AreAskedAgain()
    {
        var (store, _) = await NewAsync();
        await store.UpsertIntelAsync("77.88.5.10", "rdns", Now, "{\"Host\":null,\"ForwardConfirmed\":false,\"FetchedUtc\":" + Now + "}");
        await store.UpsertIntelAsync("77.88.5.11", "rdns", Now, "{\"Host\":\"a.yandex.com\",\"ForwardConfirmed\":true,\"FetchedUtc\":" + Now + "}");
        await store.UpsertIntelAsync("77.88.5.12", "rdns", Now, "{\"Host\":null,\"Answered\":true,\"FetchedUtc\":" + Now + "}");
        var intel = new IpIntelService(store, null);
        await intel.LoadAsync();
        Assert.Null(intel.GetRdns("77.88.5.10"));
        Assert.NotNull(intel.GetRdns("77.88.5.11"));
        Assert.NotNull(intel.GetRdns("77.88.5.12"));
    }

    [Theory]
    [InlineData(false, IpClass.VulnScanner)]
    [InlineData(true, IpClass.ResearchScanner)]
    public async Task ResearchScannerName_CountsOnlyWhenForwardConfirmed(bool confirmed, IpClass expected)
    {
        var ip = IPAddress.Parse("198.51.100.90");
        var intel = new IpIntelService(null, null)
        {
            ReverseLookup = _ => Task.FromResult<string?>("census1.shodan.io"),
            ForwardLookup = _ => Task.FromResult(new[] { confirmed ? ip : IPAddress.Parse("198.51.100.91") }),
        };
        await intel.LookupRdnsAsync(ip.ToString(), ip);
        var fp = new IpFingerprint { Ip = ip.ToString(), Requests = 5, ProbeHits = 5 };
        // The record's own copy of the name is no proof either.
        var record = new IpRecord { Ip = ip.ToString(), ReverseDns = "census1.shodan.io" };
        Assert.Equal(expected, IpClassifier.Classify(fp, intel.Compose(ip.ToString(), record, fp), null).Class);
    }

    // ── I0950, I0968 ──

    [Fact]
    public async Task FeedLoop_CarriesOnAfterADownloadTimesOut_AndStopsWhenCancelled()
    {
        using var cts = new CancellationTokenSource();
        var refreshed = new TaskCompletionSource();
        var logged = new List<string>();
        string slow = IpIntelService.DatacenterFeeds[0].Url;
        var intel = new IpIntelService(null, null)
        {
            Log = logged.Add,
            FetchFeed = (url, _) => url == slow
                ? throw new TaskCanceledException("The request was canceled", new TimeoutException("too slow"))
                : Task.FromResult(url == IpIntelService.TorFeed.Url ? "198.51.100.200" : "203.0.113.0/24"),
            FeedsUpdated = _ => refreshed.TrySetResult(),
        };
        var loop = intel.RunFeedLoopAsync(cts.Token);
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, intel.TorExits); // the last feed of the pass, after the one that timed out
        Assert.Contains(logged, l => l.Contains(IpIntelService.DatacenterFeeds[0].Name) && l.Contains("too slow"));
        Assert.False(loop.IsCompleted);
        cts.Cancel();
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // ── I0953 ──

    [Fact]
    public async Task ClassPenalty_IsTakenOncePerClass_AcrossARestart()
    {
        var (store, _) = await NewAsync();
        var engine = new FingerprintEngine(store);
        engine.Offer(FingerprintTestKit.Script("198.51.100.40", 1_780_000_000_000));
        engine.Pump();
        Assert.True(engine.TakeClassPenalty("198.51.100.40", IpClass.Scraper));
        Assert.False(engine.TakeClassPenalty("198.51.100.40", IpClass.Scraper));
        Assert.True(engine.TakeClassPenalty("198.51.100.40", IpClass.VulnScanner));
        await engine.FlushForTestAsync();

        var restarted = new FingerprintEngine(store);
        await restarted.LoadAsync();
        Assert.False(restarted.TakeClassPenalty("198.51.100.40", IpClass.Scraper));
        Assert.True(restarted.TakeClassPenalty("198.51.100.40", IpClass.HeadlessAutomation));
    }

    // ── I0948 ──

    [Theory]
    [InlineData("198.51.100.1", "198.51.100.1")]
    [InlineData("::ffff:198.51.100.1", "198.51.100.1")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::")]
    [InlineData("2001:db8:1:2::", "2001:db8:1:2::")]
    [InlineData("::1", "::1")]
    [InlineData("fe80::1%4", "fe80::1%4")]
    [InlineData("fd00::1:2", "fd00::1:2")]
    [InlineData("not an address: at all", "not an address: at all")]
    public void NetworkKey_GroupsOnlyPublicIPv6(string ip, string key) => Assert.Equal(key, IpThreatTracker.NetworkKey(ip));

    [Fact]
    public async Task RotatingWithinAnIPv6Network_IsOneOffender()
    {
        var (_, tracker) = await NewAsync();
        int failures = 0;
        for (int i = 1; i <= 20; i++)
        {
            tracker.RecordOutcome($"2001:db8:1:2::{i:x}", RequestOutcome.InvalidPassword);
            failures = tracker.RecordAuthFailureAndCount($"2001:db8:1:2::{i:x}", TimeSpan.FromMinutes(10));
        }
        Assert.Equal(20, failures);
        Assert.Equal("2001:db8:1:2::", Assert.Single(tracker.All()).Ip);
        Assert.Equal(Gate.Block, tracker.Evaluate("2001:db8:1:2:ffff::9"));
        Assert.Equal(Gate.Allow, tracker.Evaluate("2001:db8:1:3::9"));

        var engine = new FingerprintEngine(null) { GetRecord = tracker.Get };
        for (int i = 1; i <= 5; i++) engine.Offer(FingerprintTestKit.Script($"2001:db8:1:2::{i:x}", 1_780_000_000_000 + i * 5000));
        engine.Pump();
        Assert.Equal(1, engine.Count);
        var fp = engine.Get("2001:db8:1:2::77")!;
        Assert.Equal(5, fp.Requests);
        Assert.Equal("2001:db8:1:2::5", fp.LastAddress);
    }

    [Fact]
    public void NetworkFilter_MatchesExactlyTheAddressesOfTheSameNetwork()
    {
        // Few values and many zeros, so every way "::" can shorten an address comes up.
        var random = new Random(7);
        var addresses = new HashSet<string> { "198.51.100.1", "fe80::1", "fd00::1", "::1" };
        while (addresses.Count < 4000)
        {
            var bytes = new byte[16];
            bytes[0] = 0x20;
            bytes[1] = 1;
            for (int g = 1; g < 8; g++) bytes[g * 2 + 1] = (byte)(random.Next(2) == 0 ? 0 : random.Next(1, g < 4 ? 3 : 20));
            addresses.Add(new IPAddress(bytes).ToString());
        }
        using var conn = new SqliteConnection("Data Source=:memory:");
        conn.Open();
        using (var fill = conn.CreateCommand())
        {
            fill.CommandText = "CREATE TABLE t (ip TEXT); INSERT INTO t SELECT value FROM json_each($all)";
            fill.Parameters.AddWithValue("$all", Newtonsoft.Json.JsonConvert.SerializeObject(addresses));
            fill.ExecuteNonQuery();
        }
        var networks = addresses.Where(a => a.StartsWith("2001")).GroupBy(IpThreatTracker.NetworkKey).ToList();
        Assert.Equal(27, networks.Count);
        foreach (var network in networks)
        {
            foreach (string opened in new[] { network.Key, network.First() })
            {
                using var cmd = conn.CreateCommand();
                var p = new Dictionary<string, object?>();
                cmd.CommandText = "SELECT ip FROM t WHERE " + IpThreatTracker.NetworkFilterSql(opened, p);
                foreach (var kv in p) cmd.Parameters.AddWithValue(kv.Key, kv.Value);
                var found = new List<string>();
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) found.Add(reader.GetString(0));
                Assert.Equal(network.Order(StringComparer.Ordinal), found.Order(StringComparer.Ordinal));
            }
        }
        foreach (string? other in new[] { "198.51.100.1", "::ffff:198.51.100.1", "fe80::1", "fd00::1", "::1", "2001:db8", "x", "", null })
        {
            Assert.Null(IpThreatTracker.NetworkFilterSql(other, new Dictionary<string, object?>()));
        }
    }

    [Fact]
    public async Task ANetworksRows_AreFoundByItsKey_FromTheIndex()
    {
        var (store, _) = await NewAsync();
        const string key = "2001:db8:1::"; // the fourth group is 0
        string[] inside = { "2001:db8:1::5", "2001:db8:1:0:a:b:c:d", key };
        foreach (string ip in inside.Append("2001:db8:1:1::5"))
        {
            await store.InsertRequestAsync(new RequestRow { UtcTimestamp = Now, Ip = ip, Method = "GET", Route = "/x" });
            await store.InsertAuthEventAsync(new AuthEventRow { UtcTimestamp = Now, Ip = ip, Type = "Login" });
            await store.InsertIpEventAsync(new IpEventRow { UtcTimestamp = Now, Ip = ip, Kind = "Block" });
            await store.UpsertDeviceAsync("device", ip, Now, null);
        }
        static IEnumerable<string?> Ips(List<Dictionary<string, object?>> rows) => rows.Select(r => r["ip"] as string).Order(StringComparer.Ordinal);
        var expected = inside.Order(StringComparer.Ordinal);

        var p = new Dictionary<string, object?>();
        string filter = IpThreatTracker.NetworkFilterSql(key, p)!;
        foreach (string table in new[] { "requests", "auth_events" })
        {
            string sql = $"SELECT * FROM {table} WHERE {filter} ORDER BY utc_ts DESC LIMIT 200";
            Assert.Equal(expected, Ips(await store.QueryAsync(sql, p)));
            var plan = (await store.QueryAsync("EXPLAIN QUERY PLAN " + sql, p)).Select(r => (string)r["detail"]!).ToList();
            Assert.DoesNotContain(plan, d => d.StartsWith("SCAN"));
        }

        // Opened by the key or by an address from a request row, the network's events and devices show.
        foreach (string opened in new[] { key, "2001:db8:1::5" })
        {
            var (sql, ep) = OmniDefenceRoutes.BuildEventsQuery(new System.Collections.Specialized.NameValueCollection { ["ip"] = opened });
            Assert.Equal(expected, Ips(await store.QueryAsync(sql, ep)));
            Assert.Equal(expected, Ips(await OmniDefenceRoutes.DevicesForNetworkAsync(store, opened)));
        }
    }

    [Fact]
    public async Task OldIPv6Rows_FoldIntoTheirNetwork_KeepingTheBlock()
    {
        var blocked = Rec("2001:db8:5:6::1", Now - 500, nameof(Status.Blocked), 250);
        blocked.LastBlockReason = "manual";
        var (store, tracker) = await NewAsync(blocked, Rec("2001:db8:5:6::2", Now - 100, score: 3));
        var rec = Assert.Single(tracker.All());
        Assert.Equal(("2001:db8:5:6::", nameof(Status.Blocked), "manual", 250.0), (rec.Ip, rec.Status, rec.LastBlockReason, rec.ThreatScore));

        await tracker.EvictIdleAsync(90);
        Assert.Equal(new[] { "2001:db8:5:6::" }, (await store.LoadAllIpRecordsMeasuredAsync()).Records.Select(r => r.Ip));
    }

    [Fact]
    public async Task IdleSweep_DropsOnlyRecordsNothingHangsOn()
    {
        long old = Now - 100 * Day;
        var noted = Rec("10.1.0.3", old);
        noted.Notes = "the printer";
        var (store, tracker) = await NewAsync(
            Rec("10.1.0.1", old), Rec("10.1.0.2", Now - 80 * Day), noted, Linked("10.1.0.4", 1, old),
            Rec("10.1.0.5", old, nameof(Status.Blocked)), Rec("10.1.0.6", old, nameof(Status.Watch), 60),
            Rec("10.1.0.7", old, score: 55), Rec("10.1.0.8", old), Rec("10.1.0.9", old));
        await store.UpsertFingerprintsAsync(new[] { new OmniDefenceStore.FingerprintRow { Ip = "10.1.0.1" }, new OmniDefenceStore.FingerprintRow { Ip = "10.1.0.8", Json = "{\"ManualClass\":\"Human\"}" } });
        tracker.RecordOutcome("10.1.0.9", RequestOutcome.Success); // came back

        Assert.Empty(await tracker.EvictIdleAsync(0)); // 0 keeps them
        var dropped = await tracker.EvictIdleAsync(90, keep: ip => ip == "10.1.0.8");

        Assert.Equal(new[] { "10.1.0.1" }, dropped);
        Assert.Null(tracker.Get("10.1.0.1"));
        var left = (await store.LoadAllIpRecordsMeasuredAsync()).Records.Select(r => r.Ip).ToList();
        Assert.Equal(8, left.Count);
        Assert.DoesNotContain("10.1.0.1", left);
        Assert.Equal(new[] { "10.1.0.8" }, (await store.LoadFingerprintsAsync()).Select(f => f.Ip));
    }

    [Fact]
    public async Task OverTheCap_TheLongestIdleGoFirst_AndBlocksStay()
    {
        var (_, tracker) = await NewAsync(
            Rec("10.2.0.1", Now - 50, nameof(Status.Blocked)), Rec("10.2.0.2", Now - 40, nameof(Status.Watch), 60),
            Rec("10.2.0.3", Now - 30), Rec("10.2.0.4", Now - 20), Rec("10.2.0.5", Now - 10));
        Assert.Equal(new[] { "10.2.0.3", "10.2.0.4" }, await tracker.EvictIdleAsync(90, maxRecords: 3));
        Assert.Equal(new[] { "10.2.0.5", "10.2.0.2" }, await tracker.EvictIdleAsync(90, maxRecords: 0));
        Assert.Equal("10.2.0.1", Assert.Single(tracker.All()).Ip);
    }

    [Fact]
    public async Task ARecordChangedJustAfterItWasDropped_IsPutBack()
    {
        var (_, tracker) = await NewAsync(Rec("10.3.0.1", Now - 100 * Day));
        var rec = tracker.GetOrCreate("10.3.0.1"); // a route holds it...
        Assert.Single(await tracker.EvictIdleAsync(90));
        lock (rec) rec.Status = nameof(Status.Blocked); // ...and blocks it after the sweep
        await tracker.PersistAsync(rec);
        Assert.Equal(Gate.Block, tracker.Evaluate("10.3.0.1"));
    }

    // ── I0966, I0967 ──

    [Fact]
    public void Junk_IsTheSameForAnIp_AndValidJsonInACommaCulture()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var body = JObject.Parse(JunkPayloadGenerator.GenerateJunkJson("198.51.100.77", 4096));
            var first = body["data"]!["users"]![0]!;
            // Fixed values: they must not change between processes.
            Assert.Equal((9361461, "Inez", "user66982@klive.dev", 8038.94), (first.Value<int>("id"), first.Value<string>("name"), first.Value<string>("email"), first.Value<double>("balance")));
        }
        finally { CultureInfo.CurrentCulture = before; }
        static string Undated(string json) => Regex.Replace(json, "\"lastSeen\":\\d+", "");
        Assert.NotEqual(Undated(JunkPayloadGenerator.GenerateJunkJson("198.51.100.77", 4096)), Undated(JunkPayloadGenerator.GenerateJunkJson("198.51.100.78", 4096)));
    }

    [Fact]
    public void Junk_ShrinksForAnIpThatKeepsAsking()
    {
        const long now = 1_800_000_000;
        var sizes = Enumerable.Range(0, JunkPayloadGenerator.FullBodiesPerWindow + 5)
            .Select(_ => JunkPayloadGenerator.ForHit("198.51.100.79", now)).ToList();
        Assert.All(sizes.Take(JunkPayloadGenerator.FullBodiesPerWindow), b => Assert.True(b.Length > 60_000));
        Assert.All(sizes.Skip(JunkPayloadGenerator.FullBodiesPerWindow), b =>
        {
            Assert.True(b.Length < 2_000);
            JObject.Parse(b);
        });
        Assert.True(JunkPayloadGenerator.ForHit("198.51.100.80", now).Length > 60_000); // others are unaffected
        Assert.True(JunkPayloadGenerator.ForHit("198.51.100.79", now + 600).Length > 60_000);
    }
}
