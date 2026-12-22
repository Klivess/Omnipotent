using System.Text;

namespace Omnipotent.Services.OmniDefence
{
    /// <summary>
    /// How many Discord alerts OmniDefence sends one by one. Each IP alerts at most a few times, but
    /// a scan spread over thousands of addresses sent thousands of messages, which can rate-limit
    /// KliveBot and hold up every other service's alerts. Each kind of alert has its own hourly
    /// allowance, so a flood of new addresses never hides an escalation; what is over it is counted
    /// and reported in one digest when the hour ends.
    /// </summary>
    internal sealed class OmniDefenceAlertBudget
    {
        public enum Kind { NewAttacker, Escalation, Block }

        public const int PerKind = 10;
        public static readonly TimeSpan Window = TimeSpan.FromHours(1);
        private const int IpsNamed = 10;

        private readonly object gate = new();
        private readonly Dictionary<Kind, int> sent = new();
        private readonly Dictionary<Kind, int> held = new();
        private readonly List<string> heldIps = new();
        private DateTime windowEnd = DateTime.MinValue;
        private DateTime digestDue;

        /// <summary>True when this alert may be sent on its own; otherwise it is counted for the digest.</summary>
        public bool TryTake(Kind kind, string ip, DateTime nowUtc)
        {
            lock (gate)
            {
                if (nowUtc >= windowEnd)
                {
                    windowEnd = nowUtc + Window;
                    sent.Clear();
                }
                int used = sent.GetValueOrDefault(kind);
                if (used < PerKind)
                {
                    sent[kind] = used + 1;
                    return true;
                }
                if (held.Count == 0) digestDue = windowEnd;
                held[kind] = held.GetValueOrDefault(kind) + 1;
                if (heldIps.Count < IpsNamed && !heldIps.Contains(ip)) heldIps.Add(ip);
                return false;
            }
        }

        /// <summary>The digest of the alerts held back, once their hour is over; null when there is none to send.</summary>
        public (string Title, string Body)? TakeDigest(DateTime nowUtc)
        {
            lock (gate)
            {
                if (held.Count == 0 || nowUtc < digestDue) return null;
                int total = held.Values.Sum();
                var body = new StringBuilder($"Over {PerKind} alerts of a kind in an hour, so the rest were not sent one by one:\n");
                Line(Kind.NewAttacker, "new attacker", "new attackers");
                Line(Kind.Escalation, "escalation", "escalations");
                Line(Kind.Block, "blocked IP", "blocked IPs");
                body.Append("**First IPs:** ").Append(string.Join(", ", heldIps.Select(ip => $"`{ip}`")));
                body.Append("\nThe OmniDefence page lists them all.");
                held.Clear();
                heldIps.Clear();
                return ($"OmniDefence: {total} more alert{(total == 1 ? "" : "s")} in the last hour", body.ToString());

                void Line(Kind kind, string one, string many)
                {
                    int count = held.GetValueOrDefault(kind);
                    if (count > 0) body.Append($"**{count}** {(count == 1 ? one : many)}\n");
                }
            }
        }
    }
}
