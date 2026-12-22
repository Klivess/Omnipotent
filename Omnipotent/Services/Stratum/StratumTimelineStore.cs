using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using System.Collections.Concurrent;

namespace Omnipotent.Services.Stratum
{
    /// <summary>
    /// Append-only on-disk store for the unified per-project conversation timeline.
    /// Modeled on <see cref="StratumRunStore"/>'s JSONL pattern — explicitly NOT the
    /// rewrite-whole-file pattern of legacy chat storage, because a single Engineer turn
    /// can append hundreds of events.
    ///
    /// Layout (under Stratum/Conversations/):
    ///   &lt;projectID&gt;.timeline.jsonl   (append-only event log)
    ///   &lt;projectID&gt;.meta.json        (rolling summary + active turn, rewritten on change)
    /// </summary>
    public class StratumTimelineStore
    {
        private readonly string root;
        private readonly Action<string> log;
        private readonly ConcurrentDictionary<string, object> locks = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, TimelineIndex> indexes = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, bool> deleted = new(StringComparer.Ordinal);

        /// <summary>Where each event starts in a project's file, so a poll reads only what it hasn't seen.
        /// Only touched under the project's lock.</summary>
        private sealed class TimelineIndex
        {
            public readonly List<(long Sequence, long Offset)> Events = new();
            public long LastSequence;
            public long Length;             // of the file, as indexed
            public bool EndsWithNewline = true;
        }

        public StratumTimelineStore(Action<string> log)
        {
            this.log = log ?? (_ => { });
            root = OmniPaths.GetPath(OmniPaths.GlobalPaths.StratumConversationsDirectory);
            Directory.CreateDirectory(root);
        }

        private object LockFor(string projectID) => locks.GetOrAdd(projectID, _ => new object());
        private string TimelinePath(string projectID) => Path.Combine(root, projectID + ".timeline.jsonl");
        private string MetaPath(string projectID) => Path.Combine(root, projectID + ".meta.json");
        private string LegacyChatPath(string projectID) => Path.Combine(root, $"{projectID}_{StratumAgentRoles.MechanicalEngineer}.json");

        private const int MaxPayloadBytes = 32 * 1024;

        /// <summary>Appends an event, assigning the next sequence number. Returns the stored event.</summary>
        public StratumTimelineEvent Append(StratumTimelineEvent evt)
        {
            if (evt == null || string.IsNullOrWhiteSpace(evt.ProjectID))
                throw new ArgumentException("event requires ProjectID");
            lock (LockFor(evt.ProjectID))
            {
                // A turn that outlives its project must not bring the file back.
                if (deleted.ContainsKey(evt.ProjectID)) return evt;
                ImportLegacyChatIfNeededLocked(evt.ProjectID);
                var index = IndexLocked(evt.ProjectID);
                long next = index.LastSequence + 1;
                evt.Sequence = next;
                if (string.IsNullOrWhiteSpace(evt.EventID)) evt.EventID = Guid.NewGuid().ToString("N");
                if (evt.Timestamp == default) evt.Timestamp = DateTime.UtcNow;
                if (evt.PayloadJson != null && System.Text.Encoding.UTF8.GetByteCount(evt.PayloadJson) > MaxPayloadBytes)
                    evt.PayloadJson = TruncateUtf8(evt.PayloadJson, MaxPayloadBytes - 64) + "…(truncated)";

                string line = JsonConvert.SerializeObject(evt) + Environment.NewLine;
                // An append cut short by a crash left half a line: start a new one instead of joining it.
                string separator = index.EndsWithNewline ? "" : Environment.NewLine;
                File.AppendAllText(TimelinePath(evt.ProjectID), separator + line);
                index.Events.Add((next, index.Length + separator.Length));
                index.LastSequence = next;
                index.Length += separator.Length + System.Text.Encoding.UTF8.GetByteCount(line);
                index.EndsWithNewline = true;
                return evt;
            }
        }

