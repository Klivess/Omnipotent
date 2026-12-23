using Omnipotent.Services.OmniscienceV3.Knowledge.Entities;
using Omnipotent.Services.OmniscienceV3.Knowledge.Store;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;

namespace Omnipotent.Tests.OmniscienceV3.Knowledge
{
    /// <summary>The review queue and the account suggestions, page by page, with many items sharing a priority: every page
    /// is the next piece of one order, with the old indexes and with the ones in the order of the page.</summary>
    public class ReviewPagingTests
    {
        private const long Now = 1_760_000_000_000;

        private static List<(string Id, double Rank)> Walk(Func<string?, (IReadOnlyList<(string, double)> Items, string? Next)> page)
        {
            var all = new List<(string, double)>();
            string? cursor = null;
            do
            {
                (var items, cursor) = page(cursor);
                all.AddRange(items);
                Assert.True(all.Count <= 1000, "the cursor goes round in circles");
            }
            while (cursor != null);
            return all;
        }

        [Fact]
        public async Task Pages_CrossTiesWithoutLossOrRepeat_WithTheOldIndexesAndTheNew()
        {
            await using var h = await KnowledgeHarness.StartAsync(Now);
            double[] priorities = { 0.8, 0.7, 0.5, 1 / 3.0, 0.3 };
            var items = Enumerable.Range(0, 160).Select(i => (Id: "rv" + (i * 7919 % 1009).ToString("0000"), Rank: priorities[i / 3 % 5], Open: i % 4 != 0, Person: "p" + i % 3)).ToList();
            await h.Stores.Intel.WriteAsync((c, tx) =>
            {
                foreach (var i in items)
                {
                    c.Exec(tx, "INSERT INTO kn_review_items(item_id, kind, subject_id, natural_key, title, priority, state, created_at_ms, updated_at_ms, source_seq) VALUES($i,'alias',$s,$i,'t',$p,$st,1,1,1)",
                        ("$i", i.Id), ("$s", i.Person), ("$p", i.Rank), ("$st", i.Open ? "open" : "resolved"));
                    c.Exec(tx, """
                        INSERT INTO kn_identity_links(link_id, identity_a, identity_b, person_a, person_b, signals_json, independent_signals, probability, verdict, created_at_ms, updated_at_ms, source_seq)
                        VALUES($i,$i,'other',$s,'q','[]',2,$p,$st,1,1,1)
                        """, ("$i", i.Id), ("$s", i.Person), ("$p", i.Rank), ("$st", i.Open ? "suggested" : "rejected"));
                }
            });
            var queue = new ReviewQueue(h.Stores, h.Clock);
            var links = h.Module<IdentityModule>();

            void Check()
            {
                // Page sizes that end inside a group of equal priority, and one that ends exactly on the last item.
                foreach (bool openOnly in new[] { true, false })
                    foreach (string? person in new[] { null, "p1" })
                    {
                        var expected = items.Where(i => (!openOnly || i.Open) && (person == null || i.Person == person))
                            .OrderByDescending(i => i.Rank).ThenByDescending(i => i.Id, StringComparer.Ordinal).Select(i => (i.Id, i.Rank)).ToList();
                        foreach (int size in new[] { 1, 7, 50, expected.Count })
                        {
                            Assert.Equal(expected, Walk(cursor =>
                            {
                                var (page, next) = queue.Page(openOnly ? "open" : null, null, person, byAge: false, cursor, size);
                                return (page.Select(i => (i.ItemId, i.Priority)).ToList(), next);
                            }));
                            Assert.Equal(expected, Walk(cursor =>
                            {
                                var (page, next) = links.Page(openOnly ? "suggested" : null, person, cursor, size);
                                return (page.Select(i => (i.LinkId, i.Probability)).ToList(), next);
                            }));
                        }
                    }
            }

            Check();
            await h.Runtime.Host.EnsureIndexesAsync();
            Check();

            using var read = h.Stores.Intel.OpenRead();
            foreach (var (table, id, rank, state, index) in new[]
                     {
                         ("kn_review_items", "item_id", "priority", "state", "ix_kn_review_page"),
                         ("kn_identity_links", "link_id", "probability", "verdict", "ix_kn_links_page"),
                     })
            {
                string plan = string.Join("; ", read.Query(null, $"EXPLAIN QUERY PLAN SELECT * FROM {table} WHERE {state}='open' AND ({rank}, {id}) < (0.5, 'x') ORDER BY {rank} DESC, {id} DESC LIMIT 51", r => r.GetString(3)));
                Assert.Contains(index, plan);
                Assert.DoesNotContain("TEMP B-TREE", plan);
            }
        }
    }
}
