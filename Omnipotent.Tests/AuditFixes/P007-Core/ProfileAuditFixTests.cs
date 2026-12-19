using Omnipotent.Profiles;
using Omnipotent.Profiles.Activity;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Profiles.Sessions;
using KMProfile = Omnipotent.Profiles.KMProfileManager.KMProfile;
using LoginThrottle = Omnipotent.Profiles.KMProfileManager.LoginThrottle;
using AttemptLimiter = Omnipotent.Profiles.KMProfileManager.AttemptLimiter;

namespace Omnipotent.Tests.AuditFixes.P007_Core;

public sealed class ProfileAuditFixTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "km-p007-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, true); } catch { }
    }

    // ── login throttle ──

    [Fact]
    public void Throttle_ABurstFromOneAddress_GetsNoMoreGuessesThanOneAtATime()
    {
        var throttle = new LoginThrottle();
        var now = DateTime.UtcNow;
        int allowed = Enumerable.Range(0, 50).Count(n => throttle.TryBegin("1.2.3.4", now, out _));
        // The free failures plus the one that sets the first delay.
        Assert.Equal(LoginThrottle.FreeFailures + 1, allowed);
        Assert.False(throttle.TryBegin("1.2.3.4", now, out var wait));
        Assert.True(wait > TimeSpan.Zero);
    }

    [Fact]
    public void Throttle_AValidPasswordGivesBackOnlyItsOwnAttempt()
    {
        var throttle = new LoginThrottle();
        var now = DateTime.UtcNow;
        for (int i = 0; i < LoginThrottle.FreeFailures; i++) Assert.True(throttle.TryBegin("ip", now, out _));
        // The attacker's own correct password between guesses no longer wipes the count.
        Assert.True(throttle.TryBegin("ip", now, out _));
        throttle.Succeeded("ip");
        Assert.True(throttle.TryBegin("ip", now, out _));
        Assert.False(throttle.TryBegin("ip", now, out _));
    }

    [Fact]
    public void Throttle_InventingANewAddressPerGuess_MeetsTheBudgetAcrossAddresses()
    {
        var throttle = new LoginThrottle();
        var now = DateTime.UtcNow;
        int allowed = Enumerable.Range(0, 500).Count(i => throttle.TryBegin("10.0." + (i / 256) + "." + (i % 256), now, out _));
        Assert.Equal(LoginThrottle.GlobalFreeFailures + 1, allowed);
        Assert.True(throttle.TryBegin("10.9.9.9", now + LoginThrottle.GlobalSpacing, out _));
    }

    [Fact]
    public void Throttle_ForgetsAddressesOnceTheirWindowHasPassed()
    {
        var throttle = new LoginThrottle();
        var now = DateTime.UtcNow;
        for (int i = 0; i < 20; i++) throttle.TryBegin("addr" + i, now, out _);
        Assert.Equal(20, throttle.TrackedAddresses);
        throttle.Sweep(now + LoginThrottle.Window + TimeSpan.FromSeconds(1));
        Assert.Equal(0, throttle.TrackedAddresses);
    }

    [Fact]
    public void PasswordChoices_CountEveryAttempt_NotOnlyRefusals()
    {
        var limiter = new AttemptLimiter(5, TimeSpan.FromHours(1));
        var now = DateTime.UtcNow;
        for (int i = 0; i < 5; i++) Assert.Null(limiter.TryTake("guest", now));
        Assert.NotNull(limiter.TryTake("guest", now));
        Assert.Null(limiter.TryTake("someone-else", now));
        Assert.Null(limiter.TryTake("guest", now + TimeSpan.FromHours(1)));
    }

    // ── sessions ──

    [Fact]
    public void SignOutEverywhere_KeepsTheInternalSession()
    {
        Directory.CreateDirectory(dir);
        var store = new SessionStore(Path.Combine(dir, "sessions.json"), _ => { });
        var (internalToken, _) = store.Issue("owner", "127.0.0.1", "Omnipotent internal", SessionKind.Internal);
        var (_, browser) = store.Issue("owner", null, null);
        store.Issue("owner", null, null);

        Assert.Equal(1, store.RevokeAll("owner", "owner", "Signed out everywhere else", browser.SessionId));
        Assert.NotNull(store.Validate(internalToken, DateTime.UtcNow).Session);
    }

    [Fact]
    public void InternalToken_IsReissuedWhenItsSessionEnded()
    {
        var owner = new KMProfile
        {
            UserID = "owner01", Name = "Klives", Rank = ProfileRank.Klives, IsOwner = true, CanLogin = true,
            SchemaVersion = KMProfileManager.CurrentSchemaVersion, CreationDate = DateTime.Now,
        };
        var manager = new KMProfileManager();
        manager.InitializeForTests(new[] { owner }, dir);

        string first = manager.IssueInternalToken()!;
        Assert.Same(first, manager.IssueInternalToken());
        var session = manager.Sessions.Validate(first, DateTime.UtcNow).Session!;
        manager.Sessions.Revoke(session.SessionId, null, "test");

        string second = manager.IssueInternalToken()!;
        Assert.NotEqual(first, second);
        Assert.Equal("owner01", manager.Authenticate(second).Profile?.UserID);
    }

    // ── scheduler.run ──

    [Fact]
    public void SchedulerRun_IsOwnerOnly_AndRankConvertedGrantsAreWithdrawn()
    {
        Assert.Equal(ProfileRank.Klives, SystemPerms.SchedulerRun.LegacyRank);
        var p = new KMProfile
        {
            UserID = "assoc01", Name = "Associate", Rank = ProfileRank.Associate, CanLogin = true,
            SchemaVersion = KMProfileManager.CurrentSchemaVersion,
            Grants = new List<PermissionGrant>
            {
                new() { Key = SystemPerms.SchedulerRun.Key, GrantedById = "migration" },
                new() { Key = SystemPerms.SchedulerRead.Key, GrantedById = "migration" },
            },
        };
        var (migrated, changed, _, _) = KMProfileManager.MigrateProfile(p, PermissionCatalog.All, null, DateTime.UtcNow);
        Assert.True(changed);
        Assert.False(AccessEvaluator.Can(migrated, SystemPerms.SchedulerRun));
        Assert.True(AccessEvaluator.Can(migrated, SystemPerms.SchedulerRead));

        // Handed out on purpose by the owner: kept.
        p.Grants = new List<PermissionGrant> { new() { Key = SystemPerms.SchedulerRun.Key, GrantedById = "owner01" } };
        var (kept, keptChanged, _, _) = KMProfileManager.MigrateProfile(p, PermissionCatalog.All, null, DateTime.UtcNow);
        Assert.False(keptChanged);
        Assert.True(AccessEvaluator.Can(kept, SystemPerms.SchedulerRun));
    }

    // ── activity timeline paging ──

    [Fact]
    public void TimelinePages_NeverDropRowsSharingTheBoundaryMillisecond()
    {
        Directory.CreateDirectory(dir);
        var store = new ProfileActivityStore(Path.Combine(dir, "activity.db"), _ => { });
        store.Start();
        try
        {
            long t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var batch = new List<object>();
            // A batch of 6 requests recorded in one millisecond, plus older rows on either side of it.
            batch.Add(new ActivityRequest { ProfileId = "p1", TsMs = t, Route = "/newest", Status = 200 });
            for (int i = 0; i < 6; i++) batch.Add(new ActivityRequest { ProfileId = "p1", TsMs = t - 10, Route = "/batch" + i, Status = 200 });
            for (int i = 0; i < 3; i++) batch.Add(new ActivityRequest { ProfileId = "p1", TsMs = t - 20 - i, Route = "/old" + i, Status = 200 });
            store.WriteBatch(batch);

            var seen = new List<string>();
            long? cursor = null;
            for (int guard = 0; guard < 20; guard++)
            {
                var (items, next) = store.GetTimelinePage("p1", cursor, null, 4);
                seen.AddRange(items.Select(i => i.Route!));
                if (next == null) break;
                cursor = next;
            }
            Assert.Equal(10, seen.Count);
            Assert.Equal(10, seen.Distinct().Count());
        }
        finally
        {
            store.Dispose();
        }
    }
}
