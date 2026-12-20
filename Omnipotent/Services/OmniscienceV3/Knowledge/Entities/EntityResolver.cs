using System.Text.Json;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Knowledge.Deduction;
using Omnipotent.Services.OmniscienceV3.Knowledge.Evidence;
using Omnipotent.Services.OmniscienceV3.Knowledge.Store;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;

namespace Omnipotent.Services.OmniscienceV3.Knowledge.Entities
{
    /// <summary>
    /// Things people own or care about (pets, devices, vehicles, games, projects), from verified claims that carry an entity
    /// (replaces v2's entity handling, F225/F226). The owner is the claim's subject, never the speaker (a sister's dog is the
    /// sister's dog even when the subject talks about it); duplicates are resolved by name across kinds (a kind disagreement
    /// no longer splits one cat into two entities) and descriptors are structured key/value attributes, merged across
    /// claims with the most recent value winning per key.
    /// </summary>
    public sealed class EntityResolver
    {
        private readonly KnowledgeKit kit;

        public EntityResolver(KnowledgeKit kit) => this.kit = kit;

        public async Task<int> RebuildAsync(string personId, IReadOnlyList<VerifiedClaim> claims, long sourceSeq, CancellationToken ct)
        {
            string canonical = kit.Corpus.Canonical(personId);
            var withEntity = claims.Where(c => c.Entity?.Name is { Length: > 0 } && c.SubjectPersonId == canonical && c.Polarity == Polarity.Affirmed).ToList();
            // Each cluster is compared by the distinct normalised names it holds, each normalised once: comparing every claim
            // with every member of every earlier cluster, normalising both each time, was quadratic in the claims.
            var clusters = new List<(List<VerifiedClaim> Claims, HashSet<string> Names)>();
            foreach (var c in withEntity.OrderBy(c => c.AssertedAtMs))
            {
                string name = NaturalKeys.Normalize(c.Entity!.Name);
                int target = clusters.FindIndex(cl => cl.Names.Contains(name)
                                                      || (name.Length >= 4 && cl.Names.Any(x => Math.Abs(name.Length - x.Length) <= 2 && TextMatch.BestSubstringSimilarity(name, x) >= 0.9)));
                if (target < 0) clusters.Add((new List<VerifiedClaim> { c }, new HashSet<string>(StringComparer.Ordinal) { name }));
                else
                {
                    clusters[target].Claims.Add(c);
                    clusters[target].Names.Add(name);
                }
            }
            long now = kit.Context.Clock.NowMs;
            var liveIds = new List<string>();
            var rows = new List<(string Id, string Kind, string Name, string Attributes, long First, long Last, int Mentions, string Evidence)>();
            foreach (var (cluster, _) in clusters)
            {
                var name = cluster.GroupBy(c => c.Entity!.Name!.Trim()).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;
                string kind = cluster.Select(c => (c.Entity!.Kind ?? "other").Trim().ToLowerInvariant()).GroupBy(k => k).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).First().Key;
                var descriptors = new SortedDictionary<string, string>(StringComparer.Ordinal);
                foreach (var c in cluster.OrderBy(c => c.AssertedAtMs))
                    foreach (var (k, v) in c.Entity!.Descriptors ?? new Dictionary<string, string>())
                        if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v)) descriptors[k.Trim().ToLowerInvariant()] = v.Trim();
                var evidence = cluster.SelectMany(c => c.Evidence).GroupBy(e => e.MessageId).Select(g => g.First())
                    .Select(e => new { e.MessageId, e.Version, e.Quote, e.SentAtMs }).OrderBy(e => e.SentAtMs).ToList();
                string id = NaturalKeys.Id("en", canonical + "|" + NaturalKeys.Normalize(name), 20);
                liveIds.Add(id);
                rows.Add((id, kind, name, JsonSerializer.Serialize(descriptors, KernelJson.Options), evidence.Min(e => e.SentAtMs), evidence.Max(e => e.SentAtMs), evidence.Count,
                    JsonSerializer.Serialize(evidence.Take(50), KernelJson.Options)));
            }
            // One write for the whole person (it was one per entity on the store's single writer, after every slice).
            await kit.Context.Stores.Intel.WriteAsync((c, tx) =>
            {
                foreach (var r in rows)
                    c.Exec(tx, """
                        INSERT INTO kn_entities(entity_id, owner_person_id, kind, name, name_norm, attributes_json, first_evidence_ms, last_evidence_ms, mentions, evidence_json,
                            status, updated_at_ms, source_seq)
                        VALUES($id,$o,$k,$n,$nn,$a,$f,$l,$m,$e,'active',$now,$seq)
                        ON CONFLICT(entity_id) DO UPDATE SET kind=excluded.kind, name=excluded.name, attributes_json=excluded.attributes_json, first_evidence_ms=excluded.first_evidence_ms,
                            last_evidence_ms=excluded.last_evidence_ms, mentions=excluded.mentions, evidence_json=excluded.evidence_json, status='active',
                            updated_at_ms=excluded.updated_at_ms, source_seq=excluded.source_seq
                        """, ("$id", r.Id), ("$o", canonical), ("$k", r.Kind), ("$n", r.Name), ("$nn", NaturalKeys.Normalize(r.Name)),
                        ("$a", r.Attributes), ("$f", r.First), ("$l", r.Last), ("$m", r.Mentions), ("$e", r.Evidence), ("$now", now), ("$seq", sourceSeq));
                // Entities whose evidence is gone (edited, deleted, merged away) are retracted, not deleted.
                var existing = c.Query(tx, "SELECT entity_id FROM kn_entities WHERE owner_person_id=$o AND status='active'", r => r.GetString(0), ("$o", canonical));
                foreach (var stale in existing.Except(liveIds, StringComparer.Ordinal))
                    c.Exec(tx, "UPDATE kn_entities SET status='retracted', updated_at_ms=$n WHERE entity_id=$i", ("$n", now), ("$i", stale));
            }, ct).ConfigureAwait(false);
            return clusters.Count;
        }
    }
}
