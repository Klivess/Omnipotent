using Omnipotent.Services.Demiurge;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.KliveRAG.Connectors
{
    /// <summary>
    /// Indexes Demiurge's per-Steward event logs so agents gain cross-Steward institutional memory
    /// (today each Steward only BM25-searches its own log). Live freshness comes from the
    /// <see cref="StewardEventLogStore.EventAppended"/> push; a sequence-watermark catch-up pass
    /// backfills history and repairs anything the push missed. A per-Steward standing-digest doc is
    /// refreshed alongside. Tool-call / tool-result / bookkeeping noise is skipped — the useful
    /// signal is thoughts, messages and outcomes.
    /// </summary>
    public sealed class DemiurgeEventConnector : RagConnector
    {
        public override string Name => RagSource.DemiurgeEvents;

        private static readonly HashSet<string> IndexedTypes = new(StringComparer.Ordinal)
        {
            StewardEventTypes.CommanderThought, StewardEventTypes.AgentThought,
            StewardEventTypes.CommanderMessage, StewardEventTypes.KlivesMessage, StewardEventTypes.AgentMessage,
            StewardEventTypes.Status, StewardEventTypes.ApprovalRequested, StewardEventTypes.ApprovalResolved,
            StewardEventTypes.BudgetWarning, StewardEventTypes.BudgetPaused, StewardEventTypes.MoneySpent,
            StewardEventTypes.WatchdogRecovery, StewardEventTypes.WatchdogReminder,
            StewardEventTypes.WatchdogEscalation, StewardEventTypes.WakeFailed,
        };

        private const int MinTextChars = 24;

        /// <summary>Per-Steward watermark key. Spelled as it was before Projects became Demiurge: a new
        /// key would restart every Steward's catch-up from the first event and re-embed all of it.</summary>
        private static string CursorKey(string stewardID) => $"projects:{stewardID}";
        private const int BackfillPage = 2000;
        /// <summary>The longest run of unread events the live push reads itself before moving the cursor; past it, catch-up does.</summary>
        private const int LiveGapFill = 64;

        private readonly Func<Task<Demiurge.Demiurge?>> resolveDemiurge;
        private int subscribed;
        private StewardEventLogStore? subscribedLog;
        private volatile bool detached;

        /// <summary>
        /// One lock per Steward around its cursor. The cursor means "every event up to here is indexed", so only the
        /// catch-up pass, which reads every event in order, moves it past a gap; the live push moves it only from the
        /// event just before its own. (The push used to set it to its own event unconditionally, so an event appended
        /// before that Steward's catch-up turn made catch-up skip everything since the last cursor, for good.)
        /// </summary>
        private readonly ConcurrentDictionary<string, SemaphoreSlim> cursorLocks = new(StringComparer.Ordinal);

        private SemaphoreSlim CursorLock(string stewardID) => cursorLocks.GetOrAdd(stewardID, _ => new SemaphoreSlim(1, 1));

        public DemiurgeEventConnector(RagIndexWriter writer, Action<string> log, Func<Task<Demiurge.Demiurge?>> resolveDemiurge)
            : base(writer, log)
        {
            this.resolveDemiurge = resolveDemiurge;
        }

        public override async Task RunIncrementalAsync(CancellationToken ct)
        {
            var demiurge = await resolveDemiurge();
            if (demiurge?.EventLog == null) return; // Demiurge not up yet — retried next pass

            // Wire the live push exactly once.
            if (!detached && Interlocked.CompareExchange(ref subscribed, 1, 0) == 0)
            {
                subscribedLog = demiurge.EventLog;
                demiurge.EventLog.EventAppended += OnEventAppended;
                if (detached) Detach(); // stopped just now
            }

            foreach (var pid in demiurge.EventLog.AllStewardIDsWithLogs())
            {
                ct.ThrowIfCancellationRequested();
                await CatchUpStewardAsync(demiurge, pid, ct);
                await RefreshDigestDocAsync(demiurge, pid, ct);
            }
        }

        private async Task CatchUpStewardAsync(Demiurge.Demiurge demiurge, string pid, CancellationToken ct)
        {
            string cursorKey = CursorKey(pid);
            long watermark = long.TryParse(GetCursor(cursorKey), out var w) ? w : 0;
            string? stewardName = SafeStewardName(demiurge, pid);

            while (!ct.IsCancellationRequested)
            {
                var batch = demiurge.EventLog.ReadSince(pid, watermark, BackfillPage);
                if (batch.Count == 0) break;
                var docs = new List<RagDocument>();
                foreach (var evt in batch)
                {
                    if (IndexedTypes.Contains(evt.Type) && EventDocument(evt, stewardName) is { } doc) docs.Add(doc);
                    watermark = Math.Max(watermark, evt.Sequence);
                }
                await Writer.UpsertManyAsync(docs, ct); // all committed before the cursor moves past them
                // Never backwards: the live push may have moved it on meanwhile.
                var gate = CursorLock(pid);
                await gate.WaitAsync(ct);
                try
                {
                    long stored = long.TryParse(GetCursor(cursorKey), out var s) ? s : 0;
                    if (watermark > stored) await SetCursorAsync(cursorKey, watermark.ToString(), ct);
                }
                finally { gate.Release(); }
                if (batch.Count < BackfillPage) break;
            }
        }

        /// <summary>Stops the live push (the service is stopping; a restart builds a new connector).</summary>
        public void Detach()
        {
            detached = true;
            var log = Interlocked.Exchange(ref subscribedLog, null);
            if (log != null) log.EventAppended -= OnEventAppended;
        }

        private void OnEventAppended(StewardEvent evt)
        {
            if (detached || evt == null || !IndexedTypes.Contains(evt.Type)) return;
            // Fire-and-forget: the writer serialises on its WriteLock, so concurrent live upserts are safe.
            _ = Task.Run(async () =>
            {
                try
                {
                    var demiurge = await resolveDemiurge();
                    string? name = demiurge != null ? SafeStewardName(demiurge, evt.StewardID) : null;
                    await UpsertEventAsync(evt, name, CancellationToken.None);
                    // Keep the watermark ahead of live events so catch-up doesn't reprocess them, but only when
                    // nothing before this event is still unread: any gap is catch-up's to fill.
                    var gate = CursorLock(evt.StewardID);
                    await gate.WaitAsync();
                    try
                    {
                        string key = CursorKey(evt.StewardID);
                        long stored = long.TryParse(GetCursor(key), out var s) ? s : 0;
                        // A short gap (tool calls and other events that are not indexed) is read and filled here.
                        long gap = evt.Sequence - 1 - stored;
                        if (gap > 0 && gap <= LiveGapFill && demiurge?.EventLog != null)
                        {
                            foreach (var g in demiurge.EventLog.ReadSince(evt.StewardID, stored, (int)gap))
                            {
                                if (g.Sequence != stored + 1) break;
                                if (IndexedTypes.Contains(g.Type)) await UpsertEventAsync(g, name, CancellationToken.None);
                                stored = g.Sequence;
                            }
                        }
                        if (stored == evt.Sequence - 1) await SetCursorAsync(key, evt.Sequence.ToString(), CancellationToken.None);
                    }
                    finally { gate.Release(); }
                }
                catch (Exception ex) { Log($"[KliveRAG] live steward-event ingest failed: {ex.Message}"); }
            });
        }

        private Task UpsertEventAsync(StewardEvent evt, string? stewardName, CancellationToken ct) =>
            EventDocument(evt, stewardName) is { } doc ? Writer.UpsertAsync(doc, ct) : Task.CompletedTask;

        /// <summary>The document of one event; null when it says too little to index.</summary>
        private static RagDocument? EventDocument(StewardEvent evt, string? stewardName)
        {
            string text = ComposeText(evt);
            if (text.Length < MinTextChars) return null;

            return new RagDocument
            {
                DocId = $"projevt:{evt.StewardID}:{evt.Sequence}",
                Source = RagSource.DemiurgeEvents,
                Title = $"{evt.Type}{(stewardName != null ? " · " + stewardName : "")}",
                Uri = $"steward:{evt.StewardID}",
                Content = text,
                ContentHash = RagChunker.Hash(text),
                CreatedAtUnixMs = RagTime.ToUnixMs(evt.Timestamp),
                SingleChunk = true,
                MetaJson = $"{{\"stewardId\":\"{evt.StewardID}\",\"type\":\"{evt.Type}\"}}",
            };
        }

        private async Task RefreshDigestDocAsync(Demiurge.Demiurge demiurge, string pid, CancellationToken ct)
        {
            StewardDigest? digest;
            try { digest = demiurge.Digests.GetDigest(pid); } catch { return; }
            if (digest == null) return;

            var parts = new[] { digest.CurrentPlan, digest.OrgChart, digest.OpenThreads, digest.RollingSummary }
                .Where(p => !string.IsNullOrWhiteSpace(p));
            string text = string.Join("\n\n", parts).Trim();
            if (text.Length < MinTextChars) return;

            string? name = SafeStewardName(demiurge, pid);
            var doc = new RagDocument
            {
                DocId = $"projdigest:{pid}",
                Source = RagSource.DemiurgeDigests,
                Title = $"Steward digest{(name != null ? " · " + name : "")}",
                Uri = $"steward:{pid}",
                Content = text,
                ContentHash = RagChunker.Hash(text),
                CreatedAtUnixMs = RagTime.ToUnixMs(digest.UpdatedAt),
                MetaJson = $"{{\"stewardId\":\"{pid}\"}}",
            };
            await Writer.UpsertAsync(doc, ct);
        }

        private static string? SafeStewardName(Demiurge.Demiurge demiurge, string pid)
        {
            try { return demiurge.Store?.GetSteward(pid)?.Name; } catch { return null; }
        }

        // Mirror of StewardRetrievalIndex.ComposeText: what a human would search for.
        private static string ComposeText(StewardEvent evt)
        {
            var parts = new List<string> { evt.Author, evt.Text };
            if (!string.IsNullOrWhiteSpace(evt.ToolName)) parts.Add(evt.ToolName);
            if (!string.IsNullOrWhiteSpace(evt.PayloadJson))
                parts.Add(evt.PayloadJson!.Length > 600 ? evt.PayloadJson.Substring(0, 600) : evt.PayloadJson);
            return string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p))).Trim();
        }
    }
}
