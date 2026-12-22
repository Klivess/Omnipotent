using System;
using System.Collections.Generic;

namespace Omnipotent.Services.KliveRAG
{
    /// <summary>
    /// Canonical source names for indexed documents. Kept as string constants (not an enum)
    /// because they're stored verbatim in SQLite and exposed on the wire to routes / tools —
    /// a stable string is friendlier to filter on than an enum ordinal.
    /// </summary>
    public static class RagSource
    {
        // Demiurge's two sources keep the keys they were stored under while Demiurge was still called
        // Projects: they are written into every document, chunk, counter and cursor of an index that is
        // gigabytes on the server, so renaming them would rewrite all of it. Show them by label instead.
        public const string DemiurgeEvents = "projects-events";
        public const string DemiurgeDigests = "projects-digests";
        public const string AgentConversations = "agent-conversations";
        public const string AgentMemories = "agent-memories";
        public const string Omniscience = "omniscience";
        public const string RepoDocs = "repo-docs";
        public const string Web = "web";
        public const string OmniLogs = "omni-logs";

        public static readonly string[] All =
        {
            DemiurgeEvents, DemiurgeDigests, AgentConversations, AgentMemories, Omniscience, RepoDocs, Web, OmniLogs
        };

        public static bool IsKnown(string source) => Array.IndexOf(All, source) >= 0;

        /// <summary>Sources whose text was written by people other than Klives and his agents (fetched pages, other
        /// people's chats as Omniscience read them). Labelled as such wherever a hit is shown to a model.</summary>
        public static bool IsThirdParty(string source) => source == Web || source == Omniscience;
    }

    /// <summary>
    /// One indexed document: the natural unit a connector produces (an event, a conversation,
    /// a memory, a fact group, a markdown file, a fetched web page). <see cref="Content"/> is the
    /// full text served by <c>read_knowledge_doc</c>; retrieval matches on the derived chunks.
    /// </summary>
    public sealed class RagDocument
    {
        public string DocId = "";
        public string Source = "";
        public string? Title;
        public string? Uri;
        public string Content = "";
        public string ContentHash = "";
        public long CreatedAtUnixMs;
        public long IndexedAtUnixMs;
        public long? ExpiresAtUnixMs; // web docs only
        public string? MetaJson;

        /// <summary>Chunking hint: markdown docs get heading-aware splitting, everything else paragraph/sentence.</summary>
        public bool IsMarkdown;
        /// <summary>When true the whole document is a single chunk regardless of length (events, memories, facts).</summary>
        public bool SingleChunk;
        /// <summary>
        /// Caller-supplied chunk boundaries (e.g. conversation turn-pairs). When set, these are used
        /// verbatim instead of the size-based splitter, giving stable per-unit chunk ids so an
        /// append-only-grown document only re-embeds its genuinely new chunks. <see cref="Content"/>
        /// still holds the full document for read_knowledge_doc.
        /// </summary>
        public List<string>? PreChunks;
    }

    /// <summary>A chunk of a document: the granularity at which we embed + FTS-index + retrieve.</summary>
    public sealed class RagChunk
    {
        public string ChunkId = "";
        public string DocId = "";
        public int Seq;
        public string Source = "";
        public long CreatedAtUnixMs;
        public string Text = "";
        public string ContentHash = "";
        public int TokenEstimate;
    }

    /// <summary>A retrieval hit, hydrated with enough to cite and render without a second query.</summary>
    public sealed class RagHit
    {
        public string ChunkId = "";
        public string DocId = "";
        public string Source = "";
        public string? Title;
        public string? Uri;
        public string Text = "";
        public long CreatedAtUnixMs;
        public double Score;
        // Per-leg ranks for debugging (−1 = not present in that leg).
        public int VectorRank = -1;
        public int LexicalRank = -1;
    }

    /// <summary>Options for a retrieval query.</summary>
    public sealed class RagSearchOptions
    {
        public int MaxResults = 8;
        /// <summary>Restrict to these sources (null/empty = all).</summary>
        public IReadOnlyCollection<string>? Sources;
        /// <summary>Drop hits from these sources (applied after <see cref="Sources"/>). Used to keep noisy
        /// sources like omni-logs out of the auto-injection path while leaving them searchable via tools.</summary>
        public IReadOnlyCollection<string>? ExcludeSources;
        /// <summary>Drop hits from Demiurge's event and digest sources for this Steward (avoids duplicating a Steward's own log leg).</summary>
        public string? ExcludeStewardId;
        /// <summary>Also federate into Omniscience's raw-message semantic index (tool path only).</summary>
        public bool IncludeMessages;
        /// <summary>Wall-clock budget for the retrieval legs. When it passes, the running SQLite statements
        /// are aborted and the search returns whatever the legs had found (often nothing) instead of
        /// waiting. Null = no budget of its own (the caller's token still applies).</summary>
        public TimeSpan? Deadline;
        /// <summary>When positive, only the newest this-many chunks are considered by each leg. Keeps a
        /// query's cost flat as the corpus grows; 0 = the whole corpus.</summary>
        public int RecentWindow;
        /// <summary>When positive, the vector leg alone scores at most the newest this-many embeddings (the lexical
        /// leg still reads the whole corpus). Ignored when a <see cref="Sources"/> filter is set, so a small source's
        /// older chunks stay reachable. 0 = <see cref="RecentWindow"/> decides.</summary>
        public int VectorWindow;
    }

    /// <summary>
    /// A retrieval hit as consumed by prompt-injection callers (KliveAgent, Demiurge). Deliberately
    /// small and stable so Demiurge can depend on it without pulling the whole retriever surface.
    /// </summary>
    public sealed record KnowledgeHit(string Source, string Title, string Text, string DocId, long CreatedAtUnixMs, double Score);

    /// <summary>A single web-search result row (SearXNG).</summary>
    public sealed class WebSearchResult
    {
        public string Title = "";
        public string Url = "";
        public string Content = "";
        public string? Engine;
        public double Score;
    }

    /// <summary>Time helpers — everything in the index is stored as unix epoch milliseconds (UTC).</summary>
    public static class RagTime
    {
        public static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        /// <summary>Converts a DateTime to unix ms, treating Unspecified kinds as UTC (JSON round-trips can lose the kind).</summary>
        public static long ToUnixMs(DateTime dt)
        {
            var utc = dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime();
            return new DateTimeOffset(utc).ToUnixTimeMilliseconds();
        }
    }
}
