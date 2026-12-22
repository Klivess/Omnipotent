using Newtonsoft.Json;

namespace Omnipotent.Services.OmniDefence
{
    /// <summary>
    /// What the request gate needs to judge a caller, kept in a small file beside the database so a
    /// start can read it before the database opens.
    ///
    /// The gate used to know nothing until every IP record had loaded from the database: 53 s on
    /// 11 Nov 2026 and 182 s on 13 Nov, on a process that started about 30 times a week. Until then
    /// every blocked, tarpitted or honeypotted IP was let through and every honeypot route answered
    /// as a plain 404. The file holds only the IPs the gate acts on, the IPs linked to Klives (which
    /// it never acts on) and the honeypot routes, so it reads in milliseconds. The database stays
    /// the truth: once the records have loaded, the file's copy is dropped.
    /// </summary>
    internal static class OmniDefenceGateSnapshot
    {
        public const string FileName = "gate.snapshot.json";

        public sealed class Entry
        {
            [JsonProperty("ip")] public string Ip = "";
            [JsonProperty("s")] public string Status = nameof(IpThreatTracker.IpStatus.Normal);
            /// <summary>Kept only for IPs linked to Klives, the one rank the gate reads.</summary>
            [JsonProperty("r", NullValueHandling = NullValueHandling.Ignore)] public int? Rank;
        }

        public sealed class Contents
        {
            [JsonProperty("v")] public int Version = 1;
            [JsonProperty("ips")] public List<Entry> Ips = new();
            [JsonProperty("honeypots")] public Dictionary<string, string> Honeypots = new(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Statuses the gate acts on. Watch changes nothing at the gate, so it is left out.</summary>
        public static bool ActsAtTheGate(string? status) =>
            status is nameof(IpThreatTracker.IpStatus.Blocked)
                   or nameof(IpThreatTracker.IpStatus.Tarpit)
                   or nameof(IpThreatTracker.IpStatus.Honeypot);

        /// <summary>
        /// The file's text for these records and routes. Sorted, so the same state always gives the
        /// same text and an unchanged gate is never rewritten.
        /// </summary>
        public static string Build(IEnumerable<IpRecord> records, IEnumerable<KeyValuePair<string, string>> honeypots)
        {
            var contents = new Contents();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var rec in records)
            {
                if (rec == null) continue;
                string ip, status;
                int? rank;
                bool klives;
                lock (rec) { ip = rec.Ip; status = rec.Status; rank = rec.AssociatedProfileRank; klives = IpThreatTracker.IsCurrentlyKlives(rec, now); }
                if (string.IsNullOrWhiteSpace(ip) || !(ActsAtTheGate(status) || klives)) continue;
                contents.Ips.Add(new Entry { Ip = ip, Status = status, Rank = klives ? rank : null });
            }
            contents.Ips.Sort((a, b) => string.CompareOrdinal(a.Ip, b.Ip));
            foreach (var kv in honeypots.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                contents.Honeypots[kv.Key] = kv.Value;
            return JsonConvert.SerializeObject(contents);
        }

        /// <summary>Null, with the reason, when the text is not a gate snapshot this version can read.</summary>
        public static Contents? Parse(string json, out string? problem)
        {
            problem = null;
            try
            {
                var contents = JsonConvert.DeserializeObject<Contents>(json);
                if (contents == null) { problem = "the gate snapshot is empty"; return null; }
                if (contents.Version != 1) { problem = $"the gate snapshot is version {contents.Version}, not 1"; return null; }
                contents.Ips ??= new();
                contents.Ips.RemoveAll(e => e == null || string.IsNullOrWhiteSpace(e.Ip));
                contents.Honeypots = new Dictionary<string, string>(contents.Honeypots ?? new(), StringComparer.OrdinalIgnoreCase);
                return contents;
            }
            catch (JsonException ex)
            {
                problem = "the gate snapshot could not be read: " + ex.Message;
                return null;
            }
        }

        /// <summary>Reads the file at <paramref name="path"/>; null, with the reason, when there is none to use.</summary>
        public static Contents? TryRead(string path, out string? text, out string? problem)
        {
            text = null;
            if (!File.Exists(path))
            {
                problem = "no gate snapshot yet (it is written once the IP records have loaded)";
                return null;
            }
            try { text = File.ReadAllText(path); }
            catch (IOException ex) { problem = "the gate snapshot could not be read: " + ex.Message; return null; }
            catch (UnauthorizedAccessException ex) { problem = "the gate snapshot could not be read: " + ex.Message; return null; }
            return Parse(text, out problem);
        }

        /// <summary>Replaces the file in one move, so a crash mid-write leaves the previous copy, never half of one.</summary>
        public static void Write(string path, string json)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + ".tmp";
            File.WriteAllText(temp, json);
            File.Move(temp, path, overwrite: true);
        }
    }
}
