using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniDefence.Fingerprint;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Omnipotent.Services.OmniDefence
{
    /// <summary>
    /// In-memory cache of IP records keyed by IP. Hot-path lookups for the
    /// request pipeline; persists writes back to <see cref="OmniDefenceStore"/>.
    /// A public IPv6 address is keyed by its /64 (<see cref="NetworkKey"/>).
    /// </summary>
    public class IpThreatTracker
    {
        public enum IpStatus
        {
            Normal,
            Watch,
            Blocked,
            Tarpit,
            Honeypot
        }

        public enum GateDecision
        {
            Allow,
            Block,
            Tarpit,
            Honeypot
        }

        private readonly OmniDefenceStore store;
        private readonly ConcurrentDictionary<string, IpRecord> cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, ConcurrentQueue<long>> recentAuthFailures = new(StringComparer.OrdinalIgnoreCase);
        // IPs whose in-memory record has changed since the last persist. Only these get
        // written back on flush, so a large mostly-idle cache no longer re-persists every
        // record on every startup/flush (which used to hold the DB lock for many minutes).
        private readonly ConcurrentDictionary<string, byte> dirty = new(StringComparer.OrdinalIgnoreCase);

        // What the gate knows before the records load: read from a small file before the database
        // opens (OmniDefenceGateSnapshot). Dropped once LoadAsync has filled the cache, after which
        // the records alone decide. Never put into the cache: those IPs have no record to show yet.
        private volatile IReadOnlyDictionary<string, OmniDefenceGateSnapshot.Entry>? preloadedGate;
        private volatile bool loaded;

        /// <summary>The profile rank that makes an IP Klives's: the gate never acts on it.</summary>
        public const int KlivesRank = 5;

        /// <summary>
        /// How long a profile seen on an IP vouches for it. Addresses are shared and re-assigned: a
        /// link that never lapsed left a hotel's or mobile carrier's IP exempt from every block, trap
        /// and score for whoever used it after one Klives login.
        /// </summary>
        public static readonly TimeSpan ProfileLinkWindow = TimeSpan.FromDays(7);

        /// <summary>Whether a profile was seen on this IP recently enough to vouch for it. Caller holds lock(rec).</summary>
        public static bool HasCurrentProfile(IpRecord rec, long nowUtc) =>
            !string.IsNullOrWhiteSpace(rec.AssociatedProfileId)
            && rec.AssociatedProfileLastSeenUtc is long seen && nowUtc - seen <= (long)ProfileLinkWindow.TotalSeconds;

        /// <summary>Whether that profile is Klives's. Caller holds lock(rec).</summary>
        public static bool IsCurrentlyKlives(IpRecord rec, long nowUtc) =>
            rec.AssociatedProfileRank >= KlivesRank && HasCurrentProfile(rec, nowUtc);

        /// <summary>
        /// The key an address is judged under. One subscriber holds a whole IPv6 /64 and can use a new
        /// address for every request, so public IPv6 is keyed by its /64, written as that network's
        /// first address; everything else is keyed as it is.
        /// </summary>
        public static string NetworkKey(string ip)
        {
            if (string.IsNullOrEmpty(ip) || !ip.Contains(':') || !IPAddress.TryParse(ip, out var address)) return ip;
            if (address.IsIPv4MappedToIPv6) return address.MapToIPv4().ToString();
            if (address.AddressFamily != AddressFamily.InterNetworkV6 || IpIntelService.IsPrivate(address)) return ip;
            byte[] bytes = address.GetAddressBytes();
            Array.Clear(bytes, 8, 8);
            return new IPAddress(bytes).ToString();
        }

        /// <summary>
        /// SQL condition matching the <c>ip</c> column against every address of the /64 a public IPv6
        /// address is judged under, its key included; null for any other address, which has only its
        /// own rows. Records and IP events are kept under the key, but the request and sign-in logs keep
        /// each caller's full address, so "ip = $ip" finds none of them for a record opened by its key.
        /// Ranges on the text, so an index on ip serves them.
        /// </summary>
        internal static string? NetworkFilterSql(string? ip, IDictionary<string, object?> parameters)
        {
            if (string.IsNullOrEmpty(ip) || !IPAddress.TryParse(NetworkKey(ip), out var network)
                || network.AddressFamily != AddressFamily.InterNetworkV6 || IpIntelService.IsPrivate(network)) return null;
            byte[] bytes = network.GetAddressBytes();
            var groups = new string[4];
            for (int i = 0; i < 4; i++) groups[i] = ((bytes[i * 2] << 8) | bytes[i * 2 + 1]).ToString("x");
            if (groups[0] == "0") return null; // ::/16 is not assigned to anyone

            var ranges = new List<string>();
            void StartingWith(string prefix, string extra = "")
            {
                string from = "$net" + ranges.Count, to = from + "End";
                parameters[from] = prefix;
                parameters[to] = prefix[..^1] + ";"; // the character after ':'
                ranges.Add($"(ip >= {from} AND ip < {to}{extra})");
            }
            StartingWith(string.Join(':', groups) + ":");
            // The shortened forms, where "::" stands for zeros that begin inside the network's four groups.
            if (groups[3] == "0")
            {
                int zerosFrom = 3;
                while (groups[zerosFrom - 1] == "0") zerosFrom--;
                // Five groups after "a::" leave it only two zeros: the fourth group is then not zero.
                StartingWith(string.Join(':', groups[..zerosFrom]) + "::", zerosFrom == 1 ? " AND ip NOT GLOB '*::*:*:*:*:*'" : "");
            }
            else if (groups[1] == "0" && groups[2] == "0")
            {
                StartingWith($"{groups[0]}::{groups[3]}:", " AND ip GLOB '*::*:*:*:*:*'");
            }
            return "(" + string.Join(" OR ", ranges) + ")";
        }

        /// <summary>Whether every stored IP record has loaded. Until then only the preloaded gate is known.</summary>
        public bool Loaded => loaded;

        // Tunables (overridable from OmniDefence service via Set* methods).
        public int AutoWatchScore { get; set; } = 50;
        public int AutoBlockScore { get; set; } = 200;
        public int FirstAlertThreshold { get; set; } = 1;       // alert on first unauth
        public int Escalation2Threshold { get; set; } = 50;
        public int Escalation3Threshold { get; set; } = 200;

        /// <summary>
        /// Raised (outside the record lock) when score-based auto-escalation changes an IP's status:
        /// (record, previous status, new status). These transitions used to leave no event behind.
        /// </summary>
        public Action<IpRecord, string, string>? AutoEscalated { get; set; }

        /// <summary>
        /// Classes that say a person (or Klives) is behind the IP: a Klives-rank profile, or input
        /// events from the browser beacon. They keep alerts quiet. Only Owner is exempt from score
        /// escalation: the beacon is public and its input counts come from the client, so Human can be
        /// forged and only raises the scores that escalate (<see cref="HumanLeniency"/>).
        /// </summary>
        public static bool IsProvenPerson(string? classification) =>
            classification is "Owner" or "Human";

        /// <summary>How much more score a Human-class IP may collect before it is watched or blocked.</summary>
        internal const int HumanLeniency = 2;
        private const double MaxThreatScore = 1000;

        /// <summary>The score at which <paramref name="threshold"/> applies to this IP. Never past the score's ceiling, or it could not be reached.</summary>
        private static double ThresholdFor(IpRecord rec, int threshold) =>
            rec.Classification == nameof(IpClass.Human)
                ? Math.Max(threshold, Math.Min(threshold * (double)HumanLeniency, MaxThreatScore))
                : threshold;

        public IpThreatTracker(OmniDefenceStore store)
        {
            this.store = store;
        }

        /// <summary>Loads every IP record into the cache and says what the read cost (start-up reports it).</summary>
        public async Task<OmniDefenceStore.ReadCost> LoadAsync()
        {
            var (all, cost) = await store.LoadAllIpRecordsMeasuredAsync();
            bool exemptScoresDropped = await store.GetSettingAsync(ExemptScoresDroppedKey) != null;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // Rows written when every IPv6 address had its own record fold into their /64's.
            var networks = new Dictionary<string, IpRecord>(StringComparer.OrdinalIgnoreCase);
            var folded = new List<string>();
            foreach (var r in all)
            {
                string key = NetworkKey(r.Ip);
                bool renamed = !string.Equals(key, r.Ip, StringComparison.OrdinalIgnoreCase);
                if (renamed)
                {
                    folded.Add(r.Ip);
                    r.Ip = key;
                }
                // A row still under a full IPv6 address is as old as those the setting stands for.
                bool dropped = (renamed || !exemptScoresDropped) && DropScoreFromPermanentLink(r, now);
                bool shared = networks.TryGetValue(key, out var other);
                networks[key] = shared ? Fold(other!, r) : r;
                if (renamed || shared || dropped) MarkDirty(key);
            }
            foreach (var (key, r) in networks) cache[key] = r;
            lock (foldedRows) foldedRows.AddRange(folded);
            // The database is the truth: an IP the file still had as blocked, but which was unblocked
            // after the file was last written, is judged by its record from here on.
            loaded = true;
            preloadedGate = null;
            if (!exemptScoresDropped)
            {
                try
                {
                    // Scores first: a crash between the two only repeats the pass.
                    await PersistAllDirtyAsync();
                    await store.SetSettingAsync(ExemptScoresDroppedKey, now.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                catch { /* the records have loaded and stay flagged for the next flush; a start must not fail over this */ }
            }
            return cost;
        }

        /// <summary>od_settings key, set once <see cref="DropScoreFromPermanentLink"/> has run over the stored records.</summary>
        internal const string ExemptScoresDroppedKey = "permanent_link_scores_dropped";

        /// <summary>
        /// For records written when a profile link never lapsed: requests kept adding score long after
        /// the profile was last seen, with the IP exempt all the while, so the date of the last request
        /// does not show that the score is exempt. Returns true if it dropped one.
        /// </summary>
        private static bool DropScoreFromPermanentLink(IpRecord rec, long nowUtc)
        {
            if (rec.ThreatScore <= 0 || string.IsNullOrWhiteSpace(rec.AssociatedProfileId) || HasCurrentProfile(rec, nowUtc)) return false;
            if (rec.Status != nameof(IpStatus.Normal) && rec.Status != nameof(IpStatus.Watch)) return false;
            rec.ThreatScore = 0;
            return true;
        }

        // Stored rows whose address now belongs to a /64 record; removed by the next EvictIdleAsync,
        // once that record has been written.
        private readonly List<string> foldedRows = new();

        /// <summary>
        /// One record for two of the same network: the later one, with the stricter status and the
        /// higher counts. Highest, not summed, so folding the same rows again changes nothing.
        /// </summary>
        private static IpRecord Fold(IpRecord a, IpRecord b)
        {
            var (rec, older) = a.LastSeen >= b.LastSeen ? (a, b) : (b, a);
            if (Severity(older.Status) > Severity(rec.Status))
            {
                rec.Status = older.Status;
                rec.LastBlockReason = older.LastBlockReason;
            }
            rec.FirstSeen = Math.Min(rec.FirstSeen, older.FirstSeen);
            rec.TotalRequests = Math.Max(rec.TotalRequests, older.TotalRequests);
            rec.SuccessfulRequests = Math.Max(rec.SuccessfulRequests, older.SuccessfulRequests);
            rec.UnauthAttempts = Math.Max(rec.UnauthAttempts, older.UnauthAttempts);
            rec.DenyCount = Math.Max(rec.DenyCount, older.DenyCount);
            rec.ThreatScore = Math.Max(rec.ThreatScore, older.ThreatScore);
            rec.FirstAlertedUtc ??= older.FirstAlertedUtc;
            rec.LastAlertedUtc ??= older.LastAlertedUtc;
            rec.EscalationLevel = Math.Max(rec.EscalationLevel, older.EscalationLevel);
            if (string.IsNullOrWhiteSpace(rec.Notes)) rec.Notes = older.Notes;
            if ((older.AssociatedProfileLastSeenUtc ?? 0) > (rec.AssociatedProfileLastSeenUtc ?? 0))
            {
                rec.AssociatedProfileId = older.AssociatedProfileId;
                rec.AssociatedProfileName = older.AssociatedProfileName;
                rec.AssociatedProfileRank = older.AssociatedProfileRank;
                rec.AssociatedProfileLastSeenUtc = older.AssociatedProfileLastSeenUtc;
            }
            return rec;
        }

        /// <summary>
        /// Gives the gate what it needs before the records load: the statuses it acts on and the IPs
        /// linked to Klives. Ignored once the records have loaded. Returns how many IPs it holds.
        /// </summary>
        internal int PreloadGate(IEnumerable<OmniDefenceGateSnapshot.Entry> entries)
        {
            if (loaded) return 0;
            var map = new Dictionary<string, OmniDefenceGateSnapshot.Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                if (entry == null || string.IsNullOrWhiteSpace(entry.Ip)) continue;
                string key = NetworkKey(entry.Ip);
                if (!map.TryGetValue(key, out var had) || Severity(entry.Status) > Severity(had.Status)) map[key] = entry;
            }
            if (!loaded) preloadedGate = map;
            return map.Count;
        }

        /// <summary>The preloaded gate entry for an IP, while the records are still loading.</summary>
        private OmniDefenceGateSnapshot.Entry? Preloaded(string ip) =>
            !loaded && preloadedGate is { } early && early.TryGetValue(NetworkKey(ip), out var entry) ? entry : null;

        /// <summary>Audit-row ids covered by one read of a profile-link pass, so no read holds the background read slot for long.</summary>
        internal const int ProfileLinkSpan = 5_000;

        /// <summary>What one pass covered: audit rows with ids in (FromId, ThroughId], and how many of them carried a profile.</summary>
        public sealed record ProfileLinkPass(long FromId, long ThroughId, long RowsRead);

        /// <summary>
        /// Links each IP to the profile that last used it, from the audit rows added since the
        /// previous pass. Requests link their own IP as they arrive, so this only recovers what a
        /// crash left unflushed. It reads the log in the order it is stored, from a watermark: the
        /// first pass on a database reads the whole log once, every later pass only the new rows.
        /// Call after <see cref="LoadAsync"/>; safe to run beside live traffic.
        /// </summary>
        public async Task<ProfileLinkPass> CatchUpProfileLinksAsync(int span = ProfileLinkSpan, CancellationToken cancellationToken = default)
        {
            var invariant = System.Globalization.CultureInfo.InvariantCulture;
            long through = await store.MaxRequestIdAsync();
            long from = long.TryParse(await store.GetSettingAsync(OmniDefenceStore.ProfileLinkWatermarkKey),
                System.Globalization.NumberStyles.Integer, invariant, out long saved) && saved > 0 ? saved : 0;
            if (from > through) from = 0; // the log was rebuilt under a kept settings table

            long rows = 0;
            for (long after = from; after < through;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long upTo = Math.Min(after + Math.Max(1, span), through);
                foreach (var row in await store.ReadProfileLinkRowsAsync(after, upTo))
                {
                    if (string.IsNullOrWhiteSpace(row.Ip) || string.IsNullOrWhiteSpace(row.ProfileId)) continue;
                    LinkProfile(GetOrCreate(row.Ip), row.ProfileId, row.ProfileName, row.ProfileRank, row.UtcTs);
                    rows++;
                }
                after = upTo;
                // Links first, watermark second: a crash between the two re-reads a span, never skips one.
                await PersistAllDirtyAsync();
                await store.SetSettingAsync(OmniDefenceStore.ProfileLinkWatermarkKey, after.ToString(invariant));
            }
            return new ProfileLinkPass(from, through, rows);
        }

        public IpRecord GetOrCreate(string ip)
        {
            return cache.GetOrAdd(NetworkKey(ip), key =>
            {
                // A brand-new IP must be persisted at least once.
                MarkDirty(key);
                return new IpRecord
                {
                    Ip = key,
                    FirstSeen = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    LastSeen = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Status = nameof(IpStatus.Normal)
                };
            });
        }

        /// <summary>Flags an IP's record as needing to be written back on the next flush.</summary>
        public void MarkDirty(string? ip)
        {
            if (!string.IsNullOrEmpty(ip)) dirty[NetworkKey(ip)] = 0;
        }

        /// <summary>Flags a changed record, and puts it back if <see cref="EvictIdleAsync"/> dropped it between the caller getting it and changing it.</summary>
        private void MarkChanged(IpRecord rec)
        {
            cache.TryAdd(rec.Ip, rec);
            MarkDirty(rec.Ip);
        }

        public IpRecord? Get(string ip) => cache.TryGetValue(NetworkKey(ip), out var r) ? r : null;

        public IEnumerable<IpRecord> All() => cache.Values;

        /// <summary>
        /// Pre-dispatch decision based on current IP record status.
        /// </summary>
        public GateDecision Evaluate(string ip)
        {
            string? status = Get(ip) is { } rec ? rec.Status : Preloaded(ip)?.Status;
            return status switch
            {
                nameof(IpStatus.Blocked) => GateDecision.Block,
                nameof(IpStatus.Tarpit) => GateDecision.Tarpit,
                nameof(IpStatus.Honeypot) => GateDecision.Honeypot,
                _ => GateDecision.Allow
            };
        }

        /// <summary>
        /// Records an auth failure for this IP now and returns how many failures
        /// fall within the rolling window (including this one). In-memory only —
        /// resets on restart, which is acceptable: its purpose is deciding whether
        /// a failing caller gets a fast 403 or an escalating tarpit.
        /// </summary>
        public int RecordAuthFailureAndCount(string ip, TimeSpan window)
        {
            if (string.IsNullOrEmpty(ip)) return 0;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long cutoff = now - (long)window.TotalSeconds;
            var queue = recentAuthFailures.GetOrAdd(NetworkKey(ip), _ => new ConcurrentQueue<long>());
            queue.Enqueue(now);
            // Prune expired entries and cap length so a hammering scanner can't grow memory.
            while (queue.TryPeek(out long oldest) && (oldest < cutoff || queue.Count > 100))
            {
                if (!queue.TryDequeue(out _)) break;
            }
            return queue.Count;
        }

        /// <summary>
        /// Records the outcome of a request for threat scoring purposes.
        /// Returns the updated record (post-mutation).
        /// </summary>
        public IpRecord RecordOutcome(string ip, RequestOutcome outcome)
        {
            var rec = GetOrCreate(ip);
            string? before, after;
            lock (rec)
            {
                before = rec.Status;
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                DropScoreOfLapsedLink(rec, now);
                rec.LastSeen = now;
                rec.TotalRequests++;
                switch (outcome)
                {
                    case RequestOutcome.Success:
                        rec.SuccessfulRequests++;
                        rec.ThreatScore = Math.Max(0, rec.ThreatScore - 0.1);
                        break;
                    case RequestOutcome.UnauthRoute:
                        rec.UnauthAttempts++;
                        rec.DenyCount++;
                        rec.ThreatScore += 5;
                        break;
                    case RequestOutcome.InsufficientClearance:
                        rec.UnauthAttempts++;
                        rec.DenyCount++;
                        rec.ThreatScore += 8;
                        break;
                    case RequestOutcome.InvalidPassword:
                        rec.UnauthAttempts++;
                        rec.DenyCount++;
                        rec.ThreatScore += 10;
                        break;
                    case RequestOutcome.WebsiteNoProfile:
                        // The KM website's own traffic for a visitor with no (or an expired) session:
                        // its logged-out page guard and stale tabs. At +15 it outweighed a wrong
                        // password and auto-blocked share-link guests after 14 calls.
                        rec.UnauthAttempts++;
                        rec.DenyCount++;
                        rec.ThreatScore += 3;
                        break;
                    case RequestOutcome.IncorrectMethod:
                        rec.DenyCount++;
                        rec.ThreatScore += 1;
                        break;
                    case RequestOutcome.NotFound:
                        rec.ThreatScore += 0.5;
                        break;
                    case RequestOutcome.Probe:
                        // /.env, /.git/config, wp-login.php...: KliveAPI serves none of these, so each
                        // one is an exploit probe, not a typo. With the one-off VulnScanner class delta,
                        // about 14 reach the auto-block score (at +0.5 it took ~320).
                        rec.ThreatScore += 12;
                        break;
                    case RequestOutcome.HoneypotHit:
                        rec.DenyCount++;
                        rec.ThreatScore += 50;
                        break;
                    case RequestOutcome.ServerError:
                    case RequestOutcome.ClientError:
                        // not the IP's fault
                        break;
                    case RequestOutcome.PreBlocked:
                        rec.DenyCount++;
                        rec.ThreatScore += 1;
                        break;
                }
                rec.ThreatScore = Math.Clamp(rec.ThreatScore, 0, MaxThreatScore);
                ApplyAutoEscalation(rec, now);
                after = rec.Status;
            }
            MarkChanged(rec);
            ReportEscalation(rec, before, after);
            return rec;
        }

        private void ReportEscalation(IpRecord rec, string? before, string? after)
        {
            if (string.Equals(before, after, StringComparison.Ordinal) || after == null) return;
            try { AutoEscalated?.Invoke(rec, before ?? nameof(IpStatus.Normal), after); } catch { /* observers never break scoring */ }
        }

        /// <summary>Auto-escalation of status: only escalates, never downgrades away from manual states. Caller holds lock(rec).</summary>
        private void ApplyAutoEscalation(IpRecord rec, long nowUtc)
        {
            if (HasCurrentProfile(rec, nowUtc) || rec.Status == nameof(IpStatus.Blocked) || rec.Status == nameof(IpStatus.Honeypot)) return;
            if (rec.Classification == nameof(IpClass.Owner)) return;
            if (rec.ThreatScore >= ThresholdFor(rec, AutoBlockScore))
            {
                rec.Status = nameof(IpStatus.Blocked);
                rec.LastBlockReason = $"Auto: threat score reached {rec.ThreatScore:F0}";
            }
            else if (rec.ThreatScore >= ThresholdFor(rec, AutoWatchScore) && rec.Status == nameof(IpStatus.Normal))
            {
                rec.Status = nameof(IpStatus.Watch);
            }
        }

        /// <summary>
        /// The score an IP collected while a profile exempted it says nothing about who uses it now, and
        /// may stand far past the block mark: kept, it would block a returning user on the first request
        /// after the link lapsed, before they could sign in. So it starts again from zero at the first
        /// request after the link lapsed. From then on the score was earned without an exemption and is
        /// never dropped here, however high it stands: a Human-class IP may pass the block mark
        /// unblocked (<see cref="HumanLeniency"/>). Returns true while no request has come in since the
        /// lapse. Caller holds lock(rec).
        /// </summary>
        private static bool DropScoreOfLapsedLink(IpRecord rec, long nowUtc)
        {
            if (string.IsNullOrWhiteSpace(rec.AssociatedProfileId) || HasCurrentProfile(rec, nowUtc)) return false;
            if (rec.Status != nameof(IpStatus.Normal) && rec.Status != nameof(IpStatus.Watch)) return false;
            long lapsedAt = (rec.AssociatedProfileLastSeenUtc ?? 0) + (long)ProfileLinkWindow.TotalSeconds;
            if (rec.LastSeen > lapsedAt) return false;
            rec.ThreatScore = 0;
            return true;
        }

        /// <summary>
        /// One-off threat-score increase when fingerprinting moves an IP into a malicious
        /// class. Goes through the same auto-escalation as per-request scoring.
        /// </summary>
        public IpRecord? ApplyClassDelta(string ip, double delta)
        {
            if (delta == 0) return null;
            var rec = Get(ip);
            if (rec == null) return null;
            string? before, after;
            lock (rec)
            {
                before = rec.Status;
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                // With no request since the lapse, the class describes traffic the profile vouched for.
                if (!DropScoreOfLapsedLink(rec, now)) rec.ThreatScore = Math.Clamp(rec.ThreatScore + delta, 0, MaxThreatScore);
                ApplyAutoEscalation(rec, now);
                after = rec.Status;
            }
            MarkChanged(rec);
            ReportEscalation(rec, before, after);
            return rec;
        }

        private static int Severity(string? status) => status switch
        {
            nameof(IpStatus.Watch) => 1,
            nameof(IpStatus.Tarpit) => 2,
            nameof(IpStatus.Honeypot) => 3,
            nameof(IpStatus.Blocked) => 4,
            _ => 0
        };

        /// <summary>Raises an IP's status to <paramref name="status"/> unless it is already at least as severe. Returns true if it changed.</summary>
        public bool EscalateStatus(string ip, IpStatus status, string? reason)
        {
            var rec = Get(ip);
            if (rec == null) return false;
            lock (rec)
            {
                if (Severity(rec.Status) >= Severity(status.ToString())) return false;
                rec.Status = status.ToString();
                if (status == IpStatus.Blocked) rec.LastBlockReason = reason;
            }
            MarkChanged(rec);
            return true;
        }

        public Task PersistAsync(IpRecord rec)
        {
            // This record is being written now, so it no longer needs a flush.
            if (rec != null)
            {
                cache.TryAdd(rec.Ip, rec); // see MarkChanged
                dirty.TryRemove(rec.Ip, out _);
            }
            return store.UpsertIpRecordAsync(rec);
        }

        public async Task PersistAllDirtyAsync()
        {
            // Snapshot and clear the dirty set up front so records mutated during the
            // write get re-flagged for the next flush rather than lost.
            var dirtyIps = dirty.Keys.ToArray();
            if (dirtyIps.Length == 0) return;
            foreach (var ip in dirtyIps) dirty.TryRemove(ip, out _);

            var toPersist = new List<IpRecord>(dirtyIps.Length);
            foreach (var ip in dirtyIps)
            {
                if (cache.TryGetValue(ip, out var rec)) toPersist.Add(rec);
            }
            if (toPersist.Count == 0) return;

            try
            {
                // One transaction for the whole batch instead of one per record.
                await store.UpsertIpRecordsAsync(toPersist);
            }
            catch
            {
                // Re-flag so a failed batch is retried on the next flush rather than dropped.
                foreach (var rec in toPersist) MarkDirty(rec.Ip);
                throw;
            }
        }

        /// <summary>Records kept at most; past it the longest-idle ones nobody has acted on go first, whatever their age.</summary>
        public const int MaxRecords = 50_000;
        private const int EvictionBatch = 500;
        private const long AuthFailureMemorySeconds = 3600;

        /// <summary>
        /// Drops the records of IPs not seen for <paramref name="idleDays"/> days (0 or less keeps them)
        /// that nothing hangs on: status Normal, a score below the watch mark, no note, no linked
        /// profile. Every address that ever connected used to stay in memory, in the database and in
        /// each pass over the records for good. The request log and IP events keep the history, and an
        /// IP that returns starts a new record. Beyond <paramref name="maxRecords"/> the longest idle go
        /// too, Normal before Watch; IPs the gate acts on are never dropped. Returns the IPs dropped.
        /// </summary>
        public async Task<IReadOnlyList<string>> EvictIdleAsync(int idleDays, Func<string, bool>? keep = null, int maxRecords = MaxRecords)
        {
            if (!loaded) return Array.Empty<string>();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var kv in recentAuthFailures)
            {
                if (kv.Value.All(t => t < now - AuthFailureMemorySeconds)) recentAuthFailures.TryRemove(kv);
            }

            await PersistAllDirtyAsync();
            var rows = new List<(string Ip, long SeenAtMost)>();
            lock (foldedRows)
            {
                rows.AddRange(foldedRows.Select(ip => (ip, long.MaxValue)));
                foldedRows.Clear();
            }

            var dropped = new List<string>();
            bool TryDrop(IpRecord rec, bool idleOnly)
            {
                if (keep?.Invoke(rec.Ip) == true) return false;
                lock (rec)
                {
                    if (!IsForgettable(rec) || dirty.ContainsKey(rec.Ip)) return false;
                    if (idleOnly && (rec.LastSeen > now - idleDays * 86_400L || rec.Status != nameof(IpStatus.Normal) || rec.ThreatScore >= AutoWatchScore)) return false;
                    if (!cache.TryRemove(new KeyValuePair<string, IpRecord>(rec.Ip, rec))) return false;
                    rows.Add((rec.Ip, rec.LastSeen));
                    dropped.Add(rec.Ip);
                    return true;
                }
            }

            if (idleDays > 0)
            {
                foreach (var rec in cache.Values) TryDrop(rec, idleOnly: true);
            }
            int over = cache.Count - maxRecords;
            if (over > 0)
            {
                foreach (var rec in cache.Values.Where(IsForgettable)
                    .Select(r => (Rec: r, Watched: r.Status == nameof(IpStatus.Watch), r.LastSeen))
                    .OrderBy(r => r.Watched).ThenBy(r => r.LastSeen).Select(r => r.Rec))
                {
                    if (TryDrop(rec, idleOnly: false) && --over <= 0) break;
                }
            }

            foreach (var batch in rows.Chunk(EvictionBatch)) await DeleteRowsAsync(batch);
            return dropped;
        }

        private static bool IsForgettable(IpRecord rec) =>
            rec.Status is nameof(IpStatus.Normal) or nameof(IpStatus.Watch)
            && string.IsNullOrWhiteSpace(rec.Notes) && string.IsNullOrWhiteSpace(rec.AssociatedProfileId);

        /// <summary>Deletes the stored rows of these IPs, except where a request has come in since (its row is newer).</summary>
        private Task DeleteRowsAsync(IReadOnlyCollection<(string Ip, long SeenAtMost)> rows) => store.WithLockAsync(async conn =>
        {
            using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync();
            using var record = conn.CreateCommand();
            record.Transaction = transaction;
            record.CommandText = "DELETE FROM ip_records WHERE ip=$ip AND last_seen<=$seen";
            var recordIp = record.Parameters.Add("$ip", SqliteType.Text);
            var seenAtMost = record.Parameters.Add("$seen", SqliteType.Integer);
            using var derived = conn.CreateCommand();
            derived.Transaction = transaction;
            derived.CommandText = "DELETE FROM ip_fingerprints WHERE ip=$ip; DELETE FROM ip_intel WHERE ip=$ip;";
            var derivedIp = derived.Parameters.Add("$ip", SqliteType.Text);
            foreach (var (ip, seen) in rows)
            {
                recordIp.Value = ip;
                seenAtMost.Value = seen;
                if (await record.ExecuteNonQueryAsync() == 0) continue;
                derivedIp.Value = ip;
                await derived.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        });

        public void SetStatus(string ip, IpStatus status, string? reason)
        {
            var rec = GetOrCreate(ip);
            lock (rec)
            {
                rec.Status = status.ToString();
                if (status == IpStatus.Blocked) rec.LastBlockReason = reason;
            }
            MarkChanged(rec);
        }

        public void SetNotes(string ip, string? notes)
        {
            var rec = GetOrCreate(ip);
            lock (rec) { rec.Notes = notes; }
            MarkChanged(rec);
        }

        public void LinkProfile(IpRecord rec, string? profileId, string? profileName, int? profileRank, long seenUtc)
        {
            if (rec == null || string.IsNullOrWhiteSpace(profileId)) return;

            lock (rec)
            {
                if (rec.AssociatedProfileLastSeenUtc.HasValue && rec.AssociatedProfileLastSeenUtc.Value > seenUtc) return;

                rec.AssociatedProfileId = profileId;
                rec.AssociatedProfileName = profileName;
                rec.AssociatedProfileRank = profileRank;
                rec.AssociatedProfileLastSeenUtc = seenUtc;
            }
            MarkChanged(rec);
        }

        /// <summary>Whether Klives was seen on this IP within <see cref="ProfileLinkWindow"/>.</summary>
        public bool IsLinkedToKlives(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip)) return false;
            var rec = Get(ip);
            if (rec != null)
            {
                lock (rec) return IsCurrentlyKlives(rec, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            return Preloaded(ip)?.Rank >= KlivesRank;
        }
    }

    public enum RequestOutcome
    {
        Success,
        UnauthRoute,
        InsufficientClearance,
        InvalidPassword,
        WebsiteNoProfile,
        IncorrectMethod,
        NotFound,
        ServerError,
        PreBlocked,
        /// <summary>A normal 4xx client error (validation, conflict, payload limit); no threat score.</summary>
        ClientError,
        /// <summary>A non-existent route matching <see cref="Fingerprint.ProbePatterns"/> (secrets, VCS, CMS, shells).</summary>
        Probe,
        /// <summary>A request for a registered honeypot route (including the robots.txt trap).</summary>
        HoneypotHit
    }
}
