using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.Omniscience.Analytics.Modules
{
    /// <summary>
    /// For each conversation the person speaks in, computes time gap between the
    /// previous (other-author) message and this person's reply, plus initiation rate.
    /// Accumulates per-window and per-facet buckets in the same pass so
    /// "replies fast in DMs, slow in servers" is visible.
    /// </summary>
    public class ResponseBehaviourModule : IPersonAnalyticModule
    {
        public string Name => "response_behaviour";
        public int Version => 2;

        private class Bucket
        {
            public long TotalGap;
            public int GapSamples;
            public int Initiations;
            public int TotalPersonMsgs;

            public JObject ToJson() => new(
                new JProperty("samples", GapSamples),
                new JProperty("avg_response_seconds", GapSamples == 0 ? 0 : (TotalGap / (double)GapSamples) / 1000.0),
                new JProperty("initiation_rate", TotalPersonMsgs == 0 ? 0 : (double)Initiations / TotalPersonMsgs),
                new JProperty("total_person_messages", TotalPersonMsgs));
        }

        public Task<JObject> ComputeAsync(string personId, OmniscienceDb db, CancellationToken ct)
        {
            using var conn = db.Open();
            if (AnalyticHelpers.GetPersonIdentityIds(conn, personId).Count == 0)
                return Task.FromResult(new JObject(new JProperty("samples", 0)));
            var turns = AnalyticHelpers.LoadTurns(conn, personId, ct);

            var lifetime = new Bucket();
            var windows = AnalyticSplits.Windows.ToDictionary(w => w.Name, _ => new Bucket());
            var windowCutoffs = AnalyticSplits.Windows.ToDictionary(
                w => w.Name, w => DateTimeOffset.UtcNow.AddDays(-w.Days).ToUnixTimeMilliseconds());
            var facets = new Dictionary<string, Bucket>();

            // Threshold: a message with no prior message in the same conversation within 30 min counts as initiation.
            const long initiationThreshMs = 30L * 60 * 1000;

            var conversations = new HashSet<string>();
            foreach (var t in turns)
            {
                conversations.Add(t.ConversationId);
                if (!facets.TryGetValue(t.Facet, out var facetBucket))
                    facets[t.Facet] = facetBucket = new Bucket();

                bool repliedToOther = t.PreviousAt.HasValue && !t.PreviousIsOwn;
                long gap = repliedToOther ? t.SentAt - t.PreviousAt!.Value : 0;
                bool initiated = !t.PreviousAt.HasValue || (t.SentAt - t.PreviousAt.Value) > initiationThreshMs;

                void Add(Bucket b)
                {
                    b.TotalPersonMsgs++;
                    if (repliedToOther) { b.TotalGap += gap; b.GapSamples++; }
                    if (initiated) b.Initiations++;
                }
                Add(lifetime);
                Add(facetBucket);
                foreach (var (name, _) in AnalyticSplits.Windows)
                    if (t.SentAt >= windowCutoffs[name]) Add(windows[name]);
            }

            var payload = lifetime.ToJson();
            payload["conversations_participated"] = conversations.Count;
            var winObj = new JObject();
            foreach (var (name, _) in AnalyticSplits.Windows) winObj[name] = windows[name].ToJson();
            payload["windows"] = winObj;
            var facObj = new JObject();
            foreach (var kv in facets.Where(f => f.Value.TotalPersonMsgs >= AnalyticSplits.MinFacetMessages)
                                     .OrderByDescending(f => f.Value.TotalPersonMsgs)
                                     .Take(AnalyticSplits.MaxFacets))
                facObj[kv.Key] = kv.Value.ToJson();
            payload["facets"] = facObj;
            return Task.FromResult(payload);
        }
    }
}
