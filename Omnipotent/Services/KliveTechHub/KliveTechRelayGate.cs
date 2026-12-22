namespace Omnipotent.Services.KliveTechHub
{
    /// <summary>
    /// What callers of the public relay socket may use before one proves it is a hub: a bounded number
    /// of open handshakes, and a bounded number of refusals a minute per address. A hub with an old
    /// token retries every 5 s, which stays under the refusal limit, so it never locks out a second
    /// hub behind the same address.
    /// </summary>
    internal sealed class KliveTechRelayGate
    {
        internal const int MaximumPending = 64;
        internal const int MaximumPendingPerAddress = 8;
        internal const int MaximumRefusalsPerMinute = 30;
        private const int MaximumTrackedAddresses = 4096;
        private static readonly TimeSpan RefusalWindow = TimeSpan.FromMinutes(1);

        internal enum Entry
        {
            Allowed,
            /// <summary>Too many handshakes are open, which need not be this caller's doing.</summary>
            Busy,
            TooManyRefusals
        }

        private readonly object gateLock = new();
        private readonly Dictionary<string, int> pendingByAddress = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (DateTime Since, int Count)> refusalsByAddress =
            new(StringComparer.Ordinal);
        private int pending;

        /// <summary>Opens a handshake. The caller must <see cref="Leave"/> only when this returns Allowed.</summary>
        internal Entry TryEnter(string address, DateTime now)
        {
            lock (gateLock)
            {
                if (refusalsByAddress.TryGetValue(address, out (DateTime Since, int Count) refusals) &&
                    now - refusals.Since < RefusalWindow &&
                    refusals.Count >= MaximumRefusalsPerMinute)
                {
                    return Entry.TooManyRefusals;
                }
                pendingByAddress.TryGetValue(address, out int own);
                if (pending >= MaximumPending || own >= MaximumPendingPerAddress)
                {
                    return Entry.Busy;
                }
                pending++;
                pendingByAddress[address] = own + 1;
                return Entry.Allowed;
            }
        }

        internal void Leave(string address)
        {
            lock (gateLock)
            {
                if (!pendingByAddress.TryGetValue(address, out int own))
                {
                    return;
                }
                pending--;
                if (own <= 1)
                {
                    pendingByAddress.Remove(address);
                }
                else
                {
                    pendingByAddress[address] = own - 1;
                }
            }
        }

        internal void NoteRefusal(string address, DateTime now)
        {
            lock (gateLock)
            {
                if (refusalsByAddress.TryGetValue(address, out (DateTime Since, int Count) refusals) &&
                    now - refusals.Since < RefusalWindow)
                {
                    refusalsByAddress[address] = (refusals.Since, refusals.Count + 1);
                    return;
                }
                if (refusalsByAddress.Count >= MaximumTrackedAddresses)
                {
                    foreach (string stale in refusalsByAddress
                                 .Where(pair => now - pair.Value.Since >= RefusalWindow)
                                 .Select(pair => pair.Key)
                                 .ToList())
                    {
                        refusalsByAddress.Remove(stale);
                    }
                    if (refusalsByAddress.Count >= MaximumTrackedAddresses)
                    {
                        refusalsByAddress.Clear();
                    }
                }
                refusalsByAddress[address] = (now, 1);
            }
        }
    }
}
