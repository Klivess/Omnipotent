using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.Omniscience.Deduction
{
    /// <summary>
    /// Folds name_usages into per-person alias conclusions: real-name deduction from
    /// vocatives ("3 different people called B 'james' in replies → B's name is James"),
    /// per-community nickname maps, and self-identifications (strongest evidence).
    /// Conclusions land in person_facts (category 'name'). The Klives person's learned
    /// aliases auto-feed the radar so nicknames people invent are caught without config.
    /// </summary>
    public class AliasResolver
    {
        private readonly Omniscience service;
        private readonly OmniscienceDb db;

        public AliasResolver(Omniscience service, OmniscienceDb db)
        {
            this.service = service;
            this.db = db;
        }

        public async Task<string> RunAsync(CancellationToken ct)
        {
            var conclusions = ComputeAliasConclusions();
            int factsWritten;

            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var tx = conn.BeginTransaction();
                factsWritten = WriteNameFacts(conn, tx, conclusions, ct);
                tx.Commit();
            }
            finally { db.WriteLock.Release(); }

            await FeedKlivesRadarAsync(conclusions);
            string summary = $"{conclusions.Count} alias conclusions, {factsWritten} name facts changed";
            await service.ServiceLog($"[Omniscience] Alias resolver: {summary}");
            return summary;
        }

        // Terms people use to address anyone. The extraction model sometimes reports them as names.
        private static readonly HashSet<string> GenericVocatives = new(StringComparer.OrdinalIgnoreCase)
        {
            "mate", "m8", "matey", "bro", "bros", "broski", "bruv", "bruh", "bruther", "brother", "brotha", "bredrin", "cuz", "cuzzy",
            "fam", "blud", "g", "dawg", "dog", "homie", "dude", "man", "my man", "my guy", "my g", "guy", "guys", "lad", "lads", "lass",
            "boy", "boys", "girl", "girls", "girlie", "sis", "sister", "bestie", "bff", "friend", "friends", "buddy", "bud", "pal", "boss", "chief",
            "champ", "king", "queen", "legend", "goat", "g.o.a.t", "babe", "babes", "baby", "bby", "hun", "hon", "honey", "love", "luv",
            "darling", "dear", "sweetie", "sweetheart", "cutie", "gorgeous", "handsome", "sir", "madam", "ma'am", "miss", "mr", "mrs",
            "dad", "daddy", "mum", "mom", "mummy", "mommy", "son", "bitch", "idiot", "loser", "noob", "kid", "kiddo", "squad", "gang",
            "team", "chat", "all", "everyone", "everybody", "someone", "somebody", "anyone", "anybody", "people", "folks", "yall", "y'all",
            "you", "me", "him", "her", "them", "admin", "admins", "mod", "mods", "bot",
        };

        // Alias facts as this class writes them, and as it wrote them when the text still held the counts.
        private static readonly Regex AliasFactText = new(
            @"^(?:Called '(?<name>.+)' by (?:\d+ different|several) people\b.*|Goes by '(?<name>.+?)'(?: \(\d+ uses\))?|Identified themselves as '(?<name>.+)')$",
            RegexOptions.Compiled | RegexOptions.Singleline);

        internal static string? NameInFact(string factText)
            => AliasFactText.Match(factText) is { Success: true } m ? m.Groups["name"].Value : null;

        private sealed record AliasFact(string Id, string Text, double Confidence, string Status, long LastEvidenceAt,
            string EvidenceJson, string Derivation);

        /// <summary>
        /// One active fact per person and name. Its text and confidence follow from the current
        /// evidence, so a run without new evidence changes nothing. Extra copies left by earlier
        /// versions are marked superseded, and so is every alias fact whose name has no conclusion:
        /// <paramref name="conclusions"/> must be the full set, for all persons. Returns the rows changed.
        /// </summary>
        internal static int WriteNameFacts(SqliteConnection conn, SqliteTransaction tx,
            IReadOnlyList<AliasConclusion> conclusions, CancellationToken ct = default)
        {
            var facts = new Dictionary<(string Person, string Name), List<AliasFact>>();
            using (var get = conn.CreateCommand())
            {
                get.Transaction = tx;
                get.CommandText = @"SELECT person_id, fact_id, fact_text, confidence, status, COALESCE(last_evidence_at,0),
                           COALESCE(evidence_message_ids_json,'[]'), COALESCE(derived_from_json,'')
                    FROM person_facts WHERE extracted_by='alias' AND category='name'
                    ORDER BY created_at, fact_id";
                using var r = get.ExecuteReader();
                while (r.Read())
                {
                    if (NameInFact(r.GetString(2)) is not { } name) continue;
                    var key = (r.GetString(0), name.ToLowerInvariant());
                    if (!facts.TryGetValue(key, out var list)) facts[key] = list = new List<AliasFact>();
                    list.Add(new AliasFact(r.GetString(1), r.GetString(2), r.GetDouble(3), r.GetString(4), r.GetInt64(5),
                        r.GetString(6), r.GetString(7)));
                }
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int changed = 0;
            void Supersede(AliasFact fact)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE person_facts SET status='superseded', updated_at=$now WHERE fact_id=$id";
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$id", fact.Id);
                changed += cmd.ExecuteNonQuery();
            }

            var concluded = conclusions.Select(c => (c.PersonId, c.Name.ToLowerInvariant())).ToHashSet();
            foreach (var (key, list) in facts)
            {
                if (concluded.Contains(key)) continue;
                foreach (var fact in list.Where(f => f.Status == "active")) Supersede(fact);
            }

            foreach (var c in conclusions)
            {
                ct.ThrowIfCancellationRequested();
                var known = facts.GetValueOrDefault((c.PersonId, c.Name.ToLowerInvariant())) ?? new List<AliasFact>();
                var active = known.Where(f => f.Status == "active").ToList();
                if (active.Count == 0)
                {
                    // The detective pass ruled this name out: only newer evidence brings it back.
                    if (known.Any(f => f.Derivation.Contains("[superseded:") && f.LastEvidenceAt >= c.LastSeenAt)) continue;
                    // Not GraphAssembler.UpsertFact: that raises the confidence of any fact with this text on every run.
                    using var ins = conn.CreateCommand();
                    ins.Transaction = tx;
                    ins.CommandText = @"INSERT INTO person_facts(fact_id, person_id, category, fact_text, confidence, status,
                            source_context, first_evidence_at, last_evidence_at, evidence_message_ids_json,
                            extracted_by, created_at, updated_at)
                        VALUES($id,$p,'name',$t,$conf,'active','server',$at,$at,$ev,'alias',$now,$now)";
                    ins.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
                    ins.Parameters.AddWithValue("$p", c.PersonId);
                    ins.Parameters.AddWithValue("$t", c.FactText);
                    ins.Parameters.AddWithValue("$conf", c.Confidence);
                    ins.Parameters.AddWithValue("$at", c.LastSeenAt);
                    ins.Parameters.AddWithValue("$ev", MergeEvidence(c.EvidenceMessageIds, active));
                    ins.Parameters.AddWithValue("$now", now);
                    changed += ins.ExecuteNonQuery();
                    continue;
                }

                var keep = active[0];
                foreach (var extra in active.Skip(1)) Supersede(extra);
                string evidence = MergeEvidence(c.EvidenceMessageIds, active);
                long lastEvidenceAt = Math.Max(c.LastSeenAt, active.Max(f => f.LastEvidenceAt));
                if (keep.Text == c.FactText && Math.Abs(keep.Confidence - c.Confidence) < 1e-9
                    && keep.LastEvidenceAt == lastEvidenceAt && keep.EvidenceJson == evidence) continue;
                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = @"UPDATE person_facts SET fact_text=$t, confidence=$conf, last_evidence_at=$at,
                        evidence_message_ids_json=$ev, updated_at=$now WHERE fact_id=$id";
                upd.Parameters.AddWithValue("$t", c.FactText);
                upd.Parameters.AddWithValue("$conf", c.Confidence);
                upd.Parameters.AddWithValue("$at", lastEvidenceAt);
                upd.Parameters.AddWithValue("$ev", evidence);
                upd.Parameters.AddWithValue("$now", now);
                upd.Parameters.AddWithValue("$id", keep.Id);
                changed += upd.ExecuteNonQuery();
            }
            return changed;
        }

        private static string MergeEvidence(List<string> current, List<AliasFact> facts)
        {
            var ids = new SortedSet<string>(current.Take(10), StringComparer.Ordinal);
            foreach (var fact in facts)
            {
                try { foreach (var id in JArray.Parse(fact.EvidenceJson)) if (ids.Count < 40) ids.Add(id.ToString()); }
                catch (JsonException) { }
            }
            return new JArray(ids).ToString(Formatting.None);
        }

        public class AliasConclusion
        {
            public string PersonId = "";
            public string Name = "";
            public string Kind = "";           // real_name | nickname | self_identified
            public string FactText = "";
            public double Confidence;
            public int UsageCount;
            public int DistinctSpeakers;
            public int AddressedBy;            // distinct speakers who used it to address or greet them
            public long LastSeenAt;
            public List<string> EvidenceMessageIds = new();
        }

        /// <summary>Aggregates name_usages → conclusions. Pure read; reusable by routes.</summary>
        public List<AliasConclusion> ComputeAliasConclusions(string? onlyPersonId = null)
        {
            var rows = new List<(string Person, string Name, string Type, int Count, int Speakers, long LastAt, string EvidenceCsv, string? Username)>();
            using (var conn = db.Open())
            {
                using var cmd = conn.CreateCommand();
                // Overlapping windows report the same message twice, so uses are counted by evidence
                // message. Only the person can identify themselves: anyone else saying it is a mention.
                cmd.CommandText = @"SELECT pi.person_id, u.name_used,
                           CASE WHEN u.usage_type='self_identification' AND COALESCE(sp.person_id,'') <> pi.person_id
                                THEN 'third_person' ELSE u.usage_type END AS usage_kind,
                           COUNT(DISTINCT COALESCE(u.evidence_message_id, u.usage_id)),
                           COUNT(DISTINCT u.speaker_identity_id), MAX(COALESCE(u.occurred_at,0)),
                           GROUP_CONCAT(COALESCE(u.evidence_message_id,''), '|'),
                           MIN(pi.platform_username)
                    FROM name_usages u
                    JOIN platform_identities pi ON pi.identity_id = u.target_identity_id
                    LEFT JOIN platform_identities sp ON sp.identity_id = u.speaker_identity_id
                    WHERE u.target_identity_id IS NOT NULL"
                    + (onlyPersonId != null ? " AND pi.person_id=$p" : "") + @"
                    GROUP BY pi.person_id, u.name_used, usage_kind";
                if (onlyPersonId != null) cmd.Parameters.AddWithValue("$p", onlyPersonId);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    rows.Add((r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4),
                        r.GetInt64(5), r.IsDBNull(6) ? "" : r.GetString(6), r.IsDBNull(7) ? null : r.GetString(7)));
                }
            }

            var conclusions = new List<AliasConclusion>();
            foreach (var group in rows.GroupBy(x => (x.Person, x.Name)))
            {
                string person = group.Key.Person;
                string name = group.Key.Name;
                int total = group.Sum(g => g.Count);
                int speakers = group.Max(g => g.Speakers);
                long lastAt = group.Max(g => g.LastAt);
                bool selfIdentified = group.Any(g => g.Type == "self_identification");
                bool vocative = group.Any(g => g.Type is "vocative" or "greeting");
                string? username = group.First().Username;

                // Filter junk: too generic, or just their handle echoed back.
                if (GenericVocatives.Contains(name)) continue;
                if (!selfIdentified && total < 2) continue;
                if (username != null && string.Equals(name, username, StringComparison.OrdinalIgnoreCase)) continue;

                double confidence;
                string kind;
                if (selfIdentified) { confidence = 0.9; kind = "self_identified"; }
                else if (vocative && speakers >= 3) { confidence = 0.85; kind = "real_name"; }
                else if (vocative && speakers == 2) { confidence = 0.65; kind = "real_name"; }
                else if (vocative) { confidence = 0.45; kind = "nickname"; }
                else { confidence = 0.35; kind = "nickname"; }

                var evidence = group.SelectMany(g => g.EvidenceCsv.Split('|'))
                                    .Where(e => e.Length > 0).Distinct().Take(10).ToList();
                conclusions.Add(new AliasConclusion
                {
                    PersonId = person,
                    Name = name,
                    Kind = kind,
                    Confidence = confidence,
                    UsageCount = total,
                    DistinctSpeakers = speakers,
                    AddressedBy = group.Where(g => g.Type is "vocative" or "greeting").Select(g => g.Speakers).DefaultIfEmpty(0).Max(),
                    LastSeenAt = lastAt == 0 ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : lastAt,
                    EvidenceMessageIds = evidence,
                    // No counts here: the text identifies the fact from one run to the next.
                    FactText = kind switch
                    {
                        "self_identified" => $"Identified themselves as '{name}'",
                        "real_name" => $"Called '{name}' by several people (likely real name)",
                        _ => $"Goes by '{name}'",
                    },
                });
            }
            return conclusions;
        }

        private const int RadarMinSpeakers = 3;
        private static readonly TimeSpan RadarNicknameLifetime = TimeSpan.FromDays(365);

        /// <summary>
        /// Every radar alias DMs Klives on each live message that contains it, so one speaker's word is
        /// not enough: a name he gave himself, or one that three different people address him by and
        /// that is still in use.
        /// </summary>
        internal static List<string> RadarAliases(IEnumerable<AliasConclusion> conclusions, string klivesPersonId, DateTimeOffset now)
        {
            long oldest = (now - RadarNicknameLifetime).ToUnixTimeMilliseconds();
            return conclusions
                .Where(c => c.PersonId == klivesPersonId && (c.Kind == "self_identified"
                    || (c.Kind == "real_name" && c.AddressedBy >= RadarMinSpeakers && c.LastSeenAt >= oldest)))
                .Select(c => c.Name)
                .ToList();
        }

        // Radar v2: learned aliases for the Klives person join the configured ones, so nicknames
        // people invent for Klives are caught without any configuration.
        private async Task FeedKlivesRadarAsync(List<AliasConclusion> conclusions)
        {
            try
            {
                string? klivesPersonId = null;
                using (var conn = db.Open())
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT person_id FROM platform_identities WHERE platform='discord' AND platform_user_id=$u";
                    cmd.Parameters.AddWithValue("$u", OmniPaths.KlivesDiscordAccountID.ToString());
                    klivesPersonId = cmd.ExecuteScalar() as string;
                }
                if (klivesPersonId == null) return;

                var learned = RadarAliases(conclusions, klivesPersonId, DateTimeOffset.UtcNow);
                service.Radar.SetLearnedAliases(learned); // also when empty: earlier ones expire
                if (learned.Count == 0) return;
                await service.ServiceLog($"[Omniscience] Radar learned aliases for Klives: {string.Join(", ", learned)}");
            }
            catch (Exception ex)
            {
                _ = service.ServiceLogError(ex, "[Omniscience] Radar alias feed failed");
            }
        }
    }
}
