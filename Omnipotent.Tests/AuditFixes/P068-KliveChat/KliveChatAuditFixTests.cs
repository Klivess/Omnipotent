using System.Net;
using Newtonsoft.Json.Linq;
using Omnipotent.Profiles;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.KliveChat;
using Omnipotent.Tests.KliveChat;

namespace Omnipotent.Tests.AuditFixes.P068KliveChat;

public class KliveChatAuditFixTests
{
    private readonly FakeChatHost host = new();

    private KliveChatRoom NewRoom(Action<KliveChatRoomRecord>? configure = null)
    {
        var record = new KliveChatRoomRecord
        {
            Id = "room1abcde",
            Name = "General",
            CreatedBy = "Klives",
            CreatedByUserId = "klives",
            CreatedUtc = host.Now,
            LastActiveUtc = host.Now,
            Persistent = true,
        };
        configure?.Invoke(record);
        return new KliveChatRoom(record, host);
    }

    private static KliveChatJoinRequest Guest(string name, string ip, int protocol = 2) => new()
    {
        ParticipantId = KliveChatText.RandomParticipantId(),
        Name = name,
        IdentityKey = $"guest:{name.ToLowerInvariant()}-browser",
        IpAddress = ip,
        Protocol = protocol,
    };

    private static KliveChatJoinRequest Creator(bool holdsManage = true) => new()
    {
        ParticipantId = KliveChatText.ParticipantIdFromSecret("room1abcde", "klives-secret-0123456789"),
        Resumable = true,
        Name = "Klives",
        UserId = "klives",
        Rank = ProfileRank.Associate,
        HoldsManagePermission = holdsManage,
        IdentityKey = "profile:klives",
        IpAddress = "10.0.0.1",
        Protocol = 2,
    };

    private sealed record Seat(FakeWebSocket Socket, Task Run, JObject Info)
    {
        public string Id => (string)Info["payload"]!["clientId"]!;
    }

    private static async Task<Seat> JoinAsync(KliveChatRoom room, KliveChatJoinRequest join)
    {
        var socket = new FakeWebSocket();
        var run = room.RunConnectionAsync(join, socket);
        var info = await socket.ExpectAsync("room-info");
        return new Seat(socket, run, info);
    }

    private static async Task<FakeWebSocket> RefusedAsync(KliveChatRoom room, KliveChatJoinRequest join)
    {
        var socket = new FakeWebSocket();
        await room.RunConnectionAsync(join, socket).WaitAsync(TimeSpan.FromSeconds(3));
        return socket;
    }

    // I0656

    [Fact]
    public async Task AFullRoom_StillAdmitsItsHost_WhoCanThenClearIt()
    {
        var room = NewRoom();
        for (int i = 0; i < KliveChatRoom.MaxParticipants; i++) await JoinAsync(room, Guest($"Idle {i}", $"198.51.100.{i}", protocol: 1));
        Assert.Equal("Room full", (await RefusedAsync(room, Guest("Late", "198.51.100.200"))).ServerCloseReason);

        var klives = await JoinAsync(room, Creator());
        Assert.Equal(KliveChatRoom.MaxParticipants + 1, room.ParticipantCount);
        Assert.True((bool)klives.Info["payload"]!["self"]!["isHost"]!);
    }

    [Fact]
    public async Task OneAddress_CannotTakeMoreThanItsShareOfGuestSeats()
    {
        var room = NewRoom();
        for (int i = 0; i < KliveChatRoom.MaxGuestSeatsPerAddress; i++) await JoinAsync(room, Guest($"Same {i}", "203.0.113.7"));
        var refused = await RefusedAsync(room, Guest("Same again", "203.0.113.7"));
        Assert.Equal("Room full", refused.ServerCloseReason);
        Assert.Equal(KliveChatRoom.MaxGuestSeatsPerAddress, room.ParticipantCount);
        await JoinAsync(room, Guest("Elsewhere", "198.51.100.1"));

        // One IPv6 /64 counts as one network.
        room = NewRoom();
        for (int i = 0; i < KliveChatRoom.MaxGuestSeatsPerAddress; i++) await JoinAsync(room, Guest($"Six {i}", $"2001:db8:1:2::{i + 1:x}"));
        var sixRefused = await RefusedAsync(room, Guest("Six again", "2001:db8:1:2:ffff::9"));
        Assert.Equal("Room full", sixRefused.ServerCloseReason);
        await JoinAsync(room, Guest("Elsewhere", "2001:db8:1:3::1"));
    }

