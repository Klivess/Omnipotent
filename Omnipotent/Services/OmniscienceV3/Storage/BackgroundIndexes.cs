using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;

namespace Omnipotent.Services.OmniscienceV3.Storage
{
    /// <summary>An index built behind the start. <paramref name="Replaces"/> is the older index it makes needless.</summary>
    public sealed record BackgroundIndex(string Store, string Table, string Name, string Definition, string? Replaces = null);

    /// <summary>
    /// Indexes that change how fast an answer is found and never what it is, on tables that are already large. A migration
    /// would build them while the engine still says "Starting"; these are built once the kernel is online, one write each,
    /// so what was queued meanwhile gets its turn between two of them. While one is being built, reads go on and the other
    /// writes of that file wait. The replaced index goes in the same write, so there is always one of the two, and a build
    /// that was cut off starts over at the next start. What exists is read from the file, not from a ledger: a restored
    /// older file gets its indexes too.
    /// </summary>
    public static class BackgroundIndexes
    {
        public static IReadOnlyList<BackgroundIndex> All { get; } = new[]
        {
            // Who Klives is was found by walking the persons in id order until one was him.
            new BackgroundIndex("corpus", "persons", "ix_persons_self", "persons(person_id) WHERE is_self=1"),
            // What others did towards one person: the old index only named the rows, each in another person's part of the table.
            new BackgroundIndex("intel", "rollup_pair_day", "ix_rollup_pair_partner_sums",
                "rollup_pair_day(partner_id, day, person_id, replies, mentions, dm_msgs, reactions)", Replaces: "ix_rollup_pair_partner"),
            // The review pages order ties by id downwards; the old indexes had the id upwards, so a page read and sorted all of
            // a priority (or probability) that many items share.
            new BackgroundIndex("intel", "kn_review_items", "ix_kn_review_page", "kn_review_items(state, priority DESC, item_id DESC)", Replaces: "ix_kn_review_open"),
            new BackgroundIndex("intel", "kn_identity_links", "ix_kn_links_page", "kn_identity_links(verdict, probability DESC, link_id DESC)", Replaces: "ix_kn_links_verdict"),
        };

        /// <summary>Builds what is missing. One that fails is logged and tried again at the next start; its reads stay as slow as they were.</summary>
        public static async Task EnsureAsync(OmniscienceStores stores, Action<string> log, Action<string, Exception?> logError, CancellationToken ct = default)
        {
            foreach (var index in All)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var store = stores.All.First(s => s.Name == index.Store);
                    using (var c = store.OpenRead())
                    {
                        bool Has(string type, string name) => c.Scalar<long>(null, "SELECT COUNT(*) FROM sqlite_master WHERE type=$t AND name=$n", ("$t", type), ("$n", name)) > 0;
                        // A build without the module that owns the table has nothing to index.
                        if (!Has("table", index.Table) || (Has("index", index.Name) && (index.Replaces == null || !Has("index", index.Replaces)))) continue;
                    }
                    var took = await store.WriteAsync((c, tx) =>
                    {
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        c.Exec(tx, $"CREATE INDEX IF NOT EXISTS {index.Name} ON {index.Definition}");
                        if (index.Replaces != null) c.Exec(tx, $"DROP INDEX IF EXISTS {index.Replaces}");
                        return watch.Elapsed;
                    }, ct).ConfigureAwait(false);
                    log($"[OmniscienceV3] index {index.Name} of {index.Store}.db built in {took.TotalSeconds:0.0} s{(index.Replaces == null ? "" : $"; it replaces {index.Replaces}")}.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logError($"[OmniscienceV3] index {index.Name} of {index.Store}.db could not be built; it is tried again at the next start.", ex);
                }
            }
        }
    }
}
