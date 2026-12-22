using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Omnipotent.Services.OmniDefence
{
    /// <summary>
    /// Generates plausible-but-fake JSON payloads to feed honeypot IPs.
    /// Every value is pseudorandom from the IP alone, the same after a restart, so leaked junk can be
    /// matched to the IP it was served to; only lastSeen also moves with the date, to stay plausible.
    /// </summary>
    public static class JunkPayloadGenerator
    {
        private static readonly string[] FakeNames = new[]
        {
            "Klives", "Marcus", "Elena", "Sasha", "Theo", "Yuri", "Aaron", "Demi", "Rohan", "Skye",
            "Bashir", "Linnea", "Otto", "Hira", "Felix", "Nadia", "Gerald", "Inez", "Laszlo", "Mira"
        };
        private static readonly string[] FakeRoutes = new[]
        {
            "/internal/secrets/getall", "/internal/db/dump", "/internal/admin/keys",
            "/internal/users/sensitive", "/internal/network/topology"
        };

        private const int FullBodyBytes = 65536;
        private const int ShortBodyBytes = 1024;
        internal const int FullBodiesPerWindow = 10;
        private const long WindowSeconds = 600;
        private const int MaxTrackedIps = 10_000;
        private static readonly ConcurrentDictionary<string, (long Window, int Count)> fullBodies = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The body for one trap hit: full-sized for an IP's first few in ten minutes, then the short
        /// opening of the same data, so a scanner looping on a trap cannot spend the server's upload
        /// at 64 KB per tiny request.
        /// </summary>
        public static string GenerateJunkJson(string seedIp) => ForHit(seedIp, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        internal static string ForHit(string seedIp, long nowUtc) =>
            GenerateJunkJson(seedIp, TakeFullBody(IpThreatTracker.NetworkKey(seedIp), nowUtc / WindowSeconds) ? FullBodyBytes : ShortBodyBytes);

        private static bool TakeFullBody(string key, long window)
        {
            if (fullBodies.Count >= MaxTrackedIps && !fullBodies.ContainsKey(key))
            {
                foreach (var kv in fullBodies)
                {
                    if (kv.Value.Window != window) fullBodies.TryRemove(kv);
                }
                if (fullBodies.Count >= MaxTrackedIps) return false;
            }
            return fullBodies.AddOrUpdate(key, (window, 1), (_, cur) => cur.Window == window ? (window, cur.Count + 1) : (window, 1)).Count <= FullBodiesPerWindow;
        }

        public static string GenerateJunkJson(string seedIp, int targetSizeBytes)
        {
            // Not GetHashCode: .NET randomises it per process.
            int seed = BinaryPrimitives.ReadInt32LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(seedIp)));
            var rng = new Random(seed);
            var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
            var invariant = CultureInfo.InvariantCulture; // a decimal comma would make the body invalid JSON
            var sb = new StringBuilder(targetSizeBytes + 1024);
            sb.Append("{\"status\":\"ok\",\"data\":{");
            sb.Append("\"server\":\"omnipotent-prod-edge-7\",");
            sb.Append("\"region\":\"eu-west-1\",");
            sb.Append("\"users\":[");
            bool first = true;
            while (sb.Length < targetSizeBytes - 256)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('{');
                sb.Append(invariant, $"\"id\":{rng.Next(100000, 9999999)},");
                sb.Append($"\"name\":\"{FakeNames[rng.Next(FakeNames.Length)]}\",");
                sb.Append(invariant, $"\"email\":\"user{rng.Next(1, 100000)}@klive.dev\",");
                sb.Append(invariant, $"\"balance\":{rng.NextDouble() * 10000:F2},");
                sb.Append($"\"sessionToken\":\"{Convert.ToHexString(BitConverter.GetBytes(rng.NextInt64()))}\",");
                sb.Append(invariant, $"\"lastSeen\":{today.AddMinutes(-rng.Next(0, 5000)).ToUnixTimeSeconds()},");
                sb.Append($"\"role\":\"{(rng.NextDouble() < 0.05 ? "admin" : "user")}\"");
                sb.Append('}');
            }
            sb.Append("],\"hints\":[");
            for (int i = 0; i < 5; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append($"\"{FakeRoutes[rng.Next(FakeRoutes.Length)]}\"");
            }
            sb.Append("]}}");
            return sb.ToString();
        }
    }
}