    [Fact]
    public async Task ASilentOldPage_LosesItsSeatEventually()
    {
        var room = NewRoom();
        var old = await JoinAsync(room, Guest("Old page", "198.51.100.1", protocol: 1));
        host.Advance(KliveChatRoom.HeartbeatTimeout + TimeSpan.FromSeconds(1));
        room.Sweep();
        Assert.False(old.Run.IsCompleted);

        host.Advance(KliveChatRoom.LegacySilenceLimit);
        room.Sweep();
        await old.Run.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, room.ParticipantCount);
    }

    // I0657

    [Fact]
    public async Task MediaState_IsBroadcastOnlyWhenItChanges_AndBurstsAreCoalesced()
    {
        var room = NewRoom();
        var watcher = await JoinAsync(room, Creator());
        var noisy = await JoinAsync(room, Guest("Noisy", "198.51.100.1"));

        for (int i = 0; i < 20; i++) noisy.Socket.ClientSend(new { type = "media-state", payload = new { } });
        for (int i = 0; i < 40; i++) noisy.Socket.ClientSend(new { type = "media-state", payload = new { isMuted = i % 2 == 0 } });
        noisy.Socket.ClientSend(new { type = "chat-message", payload = new { text = "marker" } });
        await watcher.Socket.ExpectAsync("chat-message");

        Assert.Equal(KliveChatRoom.MediaStateBurst, watcher.Socket.All("participant-state").Count);

        // The last state (unmuted after 40 toggles) still reaches everyone once the window has passed.
        host.Advance(KliveChatRoom.MediaStateWindow + TimeSpan.FromSeconds(1));
        room.Sweep();
        for (int i = 0; i < KliveChatRoom.MediaStateBurst + 1; i++) await watcher.Socket.ExpectAsync("participant-state");
        var states = watcher.Socket.All("participant-state");
        Assert.Equal(KliveChatRoom.MediaStateBurst + 1, states.Count);
        Assert.False((bool)states[^1]["payload"]!["isMuted"]!);
    }

    [Fact]
    public async Task SignallingFloods_AreCappedPerSender_AndTheSenderIsToldOnce()
    {
        var room = NewRoom();
        var target = await JoinAsync(room, Creator());
        var flooder = new SlowWebSocket();
        _ = room.RunConnectionAsync(Guest("Flooder", "198.51.100.1"), flooder);
        await flooder.Browser.ExpectAsync("room-info");

        // Each chunk is received before the next is sent, so only the sender's cap can drop a frame, never RelayQueueLimit.
        const int chunk = KliveChatRoom.RelayQueueLimit / 2;
        int sent = 0;
        while (sent < KliveChatRoom.InboundFrameBurst + 100)
        {
            for (int i = 0; i < chunk; i++) flooder.Browser.ClientSend(new { type = "ice-candidate", targetId = target.Id, payload = new { n = sent + i } });
            int allowed = Math.Min(chunk, Math.Max(0, KliveChatRoom.InboundFrameBurst - sent));
            sent += chunk;
            await flooder.HandledAsync(sent);
            for (int i = 0; i < allowed; i++) await target.Socket.ExpectAsync("ice-candidate");
        }

        // Queued behind anything the flood still had on its way to either of them.
        target.Socket.ClientSend(new { type = "chat-message", payload = new { text = "marker" } });
        await target.Socket.ExpectAsync("chat-message");
        await flooder.Browser.ExpectAsync("chat-message");

        Assert.Equal(KliveChatRoom.InboundFrameBurst, target.Socket.All("ice-candidate").Count);
        Assert.Single(flooder.Browser.All("room-error"));
        Assert.False(target.Run.IsCompleted);
    }

    [Fact]
    public async Task ASenderOverTheLimit_IsHeardAgainOnceItSlowsDown()
    {
        var room = NewRoom();
        var target = await JoinAsync(room, Creator());
        var flooder = await JoinAsync(room, Guest("Flooder", "198.51.100.1"));
        for (int i = 0; i <= KliveChatRoom.InboundFrameBurst; i++) flooder.Socket.ClientSend(new { type = "ice-candidate", targetId = target.Id, payload = new { n = i } });
        await flooder.Socket.ExpectAsync("room-error");

        host.Advance(TimeSpan.FromSeconds(1));
        flooder.Socket.ClientSend(new { type = "chat-message", payload = new { text = "back" } });
        await target.Socket.ExpectAsync("chat-message");
    }

    [Fact]
    public async Task SeveralSeatsFloodingOneSlowPeer_CannotDisconnectIt()
    {
        var room = NewRoom();
        var slow = new SlowWebSocket();
        var run = room.RunConnectionAsync(Creator(), slow);
        string slowId = (string)(await slow.Browser.ExpectAsync("room-info"))["payload"]!["clientId"]!;
        slow.Stall();

        // Two seats from one address at a time, leaving and coming back: well over the slow peer's whole queue.
        for (int round = 0; round < 3; round++)
        {
            var seats = new[] { await JoinAsync(room, Guest($"A{round}", "203.0.113.7")), await JoinAsync(room, Guest($"B{round}", "203.0.113.7")) };
            foreach (var seat in seats)
            {
                for (int i = 0; i < KliveChatRoom.InboundFrameBurst; i++) seat.Socket.ClientSend(new { type = "ice-candidate", targetId = slowId, payload = new { n = i } });
                seat.Socket.ClientClose();
            }
            foreach (var seat in seats) await seat.Run.WaitAsync(TimeSpan.FromSeconds(5));
            host.Advance(TimeSpan.FromSeconds(5));
        }
        Assert.False(run.IsCompleted);
        Assert.DoesNotContain(host.Logs, l => l.Contains("too far behind"));

        // What the room itself had to say still arrives: all six came and went.
        slow.Resume();
        for (int i = 0; i < 6; i++) await slow.Browser.ExpectAsync("user-left");
        Assert.Equal(6, slow.Browser.All("user-joined").Count);
        Assert.InRange(slow.Browser.All("ice-candidate").Count, 1, KliveChatRoom.RelayQueueLimit);
        Assert.Equal(1, room.ParticipantCount);
    }

    [Fact]
    public async Task LeavingAndRejoining_DoesNotRestoreAFullAllowance()
    {
        var room = NewRoom();
        var target = await JoinAsync(room, Creator());
        var first = await JoinAsync(room, Guest("Flooder", "203.0.113.7"));
        for (int i = 0; i < KliveChatRoom.InboundFrameBurst; i++) first.Socket.ClientSend(new { type = "ping" });
        first.Socket.ClientClose();
        await first.Run.WaitAsync(TimeSpan.FromSeconds(5));

        // A new seat, name and browser identity from the same address: one second's refill, not a new burst.
        host.Advance(TimeSpan.FromSeconds(1));
        var second = await JoinAsync(room, Guest("Somebody new", "203.0.113.7"));
        for (int i = 0; i < 100; i++) second.Socket.ClientSend(new { type = "ice-candidate", targetId = target.Id, payload = new { n = i } });

        // Someone else on that network at the same time has an allowance of their own.
        var neighbour = await JoinAsync(room, Guest("Neighbour", "203.0.113.7"));
        for (int i = 0; i < 100; i++) neighbour.Socket.ClientSend(new { type = "answer", targetId = target.Id, payload = new { n = i } });
        second.Socket.ClientClose();
        neighbour.Socket.ClientClose();
        await Task.WhenAll(second.Run, neighbour.Run).WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 3; i++) await target.Socket.ExpectAsync("user-left");
        Assert.Equal((int)KliveChatRoom.InboundFramesPerSecond, target.Socket.All("ice-candidate").Count);
        Assert.Equal(100, target.Socket.All("answer").Count);

        // Remembered only until it has refilled.
        room.Sweep();
        Assert.Equal(2, room.SpareAllowanceCount);
        host.Advance(TimeSpan.FromSeconds(15));
        room.Sweep();
        Assert.Equal(0, room.SpareAllowanceCount);
    }

    [Fact]
    public async Task ChatAndMediaStateLimits_AlsoSurviveARejoin()
    {
        var room = NewRoom();
        var target = await JoinAsync(room, Creator());
        var first = await JoinAsync(room, Guest("Noisy", "203.0.113.7"));
        for (int i = 0; i < KliveChatRoom.ChatBurst; i++) first.Socket.ClientSend(new { type = "chat-message", payload = new { text = $"spam {i}" } });
        for (int i = 0; i < KliveChatRoom.MediaStateBurst; i++) first.Socket.ClientSend(new { type = "media-state", payload = new { isMuted = i % 2 == 0 } });
        first.Socket.ClientClose();
        await target.Socket.ExpectAsync("user-left");

        var second = await JoinAsync(room, Guest("Somebody new", "203.0.113.7"));
        second.Socket.ClientSend(new { type = "media-state", payload = new { isMuted = true } });
        second.Socket.ClientSend(new { type = "chat-message", payload = new { text = "more spam" } });
        Assert.Equal("rate-limited", (string)(await second.Socket.ExpectAsync("room-error"))["payload"]!["code"]!);
        second.Socket.ClientClose();
        await target.Socket.ExpectAsync("user-left");
        Assert.Equal(KliveChatRoom.ChatBurst, target.Socket.All("chat-message").Count);
        Assert.Equal(KliveChatRoom.MediaStateBurst, target.Socket.All("participant-state").Count);
    }

    [Fact]
    public async Task ASustainedFlood_IsToldOncePerInterval_NotAfterEveryAcceptedFrame()
    {
        var room = NewRoom();
        var flooder = new SlowWebSocket();
        _ = room.RunConnectionAsync(Guest("Flooder", "198.51.100.1"), flooder);
        await flooder.Browser.ExpectAsync("room-info");

        int sent = 0;
        async Task SendAsync(int frames)
        {
            for (int i = 0; i < frames; i++) flooder.Browser.ClientSend(new { type = "ping" });
            await flooder.HandledAsync(sent += frames);
        }

        await SendAsync(KliveChatRoom.InboundFrameBurst + 1);
        // Read before going on: with the replies still to come they could overflow the flooder's own queue.
        for (int i = 0; i < KliveChatRoom.InboundFrameBurst; i++) await flooder.Browser.ExpectAsync("pong");
        for (int step = 0; step < 200; step++)
        {
            host.Advance(TimeSpan.FromMilliseconds(25));
            await SendAsync(3);
        }
        // Frames were getting through all along, so this was a limit being ridden, not a silenced sender.
        for (int i = 0; i < 190; i++) await flooder.Browser.ExpectAsync("pong");
        Assert.Single(flooder.Browser.All("room-error"));

        host.Advance(KliveChatRoom.LimitNoticeInterval);
        await SendAsync(KliveChatRoom.InboundFrameBurst + 1);
        await flooder.Browser.ExpectAsync("room-error");
        await flooder.Browser.ExpectAsync("room-error");
        Assert.Equal(2, flooder.Browser.All("room-error").Count);
    }

    // I0658

    [Fact]
    public async Task ACreatorWhoLostTheRoomsPermission_IsNotTheHost()
    {
        var room = NewRoom(r => r.Locked = true);
        var refused = await RefusedAsync(room, Creator(holdsManage: false));
        Assert.Equal("Room locked", refused.ServerCloseReason);

        var open = NewRoom();
        var suspended = await JoinAsync(open, Creator(holdsManage: false));
        var guest = await JoinAsync(open, Guest("Sam", "198.51.100.1"));
        Assert.False((bool)suspended.Info["payload"]!["self"]!["isHost"]!);

        suspended.Socket.ClientSend(new { type = "moderate-participant", payload = new { targetId = guest.Id, action = "kick" } });
        var error = await suspended.Socket.ExpectAsync("room-error");
        Assert.Equal("forbidden", (string)error["payload"]!["code"]!);
        suspended.Socket.ClientSend(new { type = "room-settings", payload = new { locked = true } });
        await suspended.Socket.ExpectAsync("room-error");
        Assert.False(open.SnapshotRecord().Locked);
        Assert.Equal(2, open.ParticipantCount);
    }

    // I0659

    [Fact]
    public async Task BanningAProfile_AlsoKeepsThemOutAsAGuestFromTheSameAddress()
    {
        var room = NewRoom();
        var klives = await JoinAsync(room, new KliveChatJoinRequest
        {
            ParticipantId = KliveChatText.RandomParticipantId(),
            Name = "Klives",
            UserId = "klives",
            Rank = ProfileRank.Klives,
            HoldsManagePermission = true,
            IdentityKey = "profile:klives",
            IpAddress = "10.0.0.1",
            Protocol = 2,
        });
        var member = await JoinAsync(room, new KliveChatJoinRequest
        {
            ParticipantId = KliveChatText.RandomParticipantId(),
            Name = "Pest",
            UserId = "pest",
            Rank = ProfileRank.Guest,
            IdentityKey = "profile:pest",
            IpAddress = "203.0.113.50",
            Protocol = 2,
        });
        klives.Socket.ClientSend(new { type = "moderate-participant", payload = new { targetId = member.Id, action = "ban" } });
        await member.Socket.WaitClosedAsync();

        var asGuest = await RefusedAsync(room, Guest("Not Pest", "203.0.113.50"));
        Assert.Equal("Banned from room", asGuest.ServerCloseReason);
        Assert.Contains("profile:pest", room.SnapshotRecord().BannedKeys);
        Assert.Contains("ip:203.0.113.50", room.SnapshotRecord().BannedKeys);
    }

    // I0660

    private static KMProfileManager.KMProfile Profile(string id, params PermissionDef[] permissions) => new()
    {
        UserID = id,
        Name = id,
        Rank = ProfileRank.Guest,
        CanLogin = true,
        Grants = permissions.Select(p => new PermissionGrant { Key = p.Key }).ToList(),
    };

    [Fact]
    public void KeepingARoom_NeedsItsOwnPermission()
    {
        var service = new KliveChatService();
        var guest = Profile("guest1", KliveChatPerms.RoomsManage);
        var (refused, status) = service.CreateRoomFor(guest, "Forever", persistent: true);
        Assert.False(refused.Success);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Empty(service.ActiveRooms);

        Assert.True(service.CreateRoomFor(guest, "For today", persistent: false).Result.Success);
        var keeper = Profile("keeper", KliveChatPerms.RoomsManage, KliveChatPerms.RoomsKeep);
        Assert.True(service.CreateRoomFor(keeper, "Forever", persistent: true).Result.Room!.Persistent);
        // Moderators of the whole service keep the power they had.
        Assert.True(service.CreateRoomFor(Profile("admin", KliveChatPerms.RoomsDeleteAny), "Forever", persistent: true).Result.Success);
    }

    [Fact]
    public void OneProfile_HoldsOnlySoManyRooms_EvenWhenCreatingInParallel()
    {
        var service = new KliveChatService();
        var guest = Profile("guest1", KliveChatPerms.RoomsManage);
        Parallel.For(0, KliveChatService.MaxRoomsPerCreator * 3, i => service.CreateRoomFor(guest, $"Room {i}", persistent: false));
        Assert.Equal(KliveChatService.MaxRoomsPerCreator, service.ActiveRooms.Count);
        Assert.Equal(HttpStatusCode.Conflict, service.CreateRoomFor(guest, "One more", persistent: false).Status);

        Assert.True(service.CreateRoomFor(Profile("guest2", KliveChatPerms.RoomsManage), "Mine", persistent: false).Result.Success);
    }

    [Fact]
    public void ASuspendedCreator_CannotManageTheirRoomFromTheLobby()
    {
        var service = new KliveChatService();
        var creator = Profile("creator", KliveChatPerms.RoomsManage);
        service.CreateRoomFor(creator, "Mine", persistent: false);
        Assert.True(Assert.Single(service.ListRoomSummaries(creator)).CanManage);
        creator.SuspendedUntilUtc = DateTime.UtcNow.AddDays(1);
        Assert.False(Assert.Single(service.ListRoomSummaries(creator)).CanManage);
    }

    // I0655

    [Fact]
    public void FixedTurnCredentials_AreWithheldUnlessShared()
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var guest = KliveChatIce.Build("turn:relay.example.net:80", null, "owner", "provider-password", "abc", now);
        var stun = Assert.Single(guest);
        Assert.Null(stun.Credential);

        var member = KliveChatIce.Build("turn:relay.example.net:80", null, "owner", "provider-password", "abc", now, shareFixedCredentials: true);
        Assert.Equal("provider-password", member[1].Credential);

        // Secret mode issues per-participant credentials to everyone, guests included.
        Assert.Equal(2, KliveChatIce.Build("turn:relay.example.net:80", "s3cret", null, null, "abc", now).Count);
    }

    [Fact]
    public void AddressKey_GroupsAnIPv6Slash64_AndLeavesIPv4Alone()
    {
        Assert.Equal("203.0.113.7", KliveChatRoom.AddressKey("203.0.113.7"));
        Assert.Equal("203.0.113.7", KliveChatRoom.AddressKey("::ffff:203.0.113.7"));
        Assert.Equal(KliveChatRoom.AddressKey("2001:db8:1:2::1"), KliveChatRoom.AddressKey("2001:db8:1:2:abcd::99"));
        Assert.NotEqual(KliveChatRoom.AddressKey("2001:db8:1:2::1"), KliveChatRoom.AddressKey("2001:db8:1:3::1"));
        Assert.Null(KliveChatRoom.AddressKey(""));
    }
}
