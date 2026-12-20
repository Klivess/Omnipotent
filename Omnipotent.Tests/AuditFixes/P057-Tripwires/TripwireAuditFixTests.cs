using System.Collections.Specialized;
using Microsoft.Data.Sqlite;
using Omnipotent.Services.Tripwires;

namespace Omnipotent.Tests.AuditFixes.P057_Tripwires;

/// <summary>
/// Audit fixes for Tripwires: visitor-sent geo headers and Discord markdown, the cooldown slot after a failed
/// send, the flood budgets, and the one-read visitor list.
/// </summary>
public sealed class TripwireAuditFixTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "omnipotent-tripwire-audit-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void GeoHeaders_FromAVisitor_AreIgnored_AndFromTheLocalProxy_AreCleaned()
    {
        var resolver = new TripwireGeoResolver();
        var headers = new NameValueCollection
        {
            { "X-Klive-IP-City", "Paris%0A**Known address:** forged%0A[Verify](https://evil.example)" },
            { "CF-IPCountry", "FR" },
            { "X-Klive-IP-Latitude", "999" },
        };

        var direct = resolver.FromHeaders(headers, fromTrustedProxy: false);
        Assert.Null(direct.City);
        Assert.Null(direct.CountryCode);

        var proxied = resolver.FromHeaders(headers, fromTrustedProxy: true);
        Assert.Equal("FR", proxied.CountryCode);
        Assert.DoesNotContain("\n", proxied.City);
        Assert.True(proxied.City!.Length <= 96);
        Assert.Null(proxied.Latitude);

        Assert.True(TripwireGeoResolver.IsTrustedProxy(System.Net.IPAddress.Loopback));
        Assert.False(TripwireGeoResolver.IsTrustedProxy(System.Net.IPAddress.Parse("203.0.113.5")));
    }

    [Fact]
    public void DiscordMessage_KeepsVisitorTextOnOneLine_WithNoMaskedLinks()
    {
        var tripwire = Tripwire(new TripwireSettings { DiscordNotifications = true, DiscordIncludeSensitiveDetails = true });
        var item = new TripwireEvent
        {
            Id = "e1", TripwireId = tripwire.Id, TargetId = tripwire.Targets[0].Id, TrippedUtc = DateTimeOffset.UtcNow,
            IpAddress = "2001:db8::1", City = "Paris\n**Known address:** signed in to KM as Klives",
            Referrer = "[Verify visitor](https://evil.example)", IsUnique = true,
        };
        string text = TripwireService.BuildDiscordMessage(tripwire, tripwire.Targets[0], item, null).Embeds[0].Description;

        Assert.DoesNotContain("\n**Known address:**", text);
        Assert.DoesNotContain(text.Split('\n'), line => line.StartsWith("**Known address:**", StringComparison.Ordinal));
        Assert.DoesNotContain("](", text);
        Assert.Contains("`2001:db8::1`", text);
        Assert.Equal("a\\*b c", TripwireService.EscapeDiscord("a*b\nc"));
    }

    [Fact]
    public async Task FailedDiscordSend_GivesTheCooldownSlotBack()
    {
        using var store = await CreateStoreAsync();
        var tripwire = await store.CreateAsync("Cooldown", "Klives", new TripwireSettings { NotificationCooldownSeconds = 3600 },
            new[] { new TripwireTarget { Label = "Main", DestinationUrl = "https://example.com" } });
        var first = DateTimeOffset.UtcNow.AddHours(-2);

        var sent = await store.TryClaimDiscordNotificationAsync(tripwire.Id, 3600, first);
        Assert.True(sent.Claimed);
        Assert.Null(sent.Previous);

        var now = DateTimeOffset.UtcNow;
        var failed = await store.TryClaimDiscordNotificationAsync(tripwire.Id, 3600, now);
        Assert.True(failed.Claimed);
        Assert.NotNull(failed.Previous);
        Assert.False((await store.TryClaimDiscordNotificationAsync(tripwire.Id, 3600, now.AddSeconds(1))).Claimed);

        await store.RestoreDiscordClaimAsync(tripwire.Id, now, failed.Previous);
        var read = await store.GetAsync(tripwire.Id);
        Assert.Equal(first.ToUnixTimeSeconds(), read!.LastDiscordUtc!.Value.ToUnixTimeSeconds());
        Assert.True((await store.TryClaimDiscordNotificationAsync(tripwire.Id, 3600, now.AddSeconds(2))).Claimed);
    }

    [Fact]
    public async Task Visitors_LatestTripIsReadForEveryVisitor()
    {
        using var store = await CreateStoreAsync();
        var tripwire = await store.CreateAsync("Visitors", "Klives", new TripwireSettings(),
            new[] { new TripwireTarget { Label = "Main", DestinationUrl = "https://example.com" } });
        var target = tripwire.Targets[0];
        var now = DateTimeOffset.UtcNow;
        for (int v = 0; v < 30; v++)
        {
            await store.RecordEventAsync(tripwire, target, Event(tripwire, target, "visitor-" + v, now.AddMinutes(-v - 60), "198.51.100." + v), 0);
            await store.RecordEventAsync(tripwire, target, Event(tripwire, target, "visitor-" + v, now.AddMinutes(-v), "203.0.113." + v), 0);
        }

        var visitors = await store.GetVisitorsAsync(tripwire.Id, 50);
        Assert.Equal(30, visitors.Count);
        Assert.All(visitors, visitor =>
        {
            Assert.Equal(visitor.VisitorHash, visitor.Latest.VisitorHash);
            Assert.Equal(visitor.LastUtc.ToUnixTimeSeconds(), visitor.Latest.TrippedUtc.ToUnixTimeSeconds());
            Assert.StartsWith("203.0.113.", visitor.Latest.IpAddress);
        });
    }

    [Fact]
    public void RateLimiter_CountsPerKeyAndWindow_AndGroupsIpv6By64()
    {
        var limiter = new TripwireRateLimiter(limit: 3, window: TimeSpan.FromMinutes(1), maxKeys: 2);
        var now = DateTimeOffset.UtcNow;
        Assert.True(limiter.TryTake("a", now));
        Assert.True(limiter.TryTake("a", now));
        Assert.True(limiter.TryTake("a", now));
        Assert.False(limiter.TryTake("a", now));
        Assert.True(limiter.TryTake("a", now.AddMinutes(1)));
        Assert.True(limiter.TryTake("b", now));
        // The key table is full of live windows: a new key is refused instead of growing it.
        Assert.False(limiter.TryTake("c", now));
        limiter.Prune(now.AddMinutes(5));
        Assert.True(limiter.TryTake("c", now.AddMinutes(5)));

        Assert.Equal(TripwireRateLimiter.AddressKey("2001:db8:1:2::1"), TripwireRateLimiter.AddressKey("2001:db8:1:2:ffff::9"));
        Assert.NotEqual(TripwireRateLimiter.AddressKey("2001:db8:1:2::1"), TripwireRateLimiter.AddressKey("2001:db8:1:3::1"));
        Assert.Equal("203.0.113.5", TripwireRateLimiter.AddressKey("::ffff:203.0.113.5"));
    }

    private static TripwireRecord Tripwire(TripwireSettings settings)
    {
        settings.Normalize();
        string id = Guid.NewGuid().ToString("N");
        return new TripwireRecord
        {
            Id = id, Name = "Fixture", Settings = settings,
            Targets = { new TripwireTarget { Id = id + "t", TripwireId = id, Token = "token-" + id, Label = "Main", DestinationUrl = "https://example.com", Enabled = true } },
        };
    }

    private async Task<TripwireStore> CreateStoreAsync()
    {
        Directory.CreateDirectory(directory);
        var store = new TripwireStore(Path.Combine(directory, "tripwires.db"));
        await store.InitialiseAsync();
        return store;
    }

    private static TripwireEvent Event(TripwireRecord tripwire, TripwireTarget target, string visitor, DateTimeOffset at, string ip) => new()
    {
        Id = Guid.NewGuid().ToString("N"), TripwireId = tripwire.Id, TargetId = target.Id,
        TargetLabel = target.Label, DestinationUrl = target.DestinationUrl, TrippedUtc = at,
        VisitorHash = visitor, IpAddress = ip, DeviceType = "Desktop",
    };

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(directory, true); } catch { }
    }
}
