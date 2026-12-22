using Newtonsoft.Json.Linq;
using Omnipotent.Services.Omniscience.Domain;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Omnipotent.Services.Omniscience.Deduction
{
    /// <summary>
    /// Ingest-time evidence watcher: every live message from a person with open
    /// hypotheses is checked against their confirm-queries (cheap whole-word match).
    /// Hits are appended to the hypothesis's evidence so the next detective pass can
    /// confirm/refute with the new material in front of it — answers get caught the
    /// moment they appear. Appends go through one bounded queue and one writer.
    /// </summary>
    public class HypothesisWatcher
    {
        // Backfills and imports replay old messages through the same hook; only live ones count.
        private static readonly TimeSpan LiveWindow = TimeSpan.FromMinutes(30);
        private const int MaxEvidence = 20;
        private const int MaxBatch = 200;

        private readonly Omniscience service;
        private readonly OmniscienceDb db;
        private volatile List<(string HypothesisId, string PersonId, string[] Keywords)> watchers = new();
        private DateTime lastRefresh = DateTime.MinValue;
        private readonly object refreshLock = new();
        // Hypotheses whose evidence is already full; cleared on each refresh.
        private readonly ConcurrentDictionary<string, byte> full = new();
        private readonly Channel<(string HypothesisId, string MessageId)> appends =
            Channel.CreateBounded<(string, string)>(new BoundedChannelOptions(5000)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
            });

        public HypothesisWatcher(Omniscience service, OmniscienceDb db)
        {
            this.service = service;
            this.db = db;
            _ = Task.Run(AppendLoopAsync);
        }

        /// <summary>Hooked to IngestPipeline.OnMessagePersisted.</summary>
        public void InspectMessage(HarvestedMessage msg)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(msg.Content) || msg.Content.Length < 8) return;
                if (DateTime.UtcNow - msg.SentAt > LiveWindow) return;
                RefreshIfStale();
                var current = watchers;
                if (current.Count == 0) return;

                var words = new HashSet<string>(
                    Regex.Split(msg.Content.ToLowerInvariant(), @"[^\p{L}\p{N}']+").Where(w => w.Length > 0));
                List<(string HypothesisId, string PersonId)>? candidates = null;
                foreach (var (hypothesisId, personId, keywords) in current)
                {
                    if (full.ContainsKey(hypothesisId)) continue;
                    int hits = keywords.Count(words.Contains);
                    // Half the query's words, and at least two when it has two: "new" alone says nothing about "new job".
                    if (hits < Math.Max(Math.Min(2, keywords.Length), keywords.Length / 2)) continue;
                    (candidates ??= new()).Add((hypothesisId, personId));
                }
                if (candidates == null) return;

                // Evidence for a hypothesis is what its own person says.
                var authorPersons = AuthorPersonIds(msg);
                if (authorPersons.Count == 0) return;
                string compositeId = msg.Platform + ":" + msg.PlatformMessageId;
                foreach (var (hypothesisId, personId) in candidates)
                    if (authorPersons.Contains(personId))
                        appends.Writer.TryWrite((hypothesisId, compositeId));
            }
            catch (Exception ex)
            {
                _ = service.ServiceLogError(ex, "[Omniscience] Hypothesis watcher failed");
            }
        }

        // The author's person, and the person it was merged into, if any.
        private HashSet<string> AuthorPersonIds(HarvestedMessage msg)
        {
            var ids = new HashSet<string>();
            if (string.IsNullOrEmpty(msg.Author?.PlatformUserId)) return ids;
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT p.person_id, p.merged_into_person_id FROM platform_identities pi
                JOIN persons p ON p.person_id = pi.person_id
                WHERE pi.platform=$p AND pi.platform_user_id=$u";
            cmd.Parameters.AddWithValue("$p", string.IsNullOrEmpty(msg.Author.Platform) ? msg.Platform : msg.Author.Platform);
            cmd.Parameters.AddWithValue("$u", msg.Author.PlatformUserId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                ids.Add(r.GetString(0));
                if (!r.IsDBNull(1)) ids.Add(r.GetString(1));
            }
            return ids;
        }

        private void RefreshIfStale()
        {
            if (DateTime.UtcNow - lastRefresh < TimeSpan.FromMinutes(10)) return;
            lock (refreshLock)
            {
                if (DateTime.UtcNow - lastRefresh < TimeSpan.FromMinutes(10)) return;
                var fresh = new List<(string, string, string[])>();
                try
                {
                    using var conn = db.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"SELECT hypothesis_id, person_id, confirm_query FROM hypotheses
                        WHERE status='open' AND confirm_query IS NOT NULL LIMIT 200";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var keywords = Regex.Split(r.GetString(2).ToLowerInvariant(), @"[^\p{L}\p{N}']+")
                            .Where(k => k.Length >= 3)
                            .Distinct()
                            .ToArray();
                        if (keywords.Length > 0) fresh.Add((r.GetString(0), r.GetString(1), keywords));
                    }
                }
                catch { }
                full.Clear();
                watchers = fresh;
                lastRefresh = DateTime.UtcNow;
            }
        }

        private async Task AppendLoopAsync()
        {
            var reader = appends.Reader;
            while (await reader.WaitToReadAsync())
            {
                var batch = new List<(string HypothesisId, string MessageId)>();
                while (batch.Count < MaxBatch && reader.TryRead(out var item)) batch.Add(item);
                try { await AppendEvidenceAsync(batch); }
                catch (Exception ex)
                {
                    _ = service.ServiceLogError(ex, "[Omniscience] Hypothesis evidence append failed");
                }
            }
        }

        private async Task AppendEvidenceAsync(List<(string HypothesisId, string MessageId)> batch)
        {
            await db.WriteLock.WaitAsync();
            try
            {
                using var conn = db.Open();
                using var tx = conn.BeginTransaction();
                foreach (var group in batch.GroupBy(b => b.HypothesisId))
                {
                    string? existing;
                    using (var get = conn.CreateCommand())
                    {
                        get.Transaction = tx;
                        get.CommandText = "SELECT evidence_json FROM hypotheses WHERE hypothesis_id=$id AND status='open'";
                        get.Parameters.AddWithValue("$id", group.Key);
                        existing = get.ExecuteScalar() as string;
                    }
                    JArray evidence;
                    try { evidence = existing != null ? JArray.Parse(existing) : new JArray(); }
                    catch { evidence = new JArray(); }

                    var held = new HashSet<string>(evidence.Select(e => e.ToString()));
                    bool changed = false;
                    foreach (var (_, messageId) in group)
                    {
                        if (evidence.Count >= MaxEvidence) break;
                        if (!held.Add(messageId)) continue;
                        evidence.Add(messageId);
                        changed = true;
                    }
                    if (evidence.Count >= MaxEvidence) full[group.Key] = 0;
                    if (!changed) continue;

                    using var upd = conn.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = "UPDATE hypotheses SET evidence_json=$e WHERE hypothesis_id=$id AND status='open'";
                    upd.Parameters.AddWithValue("$e", evidence.ToString(Newtonsoft.Json.Formatting.None));
                    upd.Parameters.AddWithValue("$id", group.Key);
                    upd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            finally { db.WriteLock.Release(); }
        }
    }
}
