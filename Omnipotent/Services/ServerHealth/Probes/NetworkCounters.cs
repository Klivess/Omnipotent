using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.ServerHealth.Probes
{
    /// <summary>Traffic through the real network cards since the call before, and how much of it had to be sent twice.</summary>
    internal sealed class NetworkCounters : IDisposable
    {
        // Listing costs far more than reading (the server has some fifty interfaces, nearly all of them filter
        // layers), so it is done when Windows says an address changed, and now and then in case it did not say.
        private static readonly TimeSpan ListAtMost = TimeSpan.FromMinutes(1), ListAtLeast = TimeSpan.FromMinutes(10);
        /// <summary>Below this many segments one lost packet would read as an alarming percentage.</summary>
        private const int EnoughToJudge = 100;

        private sealed class Adapter
        {
            public required NetworkInterface Interface;
            public long In, Out, At;
            public bool Known;
        }

        private List<Adapter> adapters = new();
        private long listedAt;
        private volatile bool changed;
        private (uint Sent, uint Resent)? lastTcp;

        public NetworkCounters() => NetworkChange.NetworkAddressChanged += OnChanged;

        private void OnChanged(object? sender, EventArgs e) => changed = true;

        /// <summary>Null on the first call.</summary>
        public NetworkNow? Read()
        {
            var age = listedAt == 0 ? TimeSpan.MaxValue : Stopwatch.GetElapsedTime(listedAt);
            if (age > ListAtLeast || (changed && age > ListAtMost)) List();

            var result = new NetworkNow();
            bool compared = false;
            if (adapters.Count == 0)
            {
                // A machine whose only card is a virtual one: its traffic is not known, which is not the same as none.
                result.InMBPerSec = result.OutMBPerSec = double.NaN;
                compared = lastTcp != null;
            }
            foreach (var adapter in adapters)
            {
                IPInterfaceStatistics now;
                try
                {
                    now = adapter.Interface.GetIPStatistics();
                }
                catch (NetworkInformationException)
                {
                    changed = true;
                    adapter.Known = false;
                    continue;
                }
                long at = Stopwatch.GetTimestamp();
                if (adapter.Known)
                {
                    double seconds = Stopwatch.GetElapsedTime(adapter.At, at).TotalSeconds;
                    var reading = new AdapterNow
                    {
                        Name = adapter.Interface.Name,
                        Description = adapter.Interface.Description,
                        SpeedMbps = Math.Max(0, adapter.Interface.Speed / 1e6),
                        InMBPerSec = Math.Max(0, now.BytesReceived - adapter.In) / seconds / (1024 * 1024),
                        OutMBPerSec = Math.Max(0, now.BytesSent - adapter.Out) / seconds / (1024 * 1024),
                        Errors = now.IncomingPacketsWithErrors + now.OutgoingPacketsWithErrors,
                    };
                    result.InMBPerSec += reading.InMBPerSec;
                    result.OutMBPerSec += reading.OutMBPerSec;
                    result.Adapters.Add(reading);
                    compared = true;
                }
                (adapter.In, adapter.Out, adapter.At, adapter.Known) = (now.BytesReceived, now.BytesSent, at, true);
            }

            var all = IPGlobalProperties.GetIPGlobalProperties();
            var v4 = all.GetTcpIPv4Statistics();
            var v6 = all.GetTcpIPv6Statistics();
            result.Connections = (int)(v4.CurrentConnections + v6.CurrentConnections);
            // Windows keeps these as 32-bit counters that wrap within days on a busy server.
            var tcp = (Sent: unchecked((uint)(v4.SegmentsSent + v6.SegmentsSent)), Resent: unchecked((uint)(v4.SegmentsResent + v6.SegmentsResent)));
            if (lastTcp is { } before) result.ResentPct = ResentPct(unchecked(tcp.Sent - before.Sent), unchecked(tcp.Resent - before.Resent));
            lastTcp = tcp;
            return compared ? result : null;
        }

        internal static double? ResentPct(uint sent, uint resent) => sent < EnoughToJudge ? null : Math.Min(100, 100.0 * resent / sent);

        private void List()
        {
            listedAt = Stopwatch.GetTimestamp();
            changed = false;
            var before = adapters;
            var listed = new List<Adapter>();
            foreach (var card in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (card.OperationalStatus != OperationalStatus.Up || card.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                if (IsFilterLayer(card.Name) || IsVirtualAdapter(card.Name, card.Description, card.NetworkInterfaceType)) continue;
                var adapter = new Adapter { Interface = card };
                if (before.Find(a => a.Interface.Id == card.Id) is { Known: true } same)
                    (adapter.In, adapter.Out, adapter.At, adapter.Known) = (same.In, same.Out, same.At, true);
                listed.Add(adapter);
            }
            adapters = listed;
        }

        public void Dispose() => NetworkChange.NetworkAddressChanged -= OnChanged;

        /// <summary>For those that pose as an ordinary card. "Multiplexor" is several cards joined into one by Windows.</summary>
        private static readonly string[] VirtualMarkers =
            ["vEthernet", "vSwitch", "Hyper-V", "Virtual", "WSL", "Docker", "VMware", "VirtualBox", "TAP-", "VPN", "WireGuard", "Tailscale", "Loopback", "Pseudo", "Teredo", "ISATAP", "Miniport", "Multiplexor"];
        /// <summary>What most VPN programs' adapters say they are. .NET has no name for it.</summary>
        private const NetworkInterfaceType PurelyVirtual = (NetworkInterfaceType)53;

        /// <summary>Virtual switches and tunnels carry the same packets as the card behind them.</summary>
        internal static bool IsVirtualAdapter(string? name, string? description, NetworkInterfaceType type)
        {
            if (type is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel or PurelyVirtual) return true;
            string text = $"{name} {description}";
            return VirtualMarkers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>One filter driver on another adapter ("Ethernet-QoS Packet Scheduler-0000"): that adapter's traffic a second time.</summary>
        internal static bool IsFilterLayer(string? name) => name != null && FilterLayerName.IsMatch(name);

        private static readonly Regex FilterLayerName = new(@"-[^-]+-\d{4}$", RegexOptions.Compiled);
    }
}
