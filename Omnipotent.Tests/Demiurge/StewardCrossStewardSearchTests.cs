// Test file for feature #5: cross-Steward retrieval (SearchAll + cross_steward_search tool).
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge
{
    [Collection("DemiurgeSerial")]
    public class StewardCrossStewardSearchTests
    {
        private static (StewardCommanderTools tools, StewardEventLogStore log, StewardStore store, Steward steward) NewSetup()
        {
            var store = new StewardStore(_ => { });
            var log = new StewardEventLogStore(_ => { });
            var retrieval = new StewardRetrievalIndex(log);
            var p = store.CreateSteward("t", "goal", 100, 100, 10, 5);
            var gates = new StewardGateManager(log, _ => { });
            var digests = new StewardDigestStore(_ => { });
            var subAgents = new StewardSubAgentManager(store, log);
            var fetcher = new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { });
            var budget = new StewardBudgetLedger(store, log, fetcher, _ => { });
            var vault = new StewardVault(_ => { });
            var tools = new StewardCommanderTools(p, log, digests, subAgents, gates, budget, vault, store, "commander", "w1")
            {
                Retrieval = retrieval,
            };
            return (tools, log, store, p);
        }

        private static void Seed(StewardEventLogStore log, string pid, string text, double hoursAgo,
            string type = StewardEventTypes.Status, string author = "commander")
            => log.Append(new StewardEvent
            {
                StewardID = pid,
                Type = type,
                Author = author,
                Text = text,
                Timestamp = DateTime.UtcNow.AddHours(-hoursAgo),
            });

        [Fact]
        public void SearchAll_FindsHitsAcrossMultipleStewards_WithAnnotation()
        {
            var (_, log, _, _) = NewSetup();
            var index = new StewardRetrievalIndex(log);
            string marker = "q" + Guid.NewGuid().ToString("N")[..13];
            string pidA = "test_" + Guid.NewGuid().ToString("N");
            string pidB = "test_" + Guid.NewGuid().ToString("N");
            Seed(log, pidA, $"{marker} deployed the bridge", 1);
            Seed(log, pidB, $"{marker} bridge rolled back", 2);
            Seed(log, pidA, "daily standup nothing new", 3);
            index.EnsureAllFresh();

            var hits = index.SearchAll(marker, 20);
            Assert.Equal(2, hits.Count);
            Assert.Contains(hits, h => h.StewardID == pidA);
            Assert.Contains(hits, h => h.StewardID == pidB);
            Assert.All(hits, h => Assert.False(string.IsNullOrEmpty(h.StewardID)));
            Assert.Contains("deployed", hits.First(h => h.StewardID == pidA).Snippet, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("rolled back", hits.First(h => h.StewardID == pidB).Snippet, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void SearchAll_RanksByBm25AcrossStewards()
        {
            var (_, log, _, _) = NewSetup();
            var index = new StewardRetrievalIndex(log);
            string marker = "q" + Guid.NewGuid().ToString("N")[..13];
            string pidA = "test_" + Guid.NewGuid().ToString("N");
            string pidB = "test_" + Guid.NewGuid().ToString("N");
            Seed(log, pidA, $"{marker} kraken the kraken kraken the kraken kraken", 1);
            Seed(log, pidB, $"{marker} kraken appeared once in this otherwise ordinary line", 1);
            index.EnsureAllFresh();

            var hits = index.SearchAll(marker, 20);
            Assert.Equal(2, hits.Count);
            Assert.Equal(pidA, hits[0].StewardID);
            Assert.Equal(pidB, hits[1].StewardID);
            Assert.True(hits[0].Score >= hits[1].Score);
        }

        [Fact]
        public void SearchAll_SinceExcludesOlderEvents()
        {
            var (_, log, _, _) = NewSetup();
            var index = new StewardRetrievalIndex(log);
            string marker = "q" + Guid.NewGuid().ToString("N")[..13];
            string pidA = "test_" + Guid.NewGuid().ToString("N");
            Seed(log, pidA, $"{marker} old event from long ago", 2);
            Seed(log, pidA, $"{marker} recent event", 0.25);
            index.EnsureAllFresh();

            var all = index.SearchAll(marker, 20);
            Assert.Equal(2, all.Count);

            var recentOnly = index.SearchAll(marker, 20, sinceUtc: DateTime.UtcNow.AddMinutes(-60));
            Assert.Single(recentOnly);
            Assert.Contains("recent event", recentOnly[0].Snippet, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Common words in many events: the same hits as reading the row of every match, with the index on time and
        /// without it, as an index from before has none until the first search with 'since' adds it.</summary>
        [Fact]
        public void SearchAll_FindsTheSame_WhateverIsIndexed()
        {
            string path = Path.Combine(Path.GetTempPath(), "search-all-" + Guid.NewGuid().ToString("N") + ".sqlite");
            var log = new StewardEventLogStore(_ => { });
            var index = new StewardRetrievalIndex(log, path);
            string common = "q" + Guid.NewGuid().ToString("N")[..13], rare = common + "rare";
            for (int s = 0; s < 3; s++)
            {
                string id = "test_" + Guid.NewGuid().ToString("N");
                log.AppendMany(Enumerable.Range(0, 600).Select(i => new StewardEvent
                {
                    StewardID = id, Type = StewardEventTypes.Status, Author = "commander", Timestamp = DateTime.UtcNow.AddMinutes(-i),
                    Text = string.Join(" ", Enumerable.Repeat(common, 1 + i % 5)) + (i % 200 == 7 ? " " + rare : "") + " filler" + i,
                }).ToList());
            }
            index.EnsureAllFresh();
            DateTime since = DateTime.UtcNow.AddMinutes(-100);

            using var conn = index.Open();
            object? Sql(string text) { using var cmd = conn.CreateCommand(); cmd.CommandText = text; return cmd.ExecuteScalar(); }
            List<(string, long)> RowByRow(string word, DateTime? from)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"SELECT e.steward_id, e.sequence FROM steward_event_fts JOIN steward_events e ON e.id = steward_event_fts.rowid
                    WHERE steward_event_fts MATCH $q AND e.timestamp_utc >= $s ORDER BY bm25(steward_event_fts), e.id LIMIT 20";
                cmd.Parameters.AddWithValue("$q", word);
                cmd.Parameters.AddWithValue("$s", from?.ToString("O") ?? "");
                using var reader = cmd.ExecuteReader();
                var rows = new List<(string, long)>();
                while (reader.Read()) rows.Add((reader.GetString(0), reader.GetInt64(1)));
                return rows;
            }
            void SameAsRowByRow()
            {
                foreach (string word in new[] { common, rare })
                    foreach (DateTime? from in new DateTime?[] { null, since })
                    {
                        var expected = RowByRow(word, from);
                        Assert.Equal(word == common ? 20 : from == null ? 9 : 3, expected.Count);
                        Assert.Equal(expected, index.SearchAll(word, 20, from).Select(h => (h.StewardID, h.Sequence)));
                    }
            }
            const string has = "SELECT COUNT(*) FROM sqlite_master WHERE name='ix_steward_events_time'";
            Assert.Equal(1L, Sql(has));
            SameAsRowByRow();
            Sql("DROP INDEX ix_steward_events_time");
            SameAsRowByRow();
            Assert.True(SpinWait.SpinUntil(() => Sql(has) is 1L, TimeSpan.FromSeconds(30)));
            SameAsRowByRow();
        }

        [Fact]
        public void SearchAll_StopsInTime_AndSaysWhatItDidNotSee()
        {
            string path = Path.Combine(Path.GetTempPath(), "search-all-" + Guid.NewGuid().ToString("N") + ".sqlite");
            var log = new StewardEventLogStore(_ => { });
            string marker = "q" + Guid.NewGuid().ToString("N")[..13], id = "test_" + Guid.NewGuid().ToString("N");
            Seed(log, id, marker + " first", 1);
            var index = new StewardRetrievalIndex(log, path);
            index.EnsureFresh(id);
            Seed(log, id, marker + " second", 0);

            var late = index.SearchAll(marker, 20, null, TimeSpan.Zero, TimeSpan.FromSeconds(30));
            Assert.False(late.GaveUp);
            Assert.True(late.Behind >= 1);
            Assert.Contains("first", Assert.Single(late.Hits).Snippet);
            var stopped = index.SearchAll(marker, 20, null, Timeout.InfiniteTimeSpan, TimeSpan.Zero);
            Assert.True(stopped.GaveUp);
            Assert.Equal(0, stopped.Behind);
            Assert.Equal(2, index.SearchAll(marker).Count);
        }

        [Fact]
        public void PerStewardSearch_Unchanged_NoLeakOfCrossStewardHits()
        {
            var (_, log, _, _) = NewSetup();
            var index = new StewardRetrievalIndex(log);
            string marker = "q" + Guid.NewGuid().ToString("N")[..13];
            string pidA = "test_" + Guid.NewGuid().ToString("N");
            string pidB = "test_" + Guid.NewGuid().ToString("N");
            Seed(log, pidA, $"{marker} alpha only lives here", 1);
            Seed(log, pidB, $"{marker} zebra only lives there", 1);
            index.EnsureAllFresh();   // Search refreshes only its own Steward; both must be in the shared index
            Assert.Equal(2, index.SearchAll(marker, 12).Count);

            Assert.Contains("alpha only lives here", Assert.Single(index.Search(pidA, marker, 12)).Snippet, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("zebra only lives there", Assert.Single(index.Search(pidB, marker, 12)).Snippet, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void CrossStewardSearch_IsAnAllowedTextTierTool()
        {
            var router = new StewardTierRouter(new StewardSettingsStore());
            Assert.True(router.IsToolAllowed(StewardAgentTier.Text, "cross_steward_search"));
            var names = StewardCommanderAgent.BuildCoreToolDefinitions().Select(t => t.function.name).ToList();
            Assert.Contains("cross_steward_search", names);
        }

        [Fact]
        public async Task CrossStewardSearchTool_ReturnsAnnotatedHits()
        {
            var (tools, log, store, p) = NewSetup();
            string marker = "q" + Guid.NewGuid().ToString("N")[..13];
            var other = store.CreateSteward("other", "other goal", 100, 100, 10, 5);
            Seed(log, p.StewardID, $"{marker} commander found the leak", 1, type: StewardEventTypes.CommanderMessage);
            Seed(log, other.StewardID, $"{marker} worker patched the leak", 2, type: StewardEventTypes.AgentMessage, author: "agent");

            var result = await tools.DispatchAsync("cross_steward_search",
                JsonConvert.SerializeObject(new { query = marker, max = 10 }), CancellationToken.None);

            Assert.True(result.Succeeded);
            Assert.Contains(marker, result.ResultText);
            Assert.Contains(p.StewardID, result.ResultText);
            Assert.Contains(other.StewardID, result.ResultText);
            Assert.Contains("found the leak", result.ResultText);
            Assert.Contains("patched the leak", result.ResultText);
            Assert.Contains("other", result.ResultText); // Steward name annotation

            var bad = await tools.DispatchAsync("cross_steward_search", "{}", CancellationToken.None);
            Assert.Contains("Provide a 'query'", bad.ResultText);
        }

        [Fact]
        public async Task CrossStewardSearchTool_WithoutRetrievalIsExplicit()
        {
            var store = new StewardStore(_ => { });
            var log = new StewardEventLogStore(_ => { });
            var p = store.CreateSteward("t", "goal", 100, 100, 10, 5);
            var tools = new StewardCommanderTools(p, log, new StewardDigestStore(_ => { }),
                new StewardSubAgentManager(store, log), new StewardGateManager(log, _ => { }),
                new StewardBudgetLedger(store, log, new OpenRouterCostFetcher(() => Task.FromResult<string?>(null), _ => { }), _ => { }),
                new StewardVault(_ => { }), store, "commander", "w1");

            var result = await tools.DispatchAsync("cross_steward_search",
                JsonConvert.SerializeObject(new { query = "anything" }), CancellationToken.None);
            Assert.Contains("unavailable", result.ResultText, StringComparison.OrdinalIgnoreCase);
        }
    }
}
