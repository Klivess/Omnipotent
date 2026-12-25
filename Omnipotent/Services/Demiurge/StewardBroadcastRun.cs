using System.Diagnostics;
using Omnipotent.Service_Manager;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>Where one Steward is in a broadcast.</summary>
    public enum StewardBroadcastState
    {
        Waiting,
        Sending,
        /// <summary>Its Commander has the message in a running wake, or woke for it.</summary>
        Delivered,
        /// <summary>Saved; the Commander reads it when it next wakes.</summary>
        Deferred,
        Rejected,
    }

    /// <summary>One Steward's line in the progress of a broadcast.</summary>
    public sealed record StewardBroadcastRecipient(string StewardID, string Name, StewardBroadcastState State, string? Reason, double? Ms);

    /// <summary>A broadcast as it stands now.</summary>
    public sealed record StewardBroadcastProgress(string BroadcastID, bool Pending, DateTime StartedAt, DateTime? FinishedAt,
        int Total, int Done, int Delivered, int Deferred, int Rejected, int Skipped, IReadOnlyList<StewardBroadcastRecipient> Recipients);

    /// <summary>
    /// One message on its way to every Steward, with what has happened to it at each.
    ///
    /// Reaching one Steward is around a dozen writes that are each flushed to the disk, plus the wait for the
    /// locks its running agents hold. One Steward after the other, the request stayed open for the sum of all
    /// that and the page could show nothing until the end. The locks are per Steward, so the Stewards are sent
    /// to side by side, and a slow one delays only itself.
    /// </summary>
    public sealed class StewardBroadcastRun
    {
        internal const int MaxAtOnce = 8;

        private sealed class Line
        {
            public required string StewardID { get; init; }
            public required string Name { get; init; }
            public StewardBroadcastState State;
            public double? Ms;
            public IReadOnlyList<StewardCommandReceipt> Receipts = Array.Empty<StewardCommandReceipt>();
        }

        private readonly object sync = new();
        private readonly List<Line> lines = new();
        private readonly List<StewardCommandReceipt> skipped = new();
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int next;
        private int done;
        private DateTime? finishedAt;

        public string BroadcastID { get; }
        public DateTime StartedAt { get; } = DateTime.UtcNow;

        /// <summary>Ends when every Steward has been sent to. Never faults: a Steward that could not be reached is a rejected receipt.</summary>
        public Task Completion => completion.Task;

        public StewardBroadcastRun(string broadcastID, IEnumerable<Steward> stewards)
        {
            BroadcastID = broadcastID;
            foreach (var steward in stewards)
            {
                if (steward.Status is StewardStatus.Completed or StewardStatus.Archived)
                    skipped.Add(new StewardCommandReceipt
                    {
                        StewardID = steward.StewardID, BatchID = broadcastID, Status = "rejected", Reason = $"Steward is {steward.Status}.",
                    });
                else
                    lines.Add(new Line { StewardID = steward.StewardID, Name = string.IsNullOrWhiteSpace(steward.Name) ? "Untitled" : steward.Name });
            }
        }

        /// <summary>Starts sending and returns at once.</summary>
        /// <param name="send">Sends to one Steward. Called from several threads, once per Steward.</param>
        internal void Start(Func<string, IReadOnlyList<StewardCommandReceipt>> send, Action<Exception, string>? failed = null)
        {
            if (lines.Count == 0)
            {
                finishedAt = DateTime.UtcNow;
                completion.TrySetResult();
                return;
            }
            // Own threads: the sends block on the disk and on locks, and on a server whose pool is busy, work
            // queued there starts late. Nothing ambient (request trace, response-cache scope) goes along.
            Action work = WorkMeter.Carry(() => SendWhileAnyWait(send, failed));
            for (int i = 0; i < Math.Min(MaxAtOnce, lines.Count); i++)
                new Thread(() => work()) { IsBackground = true, Name = "Demiurge broadcast" }.UnsafeStart();
        }

        private void SendWhileAnyWait(Func<string, IReadOnlyList<StewardCommandReceipt>> send, Action<Exception, string>? failed)
        {
            while (true)
            {
                Line line;
                lock (sync)
                {
                    if (next >= lines.Count) return;
                    line = lines[next++];
                    line.State = StewardBroadcastState.Sending;
                }
                long start = Stopwatch.GetTimestamp();
                IReadOnlyList<StewardCommandReceipt> receipts;
                try { receipts = send(line.StewardID); }
                catch (Exception ex)
                {
                    // One Steward whose files cannot be written must not cost the others the message.
                    try { failed?.Invoke(ex, line.StewardID); } catch { }
                    receipts = new[]
                    {
                        new StewardCommandReceipt
                        {
                            StewardID = line.StewardID, BatchID = BroadcastID, Status = "rejected", Reason = $"It could not be sent: {ex.Message}",
                        },
                    };
                }
                bool last;
                lock (sync)
                {
                    line.Receipts = receipts;
                    line.Ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    line.State = StateOf(receipts);
                    last = ++done == lines.Count;
                    if (last) finishedAt = DateTime.UtcNow;
                }
                if (last) completion.TrySetResult();
            }
        }

        /// <summary>The Commander answers for its Steward, so its receipt is the Steward's.</summary>
        private static StewardBroadcastState StateOf(IReadOnlyList<StewardCommandReceipt> receipts) =>
            receipts.LastOrDefault(r => string.Equals(r.TargetAgentID, "commander", StringComparison.OrdinalIgnoreCase))?.Status switch
            {
                "delivered" => StewardBroadcastState.Delivered,
                "deferred" or "accepted" => StewardBroadcastState.Deferred,
                _ => StewardBroadcastState.Rejected,
            };

        /// <summary>The receipts so far, in the order of the Steward list, those of skipped Stewards last.</summary>
        public IReadOnlyList<StewardCommandReceipt> Receipts()
        {
            lock (sync) return lines.SelectMany(line => line.Receipts).Concat(skipped).ToList();
        }

        public StewardBroadcastProgress Describe()
        {
            lock (sync)
            {
                int Count(StewardBroadcastState state) => lines.Count(line => line.State == state);
                return new StewardBroadcastProgress(BroadcastID, finishedAt == null, StartedAt, finishedAt, lines.Count, done,
                    Count(StewardBroadcastState.Delivered), Count(StewardBroadcastState.Deferred), Count(StewardBroadcastState.Rejected), skipped.Count,
                    lines.Select(line => new StewardBroadcastRecipient(line.StewardID, line.Name, line.State,
                        line.Receipts.FirstOrDefault(r => r.Status == "rejected")?.Reason, line.Ms)).ToList());
            }
        }
    }
}
