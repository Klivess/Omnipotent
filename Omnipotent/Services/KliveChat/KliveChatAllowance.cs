namespace Omnipotent.Services.KliveChat
{
    /// <summary>
    /// What one seat may still send: a frame and byte bucket for everything inbound, and sliding windows for
    /// chat and media-state broadcasts. The room lends it to a seat and takes it back when the seat goes, so
    /// leaving and rejoining doesn't start afresh. Guarded by the owning room's lock.
    /// </summary>
    internal sealed class KliveChatAllowance
    {
        private readonly Queue<DateTime> recentChats = new();
        private readonly Queue<DateTime> recentMediaStates = new();
        private double inboundFrames = KliveChatRoom.InboundFrameBurst;
        private double inboundBytes = KliveChatRoom.InboundByteBurst;
        private DateTime refilledUtc;
        private DateTime? lastLimitNoticeUtc;

        public KliveChatAllowance(DateTime nowUtc)
        {
            refilledUtc = nowUtc;
        }

        /// <summary>Every inbound frame is charged here before it is parsed.</summary>
        public bool AllowInbound(DateTime nowUtc, int bytes)
        {
            Refill(nowUtc);
            if (inboundFrames < 1 || inboundBytes < bytes) return false;
            inboundFrames -= 1;
            inboundBytes -= bytes;
            return true;
        }

        public bool AllowChat(DateTime nowUtc) => AllowInWindow(recentChats, nowUtc, KliveChatRoom.ChatBurst, KliveChatRoom.ChatWindow);

        /// <summary>A media-state change over this limit is sent later, coalesced (see <see cref="KliveChatParticipant.MediaStatePending"/>).</summary>
        public bool AllowMediaStateBroadcast(DateTime nowUtc) =>
            AllowInWindow(recentMediaStates, nowUtc, KliveChatRoom.MediaStateBurst, KliveChatRoom.MediaStateWindow);

        /// <summary>
        /// Whether to tell the sender it is over the inbound limit. Timed rather than reset by the next accepted
        /// frame: under a steady flood the bucket lets one through every few milliseconds.
        /// </summary>
        public bool AllowLimitNotice(DateTime nowUtc)
        {
            if (lastLimitNoticeUtc is DateTime last && nowUtc - last < KliveChatRoom.LimitNoticeInterval) return false;
            lastLimitNoticeUtc = nowUtc;
            return true;
        }

        /// <summary>No different from a new one, so there is nothing left to remember.</summary>
        public bool IsFull(DateTime nowUtc)
        {
            Refill(nowUtc);
            Trim(recentChats, nowUtc, KliveChatRoom.ChatWindow);
            Trim(recentMediaStates, nowUtc, KliveChatRoom.MediaStateWindow);
            return inboundFrames >= KliveChatRoom.InboundFrameBurst && inboundBytes >= KliveChatRoom.InboundByteBurst
                && recentChats.Count == 0 && recentMediaStates.Count == 0;
        }

        private void Refill(DateTime nowUtc)
        {
            double seconds = Math.Max(0, (nowUtc - refilledUtc).TotalSeconds);
            inboundFrames = Math.Min(KliveChatRoom.InboundFrameBurst, inboundFrames + seconds * KliveChatRoom.InboundFramesPerSecond);
            inboundBytes = Math.Min(KliveChatRoom.InboundByteBurst, inboundBytes + seconds * KliveChatRoom.InboundBytesPerSecond);
            refilledUtc = nowUtc;
        }

        private static bool AllowInWindow(Queue<DateTime> recent, DateTime nowUtc, int burst, TimeSpan window)
        {
            Trim(recent, nowUtc, window);
            if (recent.Count >= burst) return false;
            recent.Enqueue(nowUtc);
            return true;
        }

        private static void Trim(Queue<DateTime> recent, DateTime nowUtc, TimeSpan window)
        {
            while (recent.Count > 0 && nowUtc - recent.Peek() > window) recent.Dequeue();
        }
    }
}
