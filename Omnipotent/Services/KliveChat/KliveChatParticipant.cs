using Omnipotent.Profiles;

namespace Omnipotent.Services.KliveChat
{
    /// <summary>
    /// A seat in a room. It outlives any one socket: when a resumable participant's connection drops, the
    /// seat is held for <see cref="KliveChatRoom.ReconnectGrace"/> so a quick reconnect lands back in it and
    /// the other peers keep their media connections. Mutable state is guarded by the owning room's lock.
    /// </summary>
    public sealed class KliveChatParticipant
    {
        private readonly Queue<DateTime> recentChats = new();
        private readonly Queue<DateTime> recentMediaStates = new();
        private double inboundFrames;
        private double inboundBytes;
        private DateTime inboundRefilledUtc;

        public KliveChatParticipant(KliveChatJoinRequest join, string name, DateTime nowUtc)
        {
            Id = join.ParticipantId;
            Name = name;
            UserId = string.IsNullOrWhiteSpace(join.UserId) ? null : join.UserId;
            Rank = join.Rank;
            IdentityKey = join.IdentityKey;
            Resumable = join.Resumable;
            JoinedUtc = nowUtc;
            LastSeenUtc = nowUtc;
            Refresh(join);
        }

        public string Id { get; }
        public string Name { get; internal set; }
        public string? UserId { get; }
        /// <summary>Hierarchy rank: who may moderate whom.</summary>
        public ProfileRank Rank { get; }
        public string IdentityKey { get; }
        public bool Resumable { get; }
        public DateTime JoinedUtc { get; }
        public bool IsGuest => UserId == null;

        public bool HoldsManagePermission { get; private set; }
        public bool HoldsModeratePermission { get; private set; }
        public bool HoldsDeleteAnyPermission { get; private set; }
        public string? IpAddress { get; private set; }
        public int Protocol { get; private set; }

        public bool IsMuted { get; internal set; }
        public bool HasVideo { get; internal set; }
        public bool IsScreenSharing { get; internal set; }
        public bool HasScreenAudio { get; internal set; }

        internal KliveChatConnection? Connection { get; set; }
        internal DateTime? DisconnectedUtc { get; set; }
        internal DateTime LastSeenUtc { get; set; }

        /// <summary>A reconnect re-reads permissions and protocol: they may have changed since the seat was taken.</summary>
        internal void Refresh(KliveChatJoinRequest join)
        {
            HoldsManagePermission = join.HoldsManagePermission;
            HoldsModeratePermission = join.HoldsModeratePermission;
            HoldsDeleteAnyPermission = join.HoldsDeleteAnyPermission;
            IpAddress = join.IpAddress;
            Protocol = join.Protocol;
        }

        /// <summary>Sliding-window rate limit for chat: at most <paramref name="burst"/> messages per <paramref name="window"/>.</summary>
        internal bool AllowChat(DateTime nowUtc, int burst, TimeSpan window) => AllowInWindow(recentChats, nowUtc, burst, window);

        /// <summary>The same limit for media-state broadcasts; a change over it is sent later, coalesced (see <see cref="MediaStatePending"/>).</summary>
        internal bool AllowMediaStateBroadcast(DateTime nowUtc, int burst, TimeSpan window) => AllowInWindow(recentMediaStates, nowUtc, burst, window);

        /// <summary>A media-state change not yet broadcast because of the limit; the room's sweep sends it.</summary>
        internal bool MediaStatePending { get; set; }

        /// <summary>Set when the sender was told it is over the inbound limit, so it is told once, not per dropped frame.</summary>
        internal bool InboundLimitNotified { get; set; }

        private static bool AllowInWindow(Queue<DateTime> recent, DateTime nowUtc, int burst, TimeSpan window)
        {
            while (recent.Count > 0 && nowUtc - recent.Peek() > window) recent.Dequeue();
            if (recent.Count >= burst) return false;
            recent.Enqueue(nowUtc);
            return true;
        }

        /// <summary>
        /// Token buckets for every inbound frame: at most <paramref name="frameBurst"/> frames and <paramref name="byteBurst"/>
        /// bytes at once, refilled at the given rates. Signalling relays are 1:1 but unbounded otherwise.
        /// </summary>
        internal bool AllowInbound(DateTime nowUtc, int bytes, int frameBurst, double framesPerSecond, int byteBurst, double bytesPerSecond)
        {
            if (inboundRefilledUtc == default)
            {
                inboundFrames = frameBurst;
                inboundBytes = byteBurst;
            }
            else
            {
                double seconds = Math.Max(0, (nowUtc - inboundRefilledUtc).TotalSeconds);
                inboundFrames = Math.Min(frameBurst, inboundFrames + seconds * framesPerSecond);
                inboundBytes = Math.Min(byteBurst, inboundBytes + seconds * bytesPerSecond);
            }
            inboundRefilledUtc = nowUtc;
            if (inboundFrames < 1 || inboundBytes < bytes) return false;
            inboundFrames -= 1;
            inboundBytes -= bytes;
            return true;
        }
    }
}
