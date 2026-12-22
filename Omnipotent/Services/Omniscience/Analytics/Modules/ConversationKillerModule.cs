using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.Omniscience.Analytics.Modules
{
    /// <summary>
    /// Conversation-killer score: how often this person's message is the last word —
    /// nobody replies within the dead-air window. High in DMs = people disengage on
    /// them (or they naturally close conversations); compared per facet.
    /// </summary>
    public class ConversationKillerModule : IPersonAnalyticModule
    {
        public string Name => "conversation_killer";
        public int Version => 1;

        private const long DeadAirMs = 2 * 60 * 60_000;

        public Task<JObject> ComputeAsync(string personId, OmniscienceDb db, CancellationToken ct)
        {
            using var conn = db.Open();
            if (AnalyticHelpers.GetPersonIdentityIds(conn, personId).Count == 0)
                return Task.FromResult(new JObject(new JProperty("messages_analysed", 0)));

            int total = 0, killed = 0;
            var byFacet = new Dictionary<string, (int Total, int Killed)>();
            foreach (var t in AnalyticHelpers.LoadTurns(conn, personId, ct))
            {
                if (t.NextAt.HasValue && t.NextIsOwn) continue; // they carried on themselves
                // Someone replied: count whether it took dead-air long. A conversation that
                // ENDS on their message is the strongest kill signal.
                bool died = !t.NextAt.HasValue || t.NextAt.Value - t.SentAt > DeadAirMs;
                total++;
                if (died) killed++;
                var cur = byFacet.GetValueOrDefault(t.Facet);
                byFacet[t.Facet] = (cur.Total + 1, cur.Killed + (died ? 1 : 0));
            }

            var facets = new JObject();
            foreach (var kv in byFacet.Where(f => f.Value.Total >= 20).OrderByDescending(f => f.Value.Total).Take(8))
                facets[kv.Key] = new JObject(
                    new JProperty("samples", kv.Value.Total),
                    new JProperty("killer_score", Math.Round((double)kv.Value.Killed / kv.Value.Total, 3)));

            return Task.FromResult(new JObject(
                new JProperty("messages_analysed", total),
                new JProperty("killer_score", total == 0 ? 0 : Math.Round((double)killed / total, 3)),
                new JProperty("facets", facets)
            ));
        }
    }
}
