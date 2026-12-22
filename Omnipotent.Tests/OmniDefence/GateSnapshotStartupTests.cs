using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniDefence;
using DefenceService = Omnipotent.Services.OmniDefence.OmniDefence;
using Gate = Omnipotent.Services.OmniDefence.IpThreatTracker.GateDecision;
using GateFile = Omnipotent.Services.OmniDefence.OmniDefenceGateSnapshot;

namespace Omnipotent.Tests.OmniDefence;

/// <summary>
/// The gate used to know nothing until every IP record had loaded from the database (53 s on 11 Nov
/// 2026, 182 s on 13 Nov, about 30 starts a week): until then blocked IPs were let through and
/// honeypot routes answered as plain 404s. Requests in that window were also scored on blank
/// records, whose first write replaced the stored row's status and score. The gate now reads a small
/// file before the database opens, and scoring waits for the records.
/// </summary>
public sealed class GateSnapshotStartupTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "omnidefence-gate-" + Guid.NewGuid().ToString("N"));
    private string DbPath => Path.Combine(dir, "omnidefence.db");
    private string GatePath => Path.Combine(dir, GateFile.FileName);

    public GateSnapshotStartupTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    private async Task<OmniDefenceStore> NewStoreAsync()
    {
        var store = new OmniDefenceStore(DbPath);
        await store.InitializeAsync();
        return store;
    }

    private static IpRecord Rec(string ip, string status, int? rank = null, double score = 0) => new()
    {
        Ip = ip, Status = status, AssociatedProfileRank = rank, ThreatScore = score,
        AssociatedProfileId = rank == null ? null : "profile-" + ip,
        AssociatedProfileLastSeenUtc = rank == null ? null : DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        // Geolocated already, so scoring never reaches out to the geo service.
        Country = "Private", Asn = "Local",
    };

    private static GateFile.Entry Entry(string ip, string status, int? rank = null) => new() { Ip = ip, Status = status, Rank = rank };

    [Fact]
    public void Snapshot_KeepsWhatTheGateActsOn_AndIsTheSameTextForTheSameState()
    {
        var records = new[]
        {
            Rec("10.0.0.5", "Watch"),
            Rec("10.0.0.1", "Blocked"),
            Rec("10.0.0.2", "Tarpit"),
            Rec("10.0.0.3", "Honeypot"),
            Rec("10.0.0.4", "Normal"),
            Rec("10.0.0.6", "Normal", rank: 5),
            Rec("10.0.0.7", "Normal", rank: 2),
        };
        var routes = new Dictionary<string, string> { ["/trap"] = "JunkJson", ["/archive/ab/export"] = "JunkJson" };

        string json = GateFile.Build(records, routes);
        var parsed = GateFile.Parse(json, out string? problem);

        Assert.Null(problem);
        Assert.NotNull(parsed);
        Assert.Equal(new[] { "10.0.0.1", "10.0.0.2", "10.0.0.3", "10.0.0.6" }, parsed!.Ips.Select(e => e.Ip));
        Assert.Equal(5, parsed.Ips.Single(e => e.Ip == "10.0.0.6").Rank);
        Assert.All(parsed.Ips.Where(e => e.Ip != "10.0.0.6"), e => Assert.Null(e.Rank));
        Assert.Equal(new[] { "/archive/ab/export", "/trap" }, parsed.Honeypots.Keys.OrderBy(k => k, StringComparer.Ordinal));

        // Same state in another order: same text, so an unchanged gate is never rewritten.
        Assert.Equal(json, GateFile.Build(records.Reverse(), routes.Reverse()));
    }

    [Fact]
    public void Snapshot_ThatIsMissingOrUnreadable_GivesNothing_AndSaysWhy()
    {
        Assert.Null(GateFile.TryRead(GatePath, out _, out string? missing));
        Assert.Contains("no gate snapshot", missing);

        File.WriteAllText(GatePath, "{ not json");
        Assert.Null(GateFile.TryRead(GatePath, out _, out string? broken));
        Assert.Contains("could not be read", broken);

        GateFile.Write(GatePath, GateFile.Build(new[] { Rec("10.0.0.1", "Blocked") }, new Dictionary<string, string>()));
        var read = GateFile.TryRead(GatePath, out string? text, out string? problem);
        Assert.Null(problem);
        Assert.Equal("10.0.0.1", Assert.Single(read!.Ips).Ip);
        Assert.False(File.Exists(GatePath + ".tmp"));
        Assert.Equal(File.ReadAllText(GatePath), text);
    }

    [Fact]
    public void Gate_ActsOnTheSnapshot_BeforeTheDatabaseHasOpened()
    {
        // The store is never initialised: this is the moment a start begins.
        var store = new OmniDefenceStore(DbPath);
        var tracker = new IpThreatTracker(store);
        var defence = new DefenceService();
        defence.UseStoreForTests(store, tracker);

        var contents = new GateFile.Contents
        {
            Ips = { Entry("10.0.0.1", "Blocked"), Entry("10.0.0.2", "Tarpit"), Entry("10.0.0.3", "Honeypot"), Entry("10.0.0.6", "Blocked", rank: 5) },
            Honeypots = { ["/trap"] = "JunkJson" },
        };
        Assert.Equal((4, 1), defence.ApplyGateSnapshot(tracker, contents));

        Assert.Equal(Gate.Block, defence.EvaluateRequestGate("10.0.0.1", "/ping"));
        Assert.Equal(Gate.Tarpit, defence.EvaluateRequestGate("10.0.0.2", "/ping"));
        Assert.Equal(Gate.Honeypot, defence.EvaluateRequestGate("10.0.0.3", "/ping"));
        Assert.Equal(Gate.Honeypot, defence.EvaluateRequestGate("10.0.0.9", "/trap"));
        Assert.Equal(Gate.Allow, defence.EvaluateRequestGate("10.0.0.9", "/ping"));
        // Klives's own address is let through whatever its status, as it is once the records load.
        Assert.True(defence.IsLinkedToKlives("10.0.0.6"));
        Assert.Equal(Gate.Allow, defence.EvaluateRequestGate("10.0.0.6", "/trap"));

        // The file's IPs are the gate's alone: no half-empty records for the pages or the flush.
        Assert.False(tracker.Loaded);
        Assert.Empty(tracker.All());
        Assert.Null(tracker.Get("10.0.0.1"));
    }

    [Fact]
    public async Task OnceTheRecordsLoad_TheDatabaseDecides_NotTheFile()
    {
        var store = await NewStoreAsync();
        // Unblocked after the file was last written; and one the file has that the database never had.
        await store.UpsertIpRecordAsync(Rec("10.0.0.1", "Normal"));
        var tracker = new IpThreatTracker(store);
        tracker.PreloadGate(new[] { Entry("10.0.0.1", "Blocked"), Entry("10.0.0.2", "Blocked"), Entry("10.0.0.6", "Normal", rank: 5) });
        Assert.Equal(Gate.Block, tracker.Evaluate("10.0.0.1"));

        await tracker.LoadAsync();

        Assert.True(tracker.Loaded);
        Assert.Equal(Gate.Allow, tracker.Evaluate("10.0.0.1"));
        Assert.Equal(Gate.Allow, tracker.Evaluate("10.0.0.2"));
        Assert.False(tracker.IsLinkedToKlives("10.0.0.6"));
        // A file read after the load (a slow first step) changes nothing.
        Assert.Equal(0, tracker.PreloadGate(new[] { Entry("10.0.0.2", "Blocked") }));
        Assert.Equal(Gate.Allow, tracker.Evaluate("10.0.0.2"));
    }

    [Fact]
    public async Task RequestsBeforeTheRecordsLoad_AreHeld_ThenScoredOnTheStoredRecord()
    {
        var store = await NewStoreAsync();
        var stored = Rec("10.0.0.1", "Blocked", score: 260);
        stored.TotalRequests = 40;
        stored.FirstSeen = 1_700_000_000;
        stored.LastBlockReason = "Auto: threat score reached 260";
        await store.UpsertIpRecordAsync(stored);

        var tracker = new IpThreatTracker(store);
        tracker.PreloadGate(new[] { Entry("10.0.0.1", "Blocked") });
        var defence = new DefenceService();
        defence.UseStoreForTests(store, tracker);

        await defence.RecordRequestAsync(new RequestRow
        {
            UtcTimestamp = 1_800_000_000, Ip = "10.0.0.1", Method = "GET", Route = "/ping", StatusCode = 403,
            MatchedRoute = true, DenyReason = "IPBlocked", BodyText = new string('x', 60_000),
        }, RequestOutcome.PreBlocked);
        await defence.RecordRequestAsync(new RequestRow
        {
            UtcTimestamp = 1_800_000_001, Ip = "10.0.0.2", Method = "GET", Route = "/.env", StatusCode = 404, MatchedRoute = false,
        }, RequestOutcome.NotFound);

        // Held: no blank record exists to be written over the stored one.
        Assert.Null(tracker.Get("10.0.0.1"));
        Assert.Null(tracker.Get("10.0.0.2"));
        Assert.False(defence.SaveGateSnapshotIfChanged());

        await tracker.LoadAsync();
        await defence.OpenScoringAsync(tracker);

        var blocked = tracker.Get("10.0.0.1")!;
        Assert.Equal("Blocked", blocked.Status);
        Assert.Equal(41, blocked.TotalRequests);
        Assert.Equal(261, blocked.ThreatScore);
        Assert.Equal(1_700_000_000, blocked.FirstSeen);
        Assert.Equal("Auto: threat score reached 260", blocked.LastBlockReason);
        // The held probe is scored as a probe.
        Assert.Equal(12, tracker.Get("10.0.0.2")!.ThreatScore);

        // From here on each request is scored as it arrives.
        await defence.RecordRequestAsync(new RequestRow
        {
            UtcTimestamp = 1_800_000_002, Ip = "10.0.0.2", Method = "GET", Route = "/.git/config", StatusCode = 404, MatchedRoute = false,
        }, RequestOutcome.NotFound);
        Assert.Equal(24, tracker.Get("10.0.0.2")!.ThreatScore);
    }

    [Fact]
    public async Task Scoring_OpensOnlyOnTheServicesOwnLoadedRecords()
    {
        var store = await NewStoreAsync();
        var tracker = new IpThreatTracker(store);
        var defence = new DefenceService();
        defence.UseStoreForTests(store, tracker);
        var ping = new RequestRow { Ip = "10.0.0.2", Route = "/ping", StatusCode = 200, MatchedRoute = true };

        // Still loading: scoring stays held.
        await defence.OpenScoringAsync(tracker);
        await defence.RecordRequestAsync(ping, RequestOutcome.Success);
        Assert.Null(tracker.Get("10.0.0.2"));

        // An earlier start's records, loaded but no longer the service's (a restart overtook it):
        // opening on them would score this start's requests on its empty records.
        var earlier = new IpThreatTracker(store);
        await earlier.LoadAsync();
        await defence.OpenScoringAsync(earlier);
        await defence.RecordRequestAsync(ping, RequestOutcome.Success);
        Assert.Null(tracker.Get("10.0.0.2"));
        Assert.Null(earlier.Get("10.0.0.2"));

        await tracker.LoadAsync();
        await defence.OpenScoringAsync(tracker);
        Assert.Equal(2, tracker.Get("10.0.0.2")!.TotalRequests);
    }

    [Fact]
    public async Task HeldRequests_AreCappedInNumber()
    {
        var store = await NewStoreAsync();
        await store.UpsertIpRecordAsync(Rec("10.0.0.3", "Normal"));
        var tracker = new IpThreatTracker(store);
        var defence = new DefenceService();
        defence.UseStoreForTests(store, tracker);

        for (int i = 0; i < DefenceService.MaxHeldRequests + 5; i++)
        {
            await defence.RecordRequestAsync(new RequestRow { Ip = "10.0.0.3", Route = "/ping", StatusCode = 200, MatchedRoute = true }, RequestOutcome.Success);
        }

        await tracker.LoadAsync();
        await defence.OpenScoringAsync(tracker);

        Assert.Equal(DefenceService.MaxHeldRequests, tracker.Get("10.0.0.3")!.TotalRequests);
    }

    [Fact]
    public async Task GateFile_IsWrittenOnlyFromLoadedRecords_AndOnlyWhenTheGateChanges()
    {
        var store = await NewStoreAsync();
        await store.UpsertIpRecordAsync(Rec("10.0.0.1", "Blocked"));
        await store.UpsertIpRecordAsync(Rec("10.0.0.4", "Normal"));
        var tracker = new IpThreatTracker(store);
        var defence = new DefenceService { gateSnapshotPathForTests = GatePath };
        defence.UseStoreForTests(store, tracker);

        // Before the load the tracker knows only part of the gate: a file written now would hide blocks.
        Assert.False(defence.SaveGateSnapshotIfChanged());
        Assert.False(File.Exists(GatePath));

        await tracker.LoadAsync();
        Assert.True(defence.SaveGateSnapshotIfChanged());
        Assert.Equal(new[] { "10.0.0.1" }, GateFile.TryRead(GatePath, out _, out _)!.Ips.Select(e => e.Ip));

        // Traffic that leaves every status as it was does not rewrite the file.
        tracker.RecordOutcome("10.0.0.4", RequestOutcome.Success);
        Assert.False(defence.SaveGateSnapshotIfChanged());

        tracker.SetStatus("10.0.0.4", IpThreatTracker.IpStatus.Blocked, "manual");
        Assert.True(defence.SaveGateSnapshotIfChanged());

        // The next start reads it before anything else and blocks both from its first request.
        var next = new IpThreatTracker(new OmniDefenceStore(DbPath));
        next.PreloadGate(GateFile.TryRead(GatePath, out _, out _)!.Ips);
        Assert.Equal(Gate.Block, next.Evaluate("10.0.0.1"));
        Assert.Equal(Gate.Block, next.Evaluate("10.0.0.4"));
    }
}
