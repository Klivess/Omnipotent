namespace Omnipotent.Services.KliveAgent
{
    /// <summary>
    /// Builds a directed file-dependency graph from the codebase index and runs
    /// iterative PageRank (with optional personalization) to score files by
    /// structural importance to the current task.
    ///
    /// Spec reference: Chapter 4 — Symbol Graphs & PageRank
    /// </summary>
    public class KliveAgentSymbolGraph
    {
        private readonly KliveAgentCodebaseIndex index;
        private readonly SemaphoreSlim graphLock = new(1, 1);

        /// <summary>One built graph, never changed after it is published. A rebuild makes a new one and swaps
        /// the reference, so a reader that captured it never sees a half-built graph (GetRankedFiles used to
        /// enumerate the live dictionaries while /reindex was filling them).</summary>
        private sealed record Graph(
            // adjacency: sourceFile → files it imports/references
            Dictionary<string, List<string>> OutEdges,
            // reverse adjacency: file → files that import it
            Dictionary<string, List<string>> InEdges,
            Dictionary<string, double> BaseScores);

        private volatile Graph? graph;

        public bool IsBuilt => graph != null;

        public KliveAgentSymbolGraph(KliveAgentCodebaseIndex index)
        {
            this.index = index;
        }

        /// <summary>Build or rebuild the graph and run base PageRank.</summary>
        public async Task BuildAsync(CancellationToken cancellationToken = default)
        {
            await graphLock.WaitAsync(cancellationToken);
            try
            {
                var edges = index.GetImportEdges(cancellationToken);

                var outEdges = new Dictionary<string, List<string>>(edges, StringComparer.OrdinalIgnoreCase);

                // Build reverse edges
                var inEdges = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var (src, dests) in outEdges)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!inEdges.ContainsKey(src))
                        inEdges[src] = new List<string>();

                    foreach (var dest in dests)
                    {
                        if (!inEdges.TryGetValue(dest, out var list))
                            inEdges[dest] = list = new List<string>();
                        list.Add(src);
                    }
                }

                // Ensure all nodes exist in both maps
                var allNodes = outEdges.Keys.Union(inEdges.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                foreach (var n in allNodes)
                {
                    if (!outEdges.ContainsKey(n)) outEdges[n] = new List<string>();
                    if (!inEdges.ContainsKey(n)) inEdges[n] = new List<string>();
                }

                var baseScores = RunPageRank(outEdges, inEdges, allNodes, personalizationSeeds: null, cancellationToken: cancellationToken);
                graph = new Graph(outEdges, inEdges, baseScores);
            }
            finally
            {
                graphLock.Release();
            }
        }

        /// <summary>
        /// Returns files ranked by personalized PageRank.
        /// If <paramref name="seedFiles"/> are provided, the walk is seeded from those files
        /// so structurally adjacent nodes rank higher — making the result task-relevant.
        /// </summary>
        public List<(string FilePath, double Score)> GetRankedFiles(
            IEnumerable<string>? seedFiles = null,
            int topN = 60)
        {
            var current = graph;
            if (current == null) return new List<(string, double)>();

            Dictionary<string, double> scores;

            if (seedFiles != null)
            {
                var seedList = seedFiles.ToList();
                scores = seedList.Count > 0
                    ? RunPageRank(current.OutEdges, current.InEdges, current.OutEdges.Keys.ToList(), personalizationSeeds: seedList)
                    : current.BaseScores;
            }
            else
            {
                scores = current.BaseScores;
            }

            return scores
                .OrderByDescending(kv => kv.Value)
                .Take(topN)
                .Select(kv => (kv.Key, kv.Value))
                .ToList();
        }

        // ── PageRank ──

        private static Dictionary<string, double> RunPageRank(
            Dictionary<string, List<string>> outEdges,
            Dictionary<string, List<string>> inEdges,
            List<string> nodes,
            IEnumerable<string>? personalizationSeeds,
            double dampingFactor = 0.85,
            int iterations = 50,
            CancellationToken cancellationToken = default)
        {
            if (nodes.Count == 0)
                return new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

            var n = nodes.Count;
            var nodeSet = new HashSet<string>(nodes, StringComparer.OrdinalIgnoreCase);

            // Build personalization vector (uniform if no seeds)
            Dictionary<string, double> personalization;
            var seedList = personalizationSeeds?.Where(s => nodeSet.Contains(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                           ?? new List<string>();

            if (seedList.Count > 0)
            {
                var weight = 1.0 / seedList.Count;
                personalization = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                foreach (var seed in seedList)
                    personalization[seed] = weight;
                foreach (var node in nodes.Where(nd => !personalization.ContainsKey(nd)))
                    personalization[node] = 0.0;
            }
            else
            {
                var uniform = 1.0 / n;
                personalization = nodes.ToDictionary(nd => nd, _ => uniform, StringComparer.OrdinalIgnoreCase);
            }

            // Initialise scores uniformly
            var scores = nodes.ToDictionary(nd => nd, _ => 1.0 / n, StringComparer.OrdinalIgnoreCase);

            for (int iter = 0; iter < iterations; iter++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var next = new Dictionary<string, double>(n, StringComparer.OrdinalIgnoreCase);

                foreach (var v in nodes)
                {
                    double rankSum = 0.0;

                    if (inEdges.TryGetValue(v, out var inNeighbors))
                    {
                        foreach (var u in inNeighbors)
                        {
                            if (!nodeSet.Contains(u)) continue;
                            var outDegree = outEdges.TryGetValue(u, out var outs) ? outs.Count : 1;
                            if (outDegree == 0) outDegree = 1;
                            rankSum += scores[u] / outDegree;
                        }
                    }

                    // Personalized teleport
                    var teleport = personalization.TryGetValue(v, out var pv) ? pv : 1.0 / n;
                    next[v] = (1.0 - dampingFactor) * teleport + dampingFactor * rankSum;
                }

                scores = next;
            }

            // Normalise so scores sum to 1
            var total = scores.Values.Sum();
            if (total > 0)
            {
                foreach (var k in scores.Keys.ToList())
                    scores[k] /= total;
            }

            return scores;
        }
    }
}