        /// <summary>Reads events with Sequence &gt; <paramref name="sinceExclusive"/>, ascending, capped at <paramref name="max"/>.</summary>
        public List<StratumTimelineEvent> ReadSince(string projectID, long sinceExclusive, int max = 500)
        {
            var results = new List<StratumTimelineEvent>();
            long start, end;
            lock (LockFor(projectID))
            {
                ImportLegacyChatIfNeededLocked(projectID);
                var index = IndexLocked(projectID);
                int first = index.Events.FindIndex(e => e.Sequence > sinceExclusive);
                if (first < 0 || max <= 0) return results;
                start = index.Events[first].Offset;
                end = first + (long)max < index.Events.Count ? index.Events[first + max].Offset : index.Length;
            }

            // Outside the lock: the file only grows, so these bytes don't change under a running turn's appends.
            var bytes = new byte[end - start];
            try
            {
                using var fs = new FileStream(TimelinePath(projectID), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                fs.Position = start;
                fs.ReadExactly(bytes);
            }
            catch (Exception ex) when (ex is FileNotFoundException or EndOfStreamException) { return results; } // the project was just deleted

            using var sr = new StreamReader(new MemoryStream(bytes));
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                StratumTimelineEvent? e = null;
                try { e = JsonConvert.DeserializeObject<StratumTimelineEvent>(line); } catch { /* skip partial line */ }
                if (e != null && e.Sequence > sinceExclusive) results.Add(e);
            }
            return results;
        }

        public long GetLastSequence(string projectID)
        {
            lock (LockFor(projectID)) return IndexLocked(projectID).LastSequence;
        }

        /// <summary>The project's index, rebuilt from the file on first use and whenever the file isn't the length
        /// it left it at (an append that failed half way). Caller must hold the project lock.</summary>
        private TimelineIndex IndexLocked(string projectID)
        {
            var file = new FileInfo(TimelinePath(projectID));
            long length = file.Exists ? file.Length : 0;
            if (indexes.TryGetValue(projectID, out var known) && known.Length == length) return known;

            var index = new TimelineIndex();
            if (length > 0)
            {
                using var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var buffered = new BufferedStream(fs, 1 << 16);
                var line = new MemoryStream();
                long lineStart = 0, position = 0;
                int b;
                while ((b = buffered.ReadByte()) >= 0)
                {
                    position++;
                    if (b != '\n') { line.WriteByte((byte)b); continue; }
                    AddLine();
                    lineStart = position;
                }
                index.EndsWithNewline = line.Length == 0;
                AddLine(); // a last line without its newline may still be whole
                index.Length = position;

                void AddLine()
                {
                    string text = System.Text.Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length);
                    line.SetLength(0);
                    if (string.IsNullOrWhiteSpace(text)) return;
                    try
                    {
                        long sequence = JsonConvert.DeserializeObject<StratumTimelineEvent>(text)?.Sequence ?? 0;
                        if (sequence <= 0) return;
                        index.Events.Add((sequence, lineStart));
                        index.LastSequence = Math.Max(index.LastSequence, sequence);
                    }
                    catch (JsonException) { /* skip partial line */ }
                }
            }
            indexes[projectID] = index;
            return index;
        }

        /// <summary>Removes a deleted project's timeline and meta, and drops whatever a turn still running on it writes later.</summary>
        public void DeleteProject(string projectID)
        {
            lock (LockFor(projectID))
            {
                deleted[projectID] = true;
                indexes.TryRemove(projectID, out _);
                foreach (var file in Directory.GetFiles(root, projectID + ".*")) StratumFiles.TryDelete(file, log);
            }
        }

        // ── meta ──

        public StratumConversationMeta GetMeta(string projectID)
        {
            lock (LockFor(projectID))
            {
                string path = MetaPath(projectID);
                if (File.Exists(path))
                {
                    try
                    {
                        var m = JsonConvert.DeserializeObject<StratumConversationMeta>(File.ReadAllText(path));
                        if (m != null) return m;
                    }
                    // Only damage: a file that is merely locked throws, so its summary isn't saved over with an empty one.
                    catch (JsonException ex) { log($"Timeline meta for {projectID} is damaged, starting a new summary: {ex.Message}"); }
                }
                return new StratumConversationMeta { ProjectID = projectID };
            }
        }

        public void SaveMeta(StratumConversationMeta meta)
        {
            lock (LockFor(meta.ProjectID))
            {
                if (deleted.ContainsKey(meta.ProjectID)) return;
                meta.UpdatedAt = DateTime.UtcNow;
                StratumFiles.WriteAllTextAtomic(MetaPath(meta.ProjectID), JsonConvert.SerializeObject(meta, Formatting.Indented));
            }
        }

        /// <summary>All project IDs that have a conversation meta with an active turn (crash recovery).</summary>
        public List<StratumConversationMeta> AllMetasWithActiveTurns()
        {
            var list = new List<StratumConversationMeta>();
            if (!Directory.Exists(root)) return list;
            foreach (var f in Directory.EnumerateFiles(root, "*.meta.json"))
            {
                try
                {
                    var m = JsonConvert.DeserializeObject<StratumConversationMeta>(File.ReadAllText(f));
                    if (m != null && !string.IsNullOrWhiteSpace(m.ActiveTurnID)) list.Add(m);
                }
                catch { }
            }
            return list;
        }

        // ── legacy import ──

        /// <summary>
        /// One-time lazy import: when a project has no timeline yet but a legacy
        /// MechanicalEngineer chat file exists, convert its messages into timeline events so
        /// the unified conversation keeps the old history. Caller must hold the project lock.
        /// </summary>
        private void ImportLegacyChatIfNeededLocked(string projectID)
        {
            string timelinePath = TimelinePath(projectID);
            if (File.Exists(timelinePath) || deleted.ContainsKey(projectID)) return;
            string legacyPath = LegacyChatPath(projectID);
            if (!File.Exists(legacyPath)) return;

            try
            {
                var raw = JsonConvert.DeserializeObject<LegacyConversationFile>(File.ReadAllText(legacyPath));
                if (raw?.Messages == null || raw.Messages.Count == 0) return;
                long seq = 0;
                var lines = new System.Text.StringBuilder();
                foreach (var m in raw.Messages.OrderBy(m => m.Sequence))
                {
                    var evt = new StratumTimelineEvent
                    {
                        Sequence = ++seq,
                        EventID = m.MessageID ?? Guid.NewGuid().ToString("N"),
                        ProjectID = projectID,
                        Timestamp = m.CreatedAt,
                        Type = string.Equals(m.Author, "user", StringComparison.OrdinalIgnoreCase)
                            ? StratumTimelineEventTypes.UserMessage
                            : StratumTimelineEventTypes.AgentMessage,
                        Author = string.Equals(m.Author, "user", StringComparison.OrdinalIgnoreCase) ? "user" : "agent",
                        Text = m.Text ?? "",
                        PayloadJson = m.ProposalJson,
                        ArtifactIDs = m.ReferencedArtifactIDs ?? new List<string>(),
                    };
                    lines.Append(JsonConvert.SerializeObject(evt)).Append(Environment.NewLine);
                }
                StratumFiles.WriteAllTextAtomic(timelinePath, lines.ToString());
                log($"Imported {seq} legacy chat message(s) into the {projectID} timeline.");
            }
            catch (Exception ex)
            {
                log($"Legacy chat import failed for {projectID}: {ex.Message}");
            }
        }

        private sealed class LegacyConversationFile
        {
            public StratumConversation? Conversation { get; set; }
            public List<StratumChatMessage>? Messages { get; set; }
        }

        private static string TruncateUtf8(string s, int maxBytes)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(s);
            if (bytes.Length <= maxBytes) return s;
            int len = maxBytes;
            while (len > 0 && (bytes[len] & 0xC0) == 0x80) len--; // don't split a code point
            return System.Text.Encoding.UTF8.GetString(bytes, 0, len);
        }
    }
}
